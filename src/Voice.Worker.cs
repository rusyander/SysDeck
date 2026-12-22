// SysDeck — «Запись разговора»: дочерний процесс того же exe (--voice-worker <файл задания>), в котором живёт движок речи.
// Нативная библиотека при сбое роняет процесс целиком — пусть это будет не окно и не запись. Общение — строки JSON
// в stdout; stdin: «stop» — закончить, конец потока — родителя больше нет, выходим.
// Сборка: build.bat (csc.exe из .NET Framework 4.x компилирует все src\*.cs).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace SysDeck.Voice
{
    internal sealed class VoiceJob
    {
        public const string SelfCheck = "selfcheck", Live = "live", Transcribe = "transcribe";

        public string Mode = "", DataDir = "", SessionDir = "";
        public int Threads = 2;
        public bool English, Gpu;

        public string ToJson()
        {
            JVal o = JVal.NewObj();
            o.Set("mode", JVal.NewStr(Mode));
            o.Set("data", JVal.NewStr(DataDir));
            o.Set("session", JVal.NewStr(SessionDir));
            o.Set("threads", JVal.NewNum(Threads.ToString(CultureInfo.InvariantCulture)));
            o.Set("english", JVal.NewNum(English ? "1" : "0"));
            o.Set("gpu", JVal.NewNum(Gpu ? "1" : "0"));
            return Jsn.Write(o);
        }

        public static VoiceJob FromJson(string text)
        {
            JVal o = Jsn.Parse(text);
            VoiceJob j = new VoiceJob();
            j.Mode = o.GetStr("mode") ?? "";
            j.DataDir = o.GetStr("data") ?? "";
            j.SessionDir = o.GetStr("session") ?? "";
            int.TryParse(o.GetStr("threads") ?? "2", NumberStyles.Integer, CultureInfo.InvariantCulture, out j.Threads);
            j.English = o.GetStr("english") == "1";
            j.Gpu = o.GetStr("gpu") == "1";
            return j;
        }
    }

    internal static class VoiceWorker
    {
        public const string Switch = "--voice-worker";

        // Тесты подставляют свой движок: сам процесс, каналы и задание при этом настоящие.
        internal static Func<VoiceJob, IVoiceEngine> EngineFactory = delegate(VoiceJob j)
        {
            return new SherpaVoiceEngine(VoicePackage.Paths(j.DataDir, j.Gpu), j.Threads, VoicePackage.ClusterThreshold);
        };

        private static readonly object OutGate = new object();
        private static Stream _out;
        private static volatile bool _stop;

        [DllImport("kernel32.dll")] private static extern uint SetErrorMode(uint mode);

        public static bool TryRun(string[] args, out int exitCode)
        {
            exitCode = 0;
            int at = args == null ? -1 : Array.IndexOf(args, Switch);
            if (at < 0 || at + 1 >= args.Length) return false;
            SetErrorMode(0x0001 | 0x0002);      // сбой библиотеки — код выхода, а не окно «Программа не отвечает»
            exitCode = Execute(args[at + 1]);
            return true;
        }

        private static int Execute(string jobFile)
        {
            _out = Console.OpenStandardOutput();
            try
            {
                try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal; }
                catch (System.ComponentModel.Win32Exception) { }
                VoiceJob job = VoiceJob.FromJson(File.ReadAllText(jobFile, Encoding.UTF8));
                Tr.En = job.English;
                WatchInput();
                using (IVoiceEngine e = EngineFactory(job))
                {
                    if (job.Mode == VoiceJob.SelfCheck) RunSelfCheck(e, VoicePackage.SamplePath(job.DataDir));
                    else if (job.Mode == VoiceJob.Live) new VoiceLive(e, job.SessionDir, delegate { return _stop; }, Phrase).Run();
                    else if (job.Mode == VoiceJob.Transcribe) RunTranscribe(e, job.SessionDir);
                    else throw new VoiceEngineException("job", "unknown mode " + job.Mode);
                }
                Send("done", null);
                return 0;
            }
            catch (VoiceEngineException ex) { return Fail(ex.Code, ex.Message); }
            catch (IOException ex) { return Fail("io", ex.Message); }
            catch (UnauthorizedAccessException ex) { return Fail("io", ex.Message); }
            catch (OutOfMemoryException ex) { return Fail("memory", ex.Message); }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                return Fail("internal", ex.GetType().Name + ": " + ex.Message);
            }
        }

        private static int Fail(string code, string message)
        {
            Send("error", delegate(JVal o) { o.Set("code", JVal.NewStr(code)); o.Set("message", JVal.NewStr(message)); });
            return 1;
        }

        private static void WatchInput()
        {
            Thread t = new Thread(delegate()
            {
                using (StreamReader r = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8))
                {
                    string line;
                    while ((line = r.ReadLine()) != null) if (line.Trim() == "stop") _stop = true;
                }
                Process.GetCurrentProcess().Kill();     // Environment.Exit ждал бы нативный расчёт
            });
            t.IsBackground = true;
            t.Start();
        }

        internal static void Send(string type, Action<JVal> fill)
        {
            JVal o = JVal.NewObj();
            o.Set("type", JVal.NewStr(type));
            if (fill != null) fill(o);
            // Переводы строк внутри значений Jsn экранирует, остальные — только отступы.
            byte[] b = Encoding.UTF8.GetBytes(Jsn.Write(o).Replace("\n", "") + "\n");
            lock (OutGate) { _out.Write(b, 0, b.Length); _out.Flush(); }
        }

        private static void Phrase(VoicePhrase p) { Send("phrase", delegate(JVal o) { o.Set("phrase", VoiceTranscript.ToJson(p)); }); }

        private static void RunTranscribe(IVoiceEngine e, string dir)
        {
            VoiceSession s = VoiceSession.Load(dir);
            if (s == null) throw new VoiceEngineException("session", "no session in " + dir);
            Stopwatch quiet = Stopwatch.StartNew();
            VoiceTranscriber t = new VoiceTranscriber(e, VoicePackage.LinkThreshold, delegate(string stage, double f)
            {
                if (quiet.ElapsedMilliseconds < 200 && f < 0.9999) return;       // сумма долей бывает чуть меньше единицы
                quiet.Restart();
                Send("progress", delegate(JVal o)
                {
                    o.Set("stage", JVal.NewStr(stage));
                    o.Set("fraction", JVal.NewNum(f.ToString("0.####", CultureInfo.InvariantCulture)));
                });
            });
            VoiceTranscript.Save(s.TranscriptPath, t.Run(s));
        }

        // «Всё готово» говорится только после настоящей расшифровки образца всеми моделями.
        private static void RunSelfCheck(IVoiceEngine e, string sample)
        {
            float[] pcm = VoiceWav.Read(sample, 0, long.MaxValue);
            if (e.FindSpeech(pcm, 0, pcm.Length, VoiceTranscriber.ChunkSeconds).Count == 0) throw new VoiceEngineException("selfcheck", "no speech found");
            StringBuilder text = new StringBuilder();
            foreach (VoiceWord w in e.Recognize(pcm, 0, pcm.Length)) text.Append(VoiceEcho.Plain(w.Text)).Append(' ');
            if (text.ToString().IndexOf(VoicePackage.SampleWord, StringComparison.Ordinal) < 0) throw new VoiceEngineException("selfcheck", "wrong text: " + text);
            IVoiceTracker whole = e.Tracker();
            if (whole != null)
            {
                whole.Accept(pcm, 0, pcm.Length);
                if (whole.Finish().Count == 0) throw new VoiceEngineException("selfcheck", "no voices found on the card");
            }
            List<VoiceTurn> turns = e.Diarize(pcm, 0, pcm.Length, 0, null);
            if (turns.Count == 0) throw new VoiceEngineException("selfcheck", "no voices found");
            if (e.Embed(pcm, VoiceSpeakers.CleanParts(turns, turns[0].Speaker, 30)) == null) throw new VoiceEngineException("selfcheck", "no voice print");
        }
    }

    // Черновой текст по ходу разговора: читает растущие дорожки, законченные фразы сразу отдаёт в окно.
    // Голоса собеседников здесь не разделяются — это делает итоговый проход, которому виден весь разговор.
    internal sealed class VoiceLive
    {
        private const int Rate = VoiceWavWriter.Rate;
        internal const double Behind = 30, Keep = 20, Quiet = 0.6;

        private sealed class Tail
        {
            public string Path, Voice;
            public long At, Heard;          // Heard — докуда громкость уже учтена: незаконченная фраза читается повторно
            public VoiceLevel Level;

            public float[] Read(long from, long count)
            {
                float[] pcm = VoiceWav.Read(Path, from, count);
                int seen = (int)Math.Max(0, Math.Min(pcm.Length, Heard - from));
                Level.Add(pcm, seen, pcm.Length - seen);
                Heard = Math.Max(Heard, from + pcm.Length);
                return VoiceLevel.Raise(pcm, Level.Gain);
            }
        }

        private readonly IVoiceEngine _e;
        private readonly Func<bool> _stop;
        private readonly Action<VoicePhrase> _phrase;
        private readonly Tail _mic, _sys;
        private readonly VoiceEcho.Filter _echo = new VoiceEcho.Filter();

        public VoiceLive(IVoiceEngine e, string dir, Func<bool> stop, Action<VoicePhrase> phrase)
        {
            _e = e; _stop = stop; _phrase = phrase;
            string mic = Path.Combine(dir, VoiceSession.MicFile), sys = Path.Combine(dir, VoiceSession.SystemFile);
            if (File.Exists(mic)) { _mic = new Tail(); _mic.Path = mic; _mic.Voice = VoiceTranscript.Me; _mic.Level = new VoiceLevel(VoiceLevel.MostMic); }
            if (File.Exists(sys)) { _sys = new Tail(); _sys.Path = sys; _sys.Voice = "s"; _sys.Level = new VoiceLevel(VoiceLevel.MostSystem); }
        }

        public void Run()
        {
            while (true)
            {
                bool last = _stop();
                Step(_sys, last);
                Step(_mic, last);
                if (last) return;
                for (int i = 0; i < 10 && !_stop(); i++) Thread.Sleep(100);
            }
        }

        private void Step(Tail t, bool last)
        {
            if (t == null) return;
            long have = VoiceWav.Frames(t.Path);
            if (have - t.At > (long)(Behind * Rate)) t.At = have - (long)(Keep * Rate);     // компьютер не успевает: догоняем
            if (have - t.At < Rate && !last) return;
            float[] pcm = t.Read(t.At, have - t.At);
            double seconds = pcm.Length / (double)Rate;
            float peak = 0;
            foreach (float v in pcm) peak = Math.Max(peak, Math.Abs(v));
            List<VoiceSpan> speech = peak < 0.003f || pcm.Length < 512 ? new List<VoiceSpan>() : _e.FindSpeech(pcm, 0, pcm.Length, VoiceTranscriber.ChunkSeconds);
            if (speech.Count == 0) { t.At += Math.Max(0, pcm.Length - Rate / 2); return; }
            int ready = speech.Count;
            // Последняя фраза ещё звучит — ждём её конца, но не дольше, чем помещается в один отрезок модели.
            if (!last && speech[ready - 1].End > seconds - Quiet && seconds < VoiceTranscriber.ChunkSeconds - 2) ready--;
            if (ready == 0) return;
            float[] sys = t == _mic && _sys != null ? _sys.Read(t.At, pcm.Length) : null;
            List<VoiceSpan> own = speech.GetRange(0, ready);
            if (sys != null) own = _echo.Own(own, VoiceEcho.Envelope(pcm, 0, pcm.Length), VoiceEcho.Envelope(sys, 0, sys.Length));
            foreach (VoiceSpan c in VoiceTranscriber.Chunks(own, seconds))
            {
                int a = (int)(c.Start * Rate), n = Math.Min(pcm.Length, (int)(c.End * Rate)) - a;
                List<VoiceWord> words = _e.Recognize(pcm, a, n);
                if (words.Count == 0) continue;
                VoicePhrase p = new VoicePhrase();
                double at = t.At / (double)Rate + c.Start;
                p.Voice = t.Voice;
                p.Start = at + words[0].Start;
                p.End = at + words[words.Count - 1].End;
                p.Text = string.Join(" ", words.ConvertAll<string>(delegate(VoiceWord w) { return w.Text; }).ToArray());
                _phrase(p);
            }
            t.At += Math.Min(pcm.Length, (long)(speech[ready - 1].End * Rate));
        }
    }
}
