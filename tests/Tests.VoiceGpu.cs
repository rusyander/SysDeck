// SysDeck — тесты «Записи разговора» на видеокарте: какая карта годится, какой комплект ставится и что происходит,
// когда карта отказывает — при проверке, посреди расшифровки, во время разговора. Процесс распознавания настоящий.
// Сборка: tests\run-tests.bat voice

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using SysDeck.Voice;

namespace SysDeck.Tests
{
    // Движок, у которого видеокарта кончается после нескольких удачных кусков.
    internal sealed class TiredVoice : IVoiceEngine
    {
        private readonly FakeVoice _e = new FakeVoice();
        private int _left;
        public TiredVoice(int calls) { _left = calls; }

        public List<VoiceWord> Recognize(float[] pcm, int offset, int count)
        {
            if (_left-- <= 0) throw new VoiceEngineException("gpu", "CUDA out of memory");
            return _e.Recognize(pcm, offset, count);
        }

        public List<VoiceSpan> FindSpeech(float[] pcm, int offset, int count, double maxSeconds) { return _e.FindSpeech(pcm, offset, count, maxSeconds); }
        public List<VoiceTurn> Diarize(float[] pcm, int offset, int count, int speakers, Action<double> progress) { return _e.Diarize(pcm, offset, count, speakers, progress); }
        public float[] Embed(float[] pcm, IList<VoiceSpan> spans) { return _e.Embed(pcm, spans); }
        public IVoiceTracker Tracker() { return _e.Tracker(); }
        public void Dispose() { _e.Dispose(); }
    }

    internal static class VoiceGpuTests
    {
        private static string Exe { get { return Assembly.GetExecutingAssembly().Location; } }

        public static void Run(string tmp)
        {
            Cards();
            Card();
            Kit();
            Tail(Path.Combine(tmp, "хвост"));
            Choice(Path.Combine(tmp, "выбор"));
            Fallback(Path.Combine(tmp, "отказ"));
            Voices();
        }

        private static void Cards()
        {
            Func<string, bool> all = delegate { return true; }, none = delegate { return false; };
            T.Eq("voice gpu: a fitting card", null, VoiceGpu.Verdict("621.01, 24564, 8.9\r\n", all));
            T.Eq("voice gpu: the oldest card that fits", null, VoiceGpu.Verdict("580.00, 4096, 7.5\n", all));
            T.Eq("voice gpu: no answer — nothing to say", "", VoiceGpu.Verdict("", all));
            T.Eq("voice gpu: nvidia-smi without a driver", "", VoiceGpu.Verdict("NVIDIA-SMI has failed because it couldn't communicate, with the driver, now\n", all));
            T.Eq("voice gpu: a card that hides its numbers", "", VoiceGpu.Verdict("621.01, [N/A], 8.9\n", all));
            string old = VoiceGpu.Verdict("621.01, 8192, 6.1\n", all), small = VoiceGpu.Verdict("621.01, 2048, 7.5\n", all),
                driver = VoiceGpu.Verdict("551.86, 8192, 8.6\n", all), cpp = VoiceGpu.Verdict("621.01, 8192, 8.6\n", none);
            T.Check("voice gpu: an old card is named as old", old != null && old.Contains("GTX 16xx"), old);
            T.Check("voice gpu: too little memory", small != null && small.Contains("4 "), small);
            T.Check("voice gpu: an old driver is named with both versions", driver != null && driver.Contains("551.86") && driver.Contains("580"), driver);
            T.Check("voice gpu: the missing Windows package is named", cpp != null && cpp.Contains("Visual C++"), cpp);
            T.Eq("voice gpu: of two cards the fitting one decides", null, VoiceGpu.Verdict("621.01, 2048, 5.0\n621.01, 8192, 8.6\n", all));
            T.Eq("voice gpu: of two unfit cards the fixable reason is told", driver, VoiceGpu.Verdict("551.86, 8192, 8.6\n551.86, 2048, 5.0\n", all));
        }

