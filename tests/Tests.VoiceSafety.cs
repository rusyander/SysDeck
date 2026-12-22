// SysDeck — тесты «Записи разговора» на то, что случается не по плану: уснувший диск, сон компьютера, открытый
// в другой программе документ, чужой файл в папке разговора, выход посреди запуска.
// Сборка: tests\run-tests.bat voice

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using SysDeck.Capture;
using SysDeck.Voice;

namespace SysDeck.Tests
{
    internal static class VoiceSafetyTests
    {
        // Живой захват: звук идёт по часам, а запас у него небольшой — не прочитал вовремя, потерял.
        private sealed class RingSource : IAudioSource
        {
            private readonly int _ring;
            private readonly Stopwatch _w = Stopwatch.StartNew();
            private long _read;
            private volatile bool _stopped;
            public long Lost;
            public RingSource(int ringFrames) { _ring = ringFrames; }
            public int SampleRate { get { return 48000; } }
            public int Channels { get { return 2; } }
            public void Start(long qpc) { }
            public void Stop() { _stopped = true; }
            public void Dispose() { }
            public int Read(float[] buffer, int maxFrames, out long at)
            {
                long have = _w.ElapsedMilliseconds * 48;
                if (have - _read > _ring) { Lost += have - _read - _ring; _read = have - _ring; }
                at = _read * VoiceClock.Second / 48000;
                int n = _stopped ? 0 : (int)Math.Min(maxFrames, have - _read);
                for (int i = 0; i < n * 2; i++) buffer[i] = 0.1f;
                _read += n;
                return n;
            }
        }

        // Звук быстрее диска: отдаёт сколько просят, пока не остановят.
        private sealed class FloodSource : IAudioSource
        {
            private long _read;
            public volatile bool Open;
            public int SampleRate { get { return 48000; } }
            public int Channels { get { return 2; } }
            public void Start(long qpc) { }
            public void Stop() { Open = false; }
            public void Dispose() { }
            public int Read(float[] buffer, int maxFrames, out long at)
            {
                at = _read * VoiceClock.Second / 48000;
                if (!Open) return 0;
                _read += maxFrames;
                return maxFrames;
            }
        }

        private static string Exe { get { return Assembly.GetExecutingAssembly().Location; } }

        private static bool Wait(Func<bool> done)
        {
            Stopwatch w = Stopwatch.StartNew();
            while (!done()) { if (w.ElapsedMilliseconds > 20000) return false; Thread.Sleep(20); }
            return true;
        }

        public static void Run(string tmp)
        {
            Directory.CreateDirectory(tmp);
            Files(tmp);
            Disk(tmp);
            Asleep(tmp);
            Log();
            Host(Path.Combine(tmp, "путь"));
        }

        private static void Files(string tmp)
        {
            string root = Path.Combine(tmp, "папки");
            VoiceSession s = new VoiceSession();
            s.Dir = VoiceSession.NewDir(root, new DateTime(2026, 1, 1, 10, 0, 0));
            s.Started = new DateTime(2026, 1, 1, 10, 0, 0);
            s.Save();
            string notes = Path.Combine(s.Dir, "notes.txt");
            File.WriteAllText(notes, "мои заметки");
            T.Eq("voice files: a foreign .txt is not our document", null, s.ExistingText());
            VoiceHost.WriteText(s, new List<VoicePhrase>());
            T.Check("voice files: the foreign .txt is left as it was", File.ReadAllText(notes) == "мои заметки" && File.Exists(s.TextPath));

            bool en = Tr.En;
            try
            {
                string ru = s.TextPath;
                Tr.En = !en;
                T.Eq("voice files: the document in the other language is ours", ru, s.ExistingText());
            }
            finally { Tr.En = en; }

            string text = s.TextPath, was = File.ReadAllText(text);
            using (new FileStream(text, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                bool refused = false;
                try { VoiceSession.WriteAtomic(text, "новое", true); }
                catch (IOException) { refused = true; }
                catch (UnauthorizedAccessException) { refused = true; }
                T.Check("voice files: an open document is refused and no litter is left", refused && !File.Exists(text + ".tmp"));
            }
            T.Eq("voice files: the open document kept its text", was, File.ReadAllText(text));

            // Одна папка закрыта правами: остальные разговоры в списке остаются.
            foreach (int hour in new int[] { 11, 12 })
            {
                VoiceSession x = new VoiceSession();
                x.Dir = VoiceSession.NewDir(root, new DateTime(2026, 1, 1, hour, 0, 0));
                x.Started = new DateTime(2026, 1, 1, hour, 0, 0);
                x.Save();
            }
            string meta = Path.Combine(root, "2026-01-01 11-00-00", VoiceSession.MetaFile);
            FileSystemAccessRule deny = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User, FileSystemRights.ReadData, AccessControlType.Deny);
            FileSecurity acl = File.GetAccessControl(meta);
            acl.AddAccessRule(deny);
            File.SetAccessControl(meta, acl);
            try { T.Eq("voice files: an unreadable conversation does not hide the others", 3, VoiceSession.List(root).Count); }
            finally { acl.RemoveAccessRule(deny); File.SetAccessControl(meta, acl); }
        }

