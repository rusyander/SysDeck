// SysDeck — тесты «Записи разговора» целиком: настоящий дочерний процесс (этот же тестовый exe) и путь человека —
// установить, записать, получить текст. Подменены звук (гудки) и движок речи; сбои движка заказываются файлом behave.
// Сборка: tests\run-tests.bat voice

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using SysDeck.Voice;

namespace SysDeck.Tests
{
    internal static class VoiceWorkerTests
    {
        [DllImport("kernel32.dll")] private static extern void TerminateProcess(IntPtr process, uint code);

        // Дочерний процесс теста приходит сюда вместо настоящего движка.
        internal static IVoiceEngine Engine(VoiceJob j)
        {
            string file = Path.Combine(j.DataDir, "behave");
            string how = File.Exists(file) ? File.ReadAllText(file) : "";
            File.AppendAllText(Path.Combine(j.DataDir, "runs"), j.Mode + (j.Gpu ? ":gpu" : ":cpu") + "\r\n");
            if (how == "gpu-tired" && j.Gpu) return new TiredVoice(2);
            if (how == "crash" || how == "gpu-crash" && j.Gpu) TerminateProcess(new IntPtr(-1), 0xC0000005);
            if (how == "hang") Thread.Sleep(60000);
            if (how == "model") throw new VoiceEngineException("model-load", "encoder");
            if (how == "garbage")
            {
                Console.WriteLine("onnxruntime: предупреждение");
                Console.WriteLine("{ не json");
                Console.Error.WriteLine("cpu info");
            }
            return new FakeVoice();
        }

        private static string Exe { get { return Assembly.GetExecutingAssembly().Location; } }

        private static VoiceClient Client(string mode, string data, string session, string how)
        {
            Directory.CreateDirectory(data);
            File.WriteAllText(Path.Combine(data, "behave"), how);
            VoiceJob j = new VoiceJob();
            j.Mode = mode; j.DataDir = data; j.SessionDir = session;
            return new VoiceClient(j, Exe, Path.Combine(data, "worker.log"));
        }

        private static bool Wait(Func<bool> done)
        {
            Stopwatch w = Stopwatch.StartNew();
            while (!done()) { if (w.ElapsedMilliseconds > 20000) return false; Thread.Sleep(20); }
            return true;
        }

        public static void Run(string tmp)
        {
            Directory.CreateDirectory(tmp);
            Process_(tmp);
            Flow(Path.Combine(tmp, "путь"));
        }