        // Настоящая карта этого компьютера: ответ зависит от него, проверяется, что он быстрый и осмысленный.
        private static void Card()
        {
            System.Diagnostics.Stopwatch w = System.Diagnostics.Stopwatch.StartNew();
            string why = VoiceGpu.Probe();
            T.Check("voice gpu: this computer's card is asked", w.ElapsedMilliseconds < 11000 && (why == null || why.Length == 0 || why.Length > 40), w.ElapsedMilliseconds + " ms " + (why ?? "fits"));
        }

        private static void Kit()
        {
            List<string> files = new List<string>();
            Dictionary<string, string> titles = new Dictionary<string, string>();
            foreach (VoicePart p in VoicePackage.GpuParts())
            {
                bool pinned = p.Url.StartsWith("https://") && p.Sha.Length == 64 && p.Size > 0 && !p.Url.Contains("/resolve/main/") && !p.Url.Contains("latest");
                foreach (VoicePart.InnerFile f in p.Inner) pinned &= f.Sha.Length == 64 && f.Size > 0 && f.Size < 600L << 20;
                T.Check("voice kit: gpu kit pins " + p.File, pinned, p.Url);
                T.Check("voice kit: its own title for " + p.File, !titles.ContainsKey(p.Title), p.Title);
                titles[p.Title] = p.File;
                if (p.Inner.Length == 0) files.Add("K:\\" + p.File);
                foreach (VoicePart.InnerFile f in p.Inner) files.Add("K:\\" + f.File);
            }
            foreach (VoicePart p in VoicePackage.Parts())
                T.Check("voice kit: the fallback is inside the gpu kit: " + p.File, Array.Exists(VoicePackage.GpuParts(), delegate(VoicePart g) { return g.File == p.File && g.Sha == p.Sha; }));

            foreach (bool gpu in new bool[] { false, true })
            {
                VoiceModelPaths m = VoicePackage.Paths("K:\\", gpu);
                List<string> need = new List<string>(new string[] { m.Encoder, m.Decoder, m.Joiner, m.Tokens, m.Vad, m.Segmentation, m.Embedding, m.Runtime.File, m.Api.File });
                foreach (VoiceLib l in m.GpuLibs) need.Add(l.File);
                if (gpu) { need.Add(m.Voices); need.Add(m.Voices + "_data"); }
                else T.Eq("voice kit: without a card the voices are told apart by the processor", null, m.Voices);
                T.Eq("voice kit: every file of the engine is downloaded, gpu=" + gpu, "", string.Join(" ", need.FindAll(delegate(string f) { return !files.Contains(f); }).ToArray()));
                T.Check("voice kit: runtime of its own folder, gpu=" + gpu, m.Runtime.File == (gpu ? @"K:\gpu\onnxruntime.dll" : @"K:\engine\onnxruntime.dll") && m.Api.File == @"K:\engine\sherpa-onnx-c-api.dll", m.Runtime.File);
                T.Eq("voice kit: graphics libraries checked before loading, gpu=" + gpu, gpu ? 12 : 0, m.GpuLibs.Count);
            }
        }

        // Вместо модели — счётчик окон: голос 0 звучит, пока есть звук, голос 1 — каждую вторую секунду.
        private sealed class Windows
        {
            internal int Count, MaxContext;
            internal bool Shapes = true;
            private long _frame;

            internal float[][] Run(float[] mel, int melFrames, float[] context, int contextFrames, long[] mask)
            {
                Count++;
                MaxContext = Math.Max(MaxContext, contextFrames);
                int rows = (melFrames + 7) / 8, real = 0;
                foreach (long m in mask) real += (int)m;
                Shapes &= mel.Length == melFrames * 128 && mask.Length == contextFrames + rows && context.Length >= contextFrames * 512 && real > contextFrames && real <= mask.Length;
                float[] logits = new float[(contextFrames + rows) * 8 * 8];
                for (int i = 0; i < logits.Length; i++) logits[i] = -5;
                for (int f = 0; f < melFrames; f++)
                {
                    float top = -100;
                    for (int b = 0; b < 128; b++) top = Math.Max(top, mel[f * 128 + b]);
                    int at = (contextFrames * 8 + f) * 8;
                    if (top > -8 && top != 0) logits[at] = 5;
                    if ((_frame + f) / 100 % 2 == 1) logits[at + 1] = 5;
                }
                _frame += 2720;
                return new float[][] { logits, new float[rows * 512], new float[512] };
            }
        }