        private static void Disk(string tmp)
        {
            string dir = Fx.MakeDir(tmp, "уснул");
            RingSource mic = new RingSource(48000);
            VoiceRecorder r = new VoiceRecorder(dir, mic, null, delegate { mic.Stop(); }, delegate { }, delegate { }, null);
            int calls = 0;
            r.BeforeWrite = delegate { if (++calls == 3) Thread.Sleep(2500); };
            Thread.Sleep(3500);
            r.Stop();
            double sec = VoiceWav.Frames(Path.Combine(dir, "mic.wav")) / 16000.0;
            T.Check("voice disk: a disk asleep longer than the capture buffer loses nothing", mic.Lost == 0 && r.Failure == "" && sec > 3, mic.Lost + " " + sec.ToString("0.00") + " " + r.Failure);

            dir = Fx.MakeDir(tmp, "встал");
            FloodSource flood = new FloodSource();
            r = new VoiceRecorder(dir, flood, null, delegate { flood.Stop(); }, delegate { }, delegate { }, null);
            ManualResetEvent disk = new ManualResetEvent(false);
            int told = 0;
            r.MaxWaiting = 48000;
            r.BeforeWrite = delegate { disk.WaitOne(20000); };
            r.Failed += delegate { Interlocked.Increment(ref told); };
            flood.Open = true;
            bool early = Wait(delegate { return told > 0; });
            disk.Set();
            r.Stop();
            T.Check("voice disk: a stuck disk is told about while it is still stuck", early && r.Failure.Length > 0, r.Failure);
            T.Eq("voice disk: and told once", 1, told);
            T.Check("voice disk: what was heard before that is written", VoiceWav.Frames(Path.Combine(dir, "mic.wav")) >= 14000, VoiceWav.Frames(Path.Combine(dir, "mic.wav")).ToString());

            dir = Fx.MakeDir(tmp, "занято");
            Directory.CreateDirectory(Path.Combine(dir, "system.wav"));
            bool thrown = false;
            try { new VoiceRecorder(dir, new FloodSource(), new FloodSource(), delegate { }, delegate { }, delegate { }, null); }
            catch (IOException) { thrown = true; }
            catch (UnauthorizedAccessException) { thrown = true; }
            bool free = true;
            try { File.Delete(Path.Combine(dir, "mic.wav")); }
            catch (IOException) { free = false; }
            T.Check("voice disk: a recording that did not start holds no files", thrown && free);
        }

        private static void Asleep(string tmp)
        {
            string data = Fx.MakeDir(tmp, "сон");
            File.WriteAllText(Path.Combine(data, "behave"), "hang");
            VoiceJob j = new VoiceJob();
            j.Mode = VoiceJob.Transcribe; j.DataDir = data; j.SessionDir = data;
            VoiceClient c = new VoiceClient(j, Exe, null);
            c.SilenceMs = 4000;
            Stopwatch w = Stopwatch.StartNew();
            // Через полсекунды крышку закрыли на десять минут.
            c.Now = delegate { return Stopwatch.GetTimestamp() + (w.ElapsedMilliseconds > 500 ? 600 * Stopwatch.Frequency : 0); };
            bool ok = c.Run();
            T.Check("voice sleep: waking up is not a hang, real silence after it is", !ok && c.ErrorCode == "hung" && w.ElapsedMilliseconds > 4000, c.ErrorCode + " " + w.ElapsedMilliseconds);
        }

        private static void Log()
        {
            string s = VoiceClient.Clean("load C:\\Users\\Иван\\AppData\\m.onnx, c:/users/иван/x, C:\\Users\\Иванов\\y failed hostname=HOME-PC code 3", @"C:\Users\Иван");
            T.Eq("voice log: neither the user nor the computer is named", "load %USERPROFILE%\\AppData\\m.onnx, %USERPROFILE%/x, C:\\Users\\Иванов\\y failed code 3", s);
        }