        private static void Process_(string tmp)
        {
            string data = Path.Combine(tmp, "данные");
            float[] mic, sys;
            VoiceTests.Dialog(out mic, out sys);
            VoiceSession s = VoiceTests.Session(Path.Combine(tmp, "сеанс"), mic, sys);

            VoiceClient c = Client(VoiceJob.Transcribe, data, s.Dir, "garbage");
            double last = 0;
            c.OnProgress = delegate(string stage, double f) { last = f; };
            T.Check("voice worker: transcribes in another process, foreign lines in stdout are skipped", c.Run(), c.ErrorCode + " " + c.ErrorMessage);
            List<VoicePhrase> p = VoiceTranscript.Load(s.TranscriptPath);
            T.Check("voice worker: the transcript is on disk", p != null && p.Count == 4 && p[1].Voice == "me" && p[1].Text == "w7 w9");
            T.Eq("voice worker: progress reached the window", 1.0, last);
            T.Check("voice worker: the library's words went to the log", File.ReadAllText(Path.Combine(data, "worker.log")).Contains("cpu info"));

            c = Client(VoiceJob.Transcribe, data, s.Dir, "crash");
            T.Check("voice worker: a crash is a named error with the code", !c.Run() && c.ErrorCode == "crashed" && c.ErrorMessage.Contains("0xC0000005"), c.ErrorCode + " " + c.ErrorMessage);
            c = Client(VoiceJob.Transcribe, data, s.Dir, "model");
            T.Check("voice worker: the engine's error arrives with its code", !c.Run() && c.ErrorCode == "model-load", c.ErrorCode);
            T.Check("voice worker: and is told in human words", VoiceHost.Reason(c).Contains("encoder") && VoiceHost.Reason(c).Length > 20, VoiceHost.Reason(c));
            c = Client(VoiceJob.Transcribe, data, Path.Combine(tmp, "нет такого"), "");
            T.Check("voice worker: no session — an error, not silence", !c.Run() && c.ErrorCode == "session", c.ErrorCode);

            c = Client(VoiceJob.Transcribe, data, s.Dir, "hang");
            c.SilenceMs = 1500;
            Stopwatch w = Stopwatch.StartNew();
            T.Check("voice worker: a silent process is stopped", !c.Run() && c.ErrorCode == "hung" && w.ElapsedMilliseconds < 15000, c.ErrorCode + " " + w.ElapsedMilliseconds);

            c = Client(VoiceJob.Transcribe, data, s.Dir, "hang");
            bool ok = true;
            Thread t = new Thread(delegate() { ok = c.Run(); });
            t.Start();
            Thread.Sleep(500);
            c.Cancel();
            T.Check("voice worker: cancel kills a stuck process", t.Join(10000) && !ok && c.Cancelled && c.ErrorCode == "cancelled", c.ErrorCode);

            // Окно погибло: канал stdin закрылся — процесс не остаётся жить один.
            File.WriteAllText(Path.Combine(data, "behave"), "hang");
            VoiceJob j = new VoiceJob();
            j.Mode = VoiceJob.Transcribe; j.DataDir = data; j.SessionDir = s.Dir;
            string job = Path.Combine(tmp, "job.json");
            File.WriteAllText(job, j.ToJson());
            ProcessStartInfo psi = new ProcessStartInfo(Exe, VoiceWorker.Switch + " \"" + job + "\"");
            psi.UseShellExecute = false; psi.CreateNoWindow = true; psi.RedirectStandardInput = true;
            using (Process child = Process.Start(psi))
            {
                bool alive = !child.WaitForExit(700);
                child.StandardInput.Close();
                bool gone = child.WaitForExit(10000);
                if (!gone) child.Kill();
                T.Check("voice worker: does not outlive the window", alive && gone, alive + " " + gone);
            }

            float[] sample = FakeVoice.Silence(3);
            FakeVoice.Say(sample, 0.5, 0.5, 300, 500, 700);
            VoiceTests.WriteWav(VoicePackage.SamplePath(data), sample);
            c = Client(VoiceJob.SelfCheck, data, "", "");
            T.Check("voice worker: the check passes on the sample", c.Run(), c.ErrorMessage);
            VoiceTests.WriteWav(VoicePackage.SamplePath(data), FakeVoice.Silence(3));
            c = Client(VoiceJob.SelfCheck, data, "", "");
            T.Check("voice worker: a deaf engine does not pass the check", !c.Run() && c.ErrorCode == "selfcheck", c.ErrorCode);
        }