        private static string Show(List<VoiceTurn> turns)
        {
            return string.Join(" ", turns.ConvertAll<string>(delegate(VoiceTurn t) { return string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0}:{1:0.00}-{2:0.00}", t.Speaker, t.Start, t.End); }).ToArray());
        }

        private static string Bits(NemoStream s) { return Convert.ToBase64String(new List<byte>(s.Masks).ToArray()); }

        private static void Voices()
        {
            byte[] masks = new byte[600];
            for (int i = 0; i < 600; i++)
                masks[i] = (byte)((i >= 100 && i < 200 || i >= 240 && i < 300 || i >= 350 && i < 400 ? 1 : 0) | (i >= 180 && i < 260 ? 4 : 0) | (i >= 500 && i < 529 ? 2 : 0));
            T.Eq("voice turns: short pauses are bridged, long ones and overlaps are kept, a click is dropped", "0:1.00-3.00 2:1.80-2.60 0:3.50-4.00", Show(NemoStream.Turns(masks, 0.3, 0.5)));

            // 100 с: тишина, гудок с 10-й по 90-ю секунду.
            float[] pcm = FakeVoice.Silence(100);
            for (int i = 10 * 16000; i < 90 * 16000; i++) pcm[i] = (float)(0.3 * Math.Sin(2 * Math.PI * 440 * i / 16000));
            Windows all = new Windows();
            NemoStream one = new NemoStream(all.Run);
            one.Accept(pcm, 0, pcm.Length);
            one.Finish();
            T.Eq("voice windows: a mask for every 10 ms", 10000, one.Masks.Count);
            List<VoiceTurn> tone = NemoStream.Turns(one.Masks, 0.3, 0.5).FindAll(delegate(VoiceTurn t) { return t.Speaker == 0; });
            T.Check("voice windows: the sound is where it was", tone.Count == 1 && Math.Abs(tone[0].Start - 10) < 0.03 && Math.Abs(tone[0].End - 90) < 0.03, Show(tone));
            T.Check("voice windows: sizes agree with each other", all.Shapes && all.Count == 4, all.Count.ToString());

            NemoStream many = new NemoStream(new Windows().Run);
            int[] sizes = { 1, 159, 16000, 70001, 7, 486400 };
            for (int at = 0, k = 0; at < pcm.Length; k++)
            {
                int n = Math.Min(sizes[k % sizes.Length], pcm.Length - at);
                many.Accept(pcm, at, n);
                at += n;
            }
            many.Finish();
            T.Eq("voice windows: how the sound is cut into pieces changes nothing", Bits(one), Bits(many));

            Windows hour = new Windows();
            NemoStream longer = new NemoStream(hour.Run);
            for (int i = 0; i < 9; i++) longer.Accept(pcm, 0, pcm.Length);
            longer.Finish();
            T.Check("voice windows: the memory of the voices does not grow with the recording", longer.Masks.Count == 90000 && hour.Shapes && hour.MaxContext > 264 && hour.MaxContext <= 264 + 340 + 40, hour.MaxContext.ToString());

            NemoStream scrap = new NemoStream(new Windows().Run);
            scrap.Accept(pcm, 0, 100);
            scrap.Finish();
            T.Eq("voice windows: a scrap of sound has no voices", 0, NemoStream.Turns(scrap.Masks, 0.3, 0.5).Count);

            NemoTracker broken = new NemoTracker(delegate { throw new OrtException("CUDA out of memory"); });
            string code = "";
            try { broken.Accept(pcm, 0, pcm.Length); broken.Finish(); }
            catch (VoiceEngineException ex) { code = ex.Code; }
            T.Eq("voice windows: a failure of the card is told as such", "gpu", code);
            string said = new OrtException("CUDA failure 100: no device ; GPU=0 ; hostname=HOME-PC ; file=x.cc ; line=5\n   at stack").Message;
            VoiceEngineException refused = SherpaVoiceEngine.Refused(true, "recognize");
            T.Check("voice gpu: a refusal of the card is told in words", refused.Code == "gpu" && refused.Message.Contains(Tr.S("видеопамяти", "video memory")), refused.Message);
            T.Eq("voice gpu: without the card the code stays", "recognize", SherpaVoiceEngine.Refused(false, "recognize").Code);
            T.Check("voice windows: the computer's name stays out of messages", said.StartsWith("CUDA failure 100") && !said.Contains("HOME-PC") && !said.Contains("stack"), said);
        }

        private static string Try(VoiceSetup s)
        {
            try { s.Run(); return null; }
            catch (VoiceSetupException ex) { return ex.Message; }
        }

        private static void Tail(string dir)
        {
            VoiceServer s = new VoiceServer();
            try
            {
                byte[] body = TvSetupTests.Pattern(50000, 11), tail = { 1, 2, 3, 4, 5 }, whole = new byte[50005];
                body.CopyTo(whole, 0);
                tail.CopyTo(whole, 50000);
                s.Put("/big", body);
                VoicePart p = new VoicePart("модель", s.Base + "/big", @"asr\big.onnx", body.Length, VoiceSetupTests.Sha(body));
                p.Tail = tail;
                p.TailSha = VoiceSetupTests.Sha(whole);
                VoicePart[] kit = { p };
                T.Eq("voice setup: a model with an appended part installs", null, Try(new VoiceSetup(dir, kit, delegate { return null; })));
                string file = Path.Combine(dir, p.File);
                T.Check("voice setup: the part is appended once", VoiceHash.OfFile(file) == p.TailSha && VoiceSetup.Installed(dir, kit));
                s.Forget();
                T.Eq("voice setup: and again", null, Try(new VoiceSetup(dir, kit, delegate { return null; })));
                T.Check("voice setup: nothing is appended or downloaded twice", s.Asked() == "" && new FileInfo(file).Length == whole.Length, s.Asked());
                File.WriteAllBytes(file, body);     // погас свет между загрузкой и дописыванием
                T.Eq("voice setup: a model without its part is not installed", false, VoiceSetup.Installed(dir, kit));
                T.Eq("voice setup: it is fetched anew", null, Try(new VoiceSetup(dir, kit, delegate { return null; })));
                T.Eq("voice setup: and is whole again", p.TailSha, VoiceHash.OfFile(file));
            }
            finally { s.Stop(); }
        }

        private static bool Wait(Func<bool> done)
        {
            System.Diagnostics.Stopwatch w = System.Diagnostics.Stopwatch.StartNew();
            while (!done()) { if (w.ElapsedMilliseconds > 20000) return false; Thread.Sleep(20); }
            return true;
        }

        // Комплект видеокарты для теста: базовый и ещё один файл.
        private static void Kits(VoiceServer server, string tmp, out VoicePart[] cpu, out VoicePart[] gpu)
        {
            float[] sample = FakeVoice.Silence(3);
            FakeVoice.Say(sample, 0.5, 0.5, 300, 500, 700);
            string wav = Path.Combine(tmp, "sample.wav");
            Directory.CreateDirectory(tmp);
            VoiceTests.WriteWav(wav, sample);
            cpu = VoiceSetupTests.Kit(server, File.ReadAllBytes(wav));
            byte[] big = TvSetupTests.Pattern(70000, 13);
            server.Put("/gpu", big);
            List<VoicePart> all = new List<VoicePart>(cpu);
            all.Add(new VoicePart("видеокарта", server.Base + "/gpu", @"gpu\big.dll", big.Length, VoiceSetupTests.Sha(big)));
            gpu = all.ToArray();
        }

        private static void Choice(string tmp)
        {
            VoiceServer server = new VoiceServer();
            VoicePart[] cpu, gpu;
            Kits(server, tmp, out cpu, out gpu);
            string answer = "драйвер старый";
            string data = Path.Combine(tmp, "voice");
            VoiceHost h = new VoiceHost(data, Exe, cpu, gpu, delegate { return answer; });
            try
            {
                h.Look();
                T.Check("voice gpu: an unfit card — the small kit and the reason", Wait(delegate { return h.GpuAdvice == "драйвер старый"; }) && !h.GpuKit && h.PackageBytes == VoiceSetup.TotalBytes(cpu), h.GpuAdvice);
                answer = null;
                h.Look();
                T.Check("voice gpu: the driver was updated — the next look sees it", Wait(delegate { return h.GpuKit; }) && h.GpuAdvice == "" && h.PackageBytes == VoiceSetup.TotalBytes(gpu), h.GpuAdvice);
                answer = "";
                h.Look();
                T.Check("voice gpu: no card — the small kit, no words about it", Wait(delegate { return !h.GpuKit; }) && h.GpuAdvice == "", h.GpuAdvice);
            }
            finally { h.Shutdown(); }

            // «Установить всё» нажали раньше, чем карта ответила: ставится всё равно то, что ей подходит.
            h = new VoiceHost(data, Exe, cpu, gpu, delegate { Thread.Sleep(300); return null; });
            try
            {
                h.Install();
                T.Check("voice gpu: install waits for the card's answer", Wait(delegate { return h.Installed; }) && h.GpuKit && h.OnGpu && File.Exists(Path.Combine(data, @"gpu\big.dll")), h.InstallError);
                T.Check("voice gpu: the check itself ran on the card", Runs(data) == "selfcheck:gpu", Runs(data));
                VoiceHost again = new VoiceHost(data, Exe, cpu, gpu, delegate { return ""; });
                T.Check("voice gpu: remembered after a restart", again.Installed && again.OnGpu);
                again.RemoveModels();
                T.Check("voice gpu: removal takes the graphics card's files too", !again.Installed && !File.Exists(Path.Combine(data, @"gpu\big.dll")));
                again.Shutdown();
            }
            finally { h.Shutdown(); server.Stop(); }
        }

        // Что и на чём запускалось: пишет дочерний процесс (VoiceWorkerTests.Engine).
        private static string Runs(string data)
        {
            string f = Path.Combine(data, "runs");
            string r = File.Exists(f) ? string.Join(" ", Lines(f)) : "";
            File.Delete(f);
            return r;
        }

        // Дочерний процесс может ещё дописывать строку: читаем, не мешая ему.
        private static string[] Lines(string f)
        {
            using (FileStream s = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (StreamReader r = new StreamReader(s))
                return r.ReadToEnd().Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);
        }

        private static void Behave(string data, string how) { File.WriteAllText(Path.Combine(data, "behave"), how); }

        private static void Again(VoiceHost h, VoiceSession s)
        {
            h.Transcribe(s);
            Wait(delegate { return h.Transcribing != null; });
            Wait(delegate { return h.Transcribing == null; });
        }

        private static void Fallback(string tmp)
        {
            VoiceServer server = new VoiceServer();
            VoicePart[] cpu, gpu;
            Kits(server, tmp, out cpu, out gpu);
            string data = Path.Combine(tmp, "voice"), folder = Path.Combine(tmp, "разговоры");
            float[] mic, sys;
            VoiceTests.Dialog(out mic, out sys);
            Directory.CreateDirectory(data);
            Behave(data, "gpu-crash");
            VoiceHost h = new VoiceHost(data, Exe, cpu, gpu, delegate { return null; });
            try
            {
                VoiceSettings o = h.Settings;
                o.Folder = folder;
                h.Apply(o);
                h.Install();
                T.Check("voice gpu: the card fails the check — installed for the processor", Wait(delegate { return h.Installed; }) && !h.OnGpu && h.InstallError == "", h.InstallError);
                T.Eq("voice gpu: both were tried", "selfcheck:gpu selfcheck:cpu", Runs(data));
                T.Check("voice gpu: and it is said", h.GpuNote.Contains("0xC0000005"), h.GpuNote);
                VoiceHost again = new VoiceHost(data, Exe, cpu, gpu, delegate { return null; });
                T.Check("voice gpu: a card that failed the check is not used after a restart", again.Installed && !again.OnGpu);
                again.Shutdown();

                Behave(data, "");
                h.RemoveModels();
                h.Install();
                T.Check("voice gpu: installed anew, the card works", Wait(delegate { return h.Installed; }) && h.OnGpu && h.GpuNote == "", h.InstallError + h.GpuNote);
                Runs(data);

                VoiceSession s = VoiceTests.Session(VoiceSession.NewDir(folder, new DateTime(2026, 1, 2, 3, 4, 5)), mic, sys);
                s.State = VoiceSession.Recorded;
                s.Save();
                Again(h, s);
                T.Check("voice gpu: transcribes on the card", s.State == VoiceSession.Done && Runs(data) == "transcribe:gpu" && h.GpuNote == "", s.Error);
                string text = File.ReadAllText(s.ExistingText());

                Behave(data, "gpu-tired");
                Again(h, s);
                T.Check("voice gpu: the card gives up midway — the processor finishes", s.State == VoiceSession.Done && s.Error == "" && Runs(data) == "transcribe:gpu transcribe:cpu", s.State + " " + s.Error);
                T.Check("voice gpu: the note names the reason", h.GpuNote.Contains("out of memory"), h.GpuNote);
                T.Eq("voice gpu: the text is the same", text, File.ReadAllText(s.ExistingText()));

                Behave(data, "model");
                Again(h, s);
                T.Check("voice gpu: both fail — an error, not a loop", s.Error.Length > 0 && Runs(data) == "transcribe:gpu transcribe:cpu", s.Error);

                Behave(data, "hang");
                h.Transcribe(s);
                string runs = Path.Combine(data, "runs");
                Wait(delegate { return File.Exists(runs); });
                h.CancelTranscribe();
                Wait(delegate { return h.Transcribing == null; });
                T.Eq("voice gpu: cancelled is not failed — no second run", "transcribe:gpu", Runs(data));

                Behave(data, "");
                VoiceSession gone = new VoiceSession();
                gone.Dir = Path.Combine(folder, "нет такой");
                Again(h, gone);
                T.Eq("voice gpu: a missing recording is not the card's fault", "transcribe:gpu", Runs(data));

                Behave(data, "gpu-tired");
                h.StartRecorder = delegate(VoiceRecordOptions r, string dir)
                {
                    VoiceTests.FakeSource a = VoiceTests.FakeSource.From16(mic), b = VoiceTests.FakeSource.From16(sys);
                    return new VoiceRecorder(dir, a, b, delegate { a.Stop(); b.Stop(); }, delegate { }, delegate { }, null);
                };
                h.StartRecording();
                Wait(delegate { return File.Exists(runs) && Lines(runs).Length == 2 && h.LivePhrases.Count >= 3; });
                Thread.Sleep(1500);
                List<VoicePhrase> live = h.LivePhrases;
                Dictionary<string, int> seen = new Dictionary<string, int>();
                bool twice = false;
                foreach (VoicePhrase p in live) { twice |= seen.ContainsKey(p.Text); seen[p.Text] = 1; }
                T.Check("voice gpu: live text goes on without the card, nothing is said twice", live.Count >= 3 && !twice && h.GpuNote.Length > 0, live.Count + " " + twice + " " + h.GpuNote);
                T.Eq("voice gpu: live runs", "live:gpu live:cpu", Runs(data));
            }
            finally { h.Shutdown(); server.Stop(); }
        }
    }
}