        private static VoiceHost NewHost(string tmp, string name, float[] mic, float[] sys, Action<VoiceRecorder> tune, int slowStart)
        {
            VoiceHost h = new VoiceHost(Fx.MakeDir(tmp, name), Exe, VoicePackage.Parts());
            VoiceSettings o = h.Settings;
            o.Folder = Path.Combine(tmp, name + " разговоры");
            o.LiveText = false;
            h.Apply(o);
            h.GetType().GetField("_installed", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(h, true);
            h.StartRecorder = delegate(VoiceRecordOptions r, string dir)
            {
                VoiceTests.FakeSource a = VoiceTests.FakeSource.From16(mic), b = VoiceTests.FakeSource.From16(sys);
                Thread.Sleep(slowStart);
                VoiceRecorder rec = new VoiceRecorder(dir, a, b, delegate { a.Stop(); b.Stop(); }, delegate { }, delegate { }, null);
                if (tune != null) tune(rec);
                return rec;
            };
            return h;
        }

        private static void Host(string tmp)
        {
            float[] mic, sys;
            VoiceTests.Dialog(out mic, out sys);
            Directory.CreateDirectory(tmp);
            VoiceHost h = NewHost(tmp, "тексты", mic, sys, delegate(VoiceRecorder r) { r.DiskMs = 100; }, 0);
            string behave = Path.Combine(tmp, @"тексты\behave");
            int ready = 0;
            List<string> trouble = new List<string>();
            h.Finished += delegate { Interlocked.Increment(ref ready); };
            h.Trouble += delegate(string why) { lock (trouble) trouble.Add(why); };
            try
            {
                VoiceSession s = VoiceTests.Session(VoiceSession.NewDir(h.Settings.Folder, new DateTime(2026, 1, 2, 3, 4, 5)), mic, sys);
                h.Transcribe(s);
                Wait(delegate { return ready == 1; });
                T.Check("voice host: the text is ready", s.State == VoiceSession.Done && s.ExistingText() != null, s.State + " " + s.Error);

                // Человек читает документ в Word и нажимает «Заново».
                using (new FileStream(s.ExistingText(), FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    h.Transcribe(s);
                    T.Check("voice host: an open document is told about", Wait(delegate { lock (trouble) return trouble.Count == 1; }) && ready == 1, ready + " " + trouble.Count);
                }
                VoiceSession left = VoiceSession.Load(s.Dir);
                T.Check("voice host: the transcript itself is still ready and says why", left.State == VoiceSession.Done && left.Error.Length > 0, left.State + " " + left.Error);

                Dictionary<string, string> names = new Dictionary<string, string>();
                names["s1"] = "Анна";
                T.Eq("voice host: rename writes the document once it is closed", null, h.Rename(left, names));
                T.Check("voice host: and the complaint is gone", VoiceSession.Load(s.Dir).Error == "" && File.ReadAllText(s.ExistingText()).Contains("Анна:"));

                // s — прежний объект, в нём имён нет: так же выглядит очередь, пока в окне переименовывают.
                h.Transcribe(s);
                Wait(delegate { return ready == 2; });
                T.Check("voice host: names given meanwhile survive the transcription", VoiceSession.Load(s.Dir).NameOf("s1") == "Анна" && File.ReadAllText(s.ExistingText()).Contains("Анна:"));

                File.WriteAllText(behave, "crash");
                h.Transcribe(s);
                T.Check("voice host: a failed transcription is told about", Wait(delegate { lock (trouble) return trouble.Count == 2; }) && ready == 2);
                File.WriteAllText(behave, "hang");
                h.Transcribe(s);
                Wait(delegate { return h.Transcribing != null; });
                Thread.Sleep(300);
                h.CancelTranscribe();
                Wait(delegate { return h.Transcribing == null; });
                Thread.Sleep(100);
                T.Check("voice host: what the person stopped is not a trouble", trouble.Count == 2 && ready == 2, trouble.Count + " " + ready);

                h.StartRecording();
                Wait(delegate { return h.Recorder != null; });
                string dir = h.Recording.Dir;
                T.Eq("voice host: no pauses yet", 0, VoiceSession.Load(dir).Pauses.Count);
                h.TogglePause();
                Thread.Sleep(50);
                h.TogglePause();
                T.Check("voice host: a pause is on disk before the recording ends",
                    Wait(delegate { VoiceSession x = VoiceSession.Load(dir); return x.Pauses.Count == 1 && x.State == VoiceSession.Recording; }));
            }
            finally { h.Shutdown(); }

            h = NewHost(tmp, "сбой", mic, sys, delegate(VoiceRecorder r) { r.BeforeWrite = delegate { throw new IOException("диск отвалился"); }; }, 0);
            string said = null;
            h.Trouble += delegate(string why) { if (why.Contains("диск отвалился")) said = why; };
            try
            {
                h.StartRecording();
                T.Check("voice host: a recording that stopped by itself is told about", Wait(delegate { return said != null; }));
                T.Check("voice host: and is closed", Wait(delegate { return h.Recorder == null && !h.Starting && !h.Stopping; }));
            }
            finally { h.Shutdown(); }

            h = NewHost(tmp, "выход", mic, sys, null, 700);
            h.StartRecording();
            Thread.Sleep(100);
            h.Shutdown();
            List<VoiceSession> all = VoiceSession.List(h.Settings.Folder);
            T.Check("voice host: exit in the middle of a start leaves a closed recording", all.Count == 1 && all[0].State == VoiceSession.Recorded && h.Recorder == null && !h.Starting,
                all.Count + (all.Count > 0 ? all[0].State : ""));
        }
    }
}