        private static void Flow(string tmp)
        {
            string data = Path.Combine(tmp, "voice"), folder = Path.Combine(tmp, "разговоры");
            float[] sample = FakeVoice.Silence(3), mic, sys;
            FakeVoice.Say(sample, 0.5, 0.5, 300, 500, 700);
            VoiceTests.Dialog(out mic, out sys);
            string wav = Path.Combine(tmp, "sample.wav");
            Directory.CreateDirectory(tmp);
            VoiceTests.WriteWav(wav, sample);
            VoiceServer server = new VoiceServer();
            VoiceHost h = new VoiceHost(data, Exe, VoiceSetupTests.Kit(server, File.ReadAllBytes(wav)));
            try
            {
                List<string> busy = new List<string>(), told = new List<string>();
                h.Busy = delegate(string op, bool on) { lock (busy) busy.Add((on ? "+" : "-") + op); };
                h.Finished += delegate(VoiceSession x) { lock (told) told.Add(x == null ? "готово" : Path.GetFileName(x.Dir)); };
                VoiceSettings o = h.Settings;
                o.Folder = folder;
                h.Apply(o);
                h.StartRecorder = delegate(VoiceRecordOptions r, string dir)
                {
                    VoiceTests.FakeSource a = VoiceTests.FakeSource.From16(mic), b = VoiceTests.FakeSource.From16(sys);
                    return new VoiceRecorder(dir, a, b, delegate { a.Stop(); b.Stop(); }, delegate { }, delegate { }, null);
                };

                // Записать можно и до установки: запись дождётся моделей.
                h.StartRecording();
                T.Check("voice flow: records without the models", Wait(delegate { return h.Recording != null; }), h.RecordError);
                Thread.Sleep(300);
                h.StopRecording();
                Wait(delegate { return h.Recorder == null && h.Sessions.Count == 1; });
                T.Eq("voice flow: without the models the recording just waits", VoiceSession.Recorded, h.Sessions[0].State);
                // Прошлая запись, оборванная отключением питания.
                VoiceSession torn = VoiceTests.Session(VoiceSession.NewDir(folder, new DateTime(2026, 1, 2, 3, 4, 5)), mic, sys);
                torn.State = VoiceSession.Recording;
                torn.Save();

                h.Install();
                T.Check("voice flow: one button installs", Wait(delegate { return !h.Installing; }) && h.Installed && h.InstallError == "", h.InstallError);
                T.Check("voice flow: says it is ready", Wait(delegate { lock (told) return told.Contains("готово"); }));
                T.Check("voice flow: both waiting recordings get their text by themselves",
                    Wait(delegate { h.ReloadNow(); return h.Transcribing == null && h.Sessions.TrueForAll(delegate(VoiceSession x) { return x.State == VoiceSession.Done; }); }));

                VoiceSession s = h.Sessions.Find(delegate(VoiceSession x) { return x.Dir != torn.Dir; });
                string text = s.ExistingText() == null ? "" : File.ReadAllText(s.ExistingText());
                T.Check("voice flow: the document says who, when, what", text.Contains(": w7 w9") && text.Contains(" 2: w12 w15 w20") && text.Contains("[00:00:07 · "), text);

                Dictionary<string, string> names = new Dictionary<string, string>();
                names["s2"] = "Анна";
                T.Eq("voice flow: rename succeeds", null, h.Rename(s, names));
                T.Check("voice flow: the name is in the document", File.ReadAllText(s.ExistingText()).Contains("Анна: w12 w15 w20"));
                T.Eq("voice flow: one document, not two", 1, Directory.GetFiles(s.Dir, "*.txt").Length);

                // Переделать и передумать: готовый текст никуда не делся.
                File.WriteAllText(Path.Combine(data, "behave"), "hang");
                h.Transcribe(s);
                Wait(delegate { return h.Transcribing != null; });
                Thread.Sleep(300);
                h.CancelTranscribe();
                Wait(delegate { return h.Transcribing == null; });
                T.Eq("voice flow: cancelled «again» leaves the ready text ready", VoiceSession.Done, VoiceSession.Load(s.Dir).State);
                File.WriteAllText(Path.Combine(data, "behave"), "crash");
                h.Transcribe(s);
                Wait(delegate { return h.Transcribing != null; });
                Wait(delegate { return h.Transcribing == null; });
                VoiceSession left = VoiceSession.Load(s.Dir);
                T.Check("voice flow: failed «again» keeps the text and says why", left.State == VoiceSession.Done && left.Error.Length > 0, left.State + " " + left.Error);
                File.WriteAllText(Path.Combine(data, "behave"), "");

                h.StartRecording();
                Wait(delegate { return h.Recorder != null; });
                T.Check("voice flow: words appear while the conversation goes on", Wait(delegate { return h.LivePhrases.Count > 0; }));
                T.Eq("voice flow: the models cannot be removed under a recording", false, h.CanRemove);
                string mine = h.Recording.Dir;
                h.Shutdown();
                left = VoiceSession.Load(mine);
                T.Check("voice flow: exit closes the recording and keeps it", left != null && left.State == VoiceSession.Recorded && left.Seconds > 0 && h.Recorder == null);
                lock (busy)
                {
                    int open = 0;
                    foreach (string b in busy) open += b[0] == '+' ? 1 : -1;
                    T.Eq("voice flow: every «busy» is taken back", 0, open);
                }
            }
            finally { h.Shutdown(); server.Stop(); }
        }
    }
}
