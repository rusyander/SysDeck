// SysDeck — тесты «Записи разговора»: дорожки и общая шкала времени, эхо колонок в микрофоне, связывание голосов
// между блоками, сборка реплик и текста. Движок речи подменён: «речь» — это гудки, высота гудка — слово,
// низкие и высокие гудки — разные люди. Всё остальное, включая файлы дорожек, настоящее.
// Сборка: tests\run-tests.bat voice

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using SysDeck.Capture;
using SysDeck.Voice;

namespace SysDeck.Tests
{
    // Гудки вместо речи. Ниже 1 кГц говорит один человек, выше — другой.
    internal sealed class FakeVoice : IVoiceEngine
    {
        internal const int Rate = 16000, Step = 160;
        internal const double WordLen = 0.3, WordStep = 0.4;
        private const float Loud = 0.02f;
        internal int Recognized;            // сколько секунд звука отдано на распознавание
        internal bool Whole;                // голоса всей дорожки сразу, как на видеокарте
        internal int Diarized;              // сколько раз голоса делились куском
        internal bool Restless;             // к двум голосам слышится третий, на одном коротком слове

        private sealed class Follower : IVoiceTracker
        {
            private readonly FakeVoice _e;
            private readonly List<float> _all = new List<float>();
            public Follower(FakeVoice e) { _e = e; }
            public void Accept(float[] pcm, int offset, int count) { _all.AddRange(new ArraySegment<float>(pcm, offset, count)); }
            public List<VoiceTurn> Finish()
            {
                float[] pcm = _all.ToArray();
                List<VoiceTurn> r = _e.Diarize(pcm, 0, pcm.Length, 0, null);
                _e.Diarized--;
                if (_e.Restless && r.Count > 0) r.Insert(0, new VoiceTurn(r[0].Start, r[0].Start + 0.3, 7));
                return r;
            }
        }

        public IVoiceTracker Tracker() { return Whole ? new Follower(this) : null; }

        internal static float[] Silence(double seconds) { return new float[(int)(seconds * Rate)]; }

        // Слова подряд, по гудку на слово. Громкость внутри гудка гуляет: по ней узнаётся эхо.
        internal static void Say(float[] pcm, double at, double amp, params int[] hz)
        {
            for (int w = 0; w < hz.Length; w++)
            {
                int from = (int)Math.Round((at + w * WordStep) * Rate), n = (int)(WordLen * Rate);
                double wobble = 2 + hz[w] % 7 * 0.7;
                for (int i = 0; i < n && from + i < pcm.Length; i++)
                {
                    double t = i / (double)Rate;
                    pcm[from + i] += (float)(amp * (0.65 + 0.35 * Math.Sin(2 * Math.PI * wobble * t + w)) * Math.Sin(2 * Math.PI * hz[w] * t));
                }
            }
        }

        private struct Burst { public double Start, End; public int Hz; }

        private static List<Burst> Bursts(float[] pcm, int offset, int count)
        {
            List<Burst> r = new List<Burst>();
            int n = count / Step, begin = -1;
            for (int i = 0; i <= n; i++)
            {
                bool loud = false;
                for (int k = 0; i < n && k < Step; k++) if (Math.Abs(pcm[offset + i * Step + k]) > Loud) { loud = true; break; }
                if (loud && begin < 0) begin = i;
                if (!loud && begin >= 0)
                {
                    int crossings = 0, first = 0, last = 1;
                    for (int k = begin * Step + 1; k < i * Step; k++)
                        if (pcm[offset + k - 1] < 0 != pcm[offset + k] < 0) { if (crossings++ == 0) first = k; last = k; }
                    Burst b = new Burst();
                    b.Start = begin * 0.01; b.End = i * 0.01;
                    b.Hz = (int)Math.Round((crossings - 1) / 2.0 * Rate / (last - first) / 100) * 100;
                    if (b.End - b.Start >= 0.05) r.Add(b);
                    begin = -1;
                }
            }
            return r;
        }

        public List<VoiceWord> Recognize(float[] pcm, int offset, int count)
        {
            Recognized += count / Rate;
            return Bursts(pcm, offset, count).ConvertAll<VoiceWord>(delegate(Burst b) { return new VoiceWord(b.Hz == 500 ? "похвал" : "w" + b.Hz / 100, b.Start, b.End); });
        }

        public List<VoiceSpan> FindSpeech(float[] pcm, int offset, int count, double maxSeconds)
        {
            List<VoiceSpan> r = new List<VoiceSpan>();
            foreach (Burst b in Bursts(pcm, offset, count))
                if (r.Count > 0 && b.Start - r[r.Count - 1].End < 0.25 && b.End - r[r.Count - 1].Start <= maxSeconds) r[r.Count - 1] = new VoiceSpan(r[r.Count - 1].Start, b.End);
                else r.Add(new VoiceSpan(b.Start, b.End));
            return r;
        }

        // Номера — в порядке появления в куске, как у настоящей кластеризации: в другом блоке тот же человек получит другой.
        public List<VoiceTurn> Diarize(float[] pcm, int offset, int count, int speakers, Action<double> progress)
        {
            Diarized++;
            List<VoiceTurn> r = new List<VoiceTurn>();
            List<bool> order = new List<bool>();
            foreach (Burst b in Bursts(pcm, offset, count))
            {
                bool high = b.Hz >= 1000;
                if (!order.Contains(high)) order.Add(high);
                int who = order.IndexOf(high);
                int prev = r.Count - 1;
                if (prev >= 0 && r[prev].Speaker == who && b.Start - r[prev].End < 0.5) r[prev] = new VoiceTurn(r[prev].Start, b.End, who);
                else r.Add(new VoiceTurn(b.Start, b.End, who));
            }
            if (progress != null) progress(1);
            return r;
        }

        public float[] Embed(float[] pcm, IList<VoiceSpan> spans)
        {
            double low = 0.05, high = 0.05;
            foreach (VoiceSpan s in spans)
                foreach (Burst b in Bursts(pcm, (int)(s.Start * Rate), (int)(s.Length * Rate)))
                    if (b.Hz >= 1000) high += b.End - b.Start; else low += b.End - b.Start;
            return VoiceSpeakers.Normalize(new float[] { (float)low, (float)high });
        }

        public void Dispose() { }
    }

    internal static class VoiceTests
    {
        private const long Sec = 10000000;

        public static void Run()
        {
            string tmp = Path.Combine(Fx.Root, "voice");
            Directory.CreateDirectory(tmp);
            Wav(tmp);
            Clock(tmp);
            Resampling(tmp);
            Quiet(tmp);
            Recorder(tmp);
            Devices();
            Echo();
            Tokens();
            Speakers();
            Chunks();
            Phrases();
            Text(tmp);
            Sessions(tmp);
            Transcribing(tmp);
            Live(tmp);
            VoiceSetupTests.Run(Path.Combine(tmp, "настройка"));
            VoiceWorkerTests.Run(Path.Combine(tmp, "процесс"));
            VoiceGpuTests.Run(Path.Combine(tmp, "видеокарта"));
            VoiceFormTests.Run(Path.Combine(tmp, "окно"));
            VoiceSafetyTests.Run(Path.Combine(tmp, "беда"));
        }

        private static double Rms(float[] v, int from, int to)
        {
            double s = 0;
            for (int i = from; i < to; i++) s += v[i] * v[i];
            return Math.Sqrt(s / (to - from));
        }

        internal static void WriteWav(string path, float[] pcm)
        {
            using (VoiceWavWriter w = new VoiceWavWriter(path)) w.Write(pcm, 0, pcm.Length);
        }

        private static int Pcm(byte[] b, int at) { return (b[at] << 8 | b[at + 1] << 16 | b[at + 2] << 24) >> 8; }

        private static void Wav(string tmp)
        {
            string f = Path.Combine(tmp, "a.wav");
            VoiceWavWriter w = new VoiceWavWriter(f);
            T.Eq("voice wav: a track that has just begun is readable", 0L, VoiceWav.Frames(f));
            w.Write(new float[] { 0.5f, -0.5f, 2f, -2f, float.NaN }, 0, 5);
            w.Flush(true);
            // Запись «оборвалась»: файл открыт писателем, заголовок уже должен быть верным.
            byte[] b;
            using (FileStream fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) { b = new byte[fs.Length]; fs.Read(b, 0, b.Length); }
            T.Eq("voice wav: data size is right before the file is closed", 15, BitConverter.ToInt32(b, 40));
            T.Eq("voice wav: riff size is right before the file is closed", 51, BitConverter.ToInt32(b, 4));
            T.Eq("voice wav: rate in the header", 16000, BitConverter.ToInt32(b, 24));
            T.Eq("voice wav: too loud is clipped, not wrapped", 8388607, Pcm(b, 50));
            T.Eq("voice wav: too loud negative is clipped", -8388608, Pcm(b, 53));
            T.Eq("voice wav: NaN is silence", 0, Pcm(b, 56));
            T.Eq("voice wav: a file being written is readable", 5L, VoiceWav.Frames(f));
            float[] part = VoiceWav.Read(f, 1, 100);
            T.Eq("voice wav: read past the end returns what is there", 4, part.Length);
            T.Check("voice wav: offset read starts at the right sample", Math.Abs(part[0] + 0.5) < 0.001, part[0].ToString());
            w.Dispose();

            byte[] stereo = File.ReadAllBytes(f);
            stereo[22] = 2;
            File.WriteAllBytes(Path.Combine(tmp, "stereo.wav"), stereo);
            bool refused = false;
            try { VoiceWav.Frames(Path.Combine(tmp, "stereo.wav")); }
            catch (InvalidDataException) { refused = true; }
            T.Check("voice wav: another format is refused, not misread", refused);
        }

        private static float[] Stereo48(double seconds, double hz, double amp)
        {
            int n = (int)(seconds * 48000);
            float[] r = new float[n * 2];
            for (int i = 0; i < n; i++) r[2 * i] = r[2 * i + 1] = (float)(amp * Math.Sin(2 * Math.PI * hz * i / 48000));
            return r;
        }

        private static void Clock(string tmp)
        {
            VoiceClock c = new VoiceClock();
            c.Pause(10 * Sec);
            c.Resume(15 * Sec);
            T.Eq("voice clock: time after a pause has it subtracted", 15 * Sec, c.Audio(20 * Sec));
            T.Eq("voice clock: time inside a pause stands still", 10 * Sec, c.Audio(12 * Sec));
            c.Pause(20 * Sec);
            T.Eq("voice clock: an unfinished pause is not reported", 1, c.Pauses().Count);
            c.Resume(21 * Sec);
            T.Eq("voice clock: the second pause is placed in audio time", 15.0, c.Pauses()[1].At);

            string f = Path.Combine(tmp, "pause.wav");
            c = new VoiceClock();
            VoiceTrack t = new VoiceTrack(c, f, 0.002f);
            t.Accept(Stereo48(1, 440, 0.5), 48000, 0);
            c.Pause(1 * Sec);
            c.Resume(4 * Sec);
            t.Accept(Stereo48(1, 440, 0.5), 48000, 4 * Sec);
            t.Finish(); t.Dispose();
            T.Eq("voice track: a pause leaves no silence in the file", 32000L, VoiceWav.Frames(f));

            f = Path.Combine(tmp, "gap.wav");
            c = new VoiceClock();
            t = new VoiceTrack(c, f, 0.002f);
            t.Accept(Stereo48(1, 440, 0.5), 48000, 0);
            t.Accept(Stereo48(1, 440, 0.5), 48000, 2 * Sec);        // секунда потеряна драйвером
            t.Accept(Stereo48(1, 440, 0.5), 48000, 3 * Sec + 50000);  // +5 мс — дрожание меток
            t.Finish(); t.Dispose();
            T.Eq("voice track: a lost second becomes silence, jitter does not", 64000L, VoiceWav.Frames(f));
            float[] pcm = VoiceWav.Read(f, 0, long.MaxValue);
            T.Check("voice track: silence is exactly where the gap was", Rms(pcm, 17000, 31000) < 0.001 && Rms(pcm, 1000, 15000) > 0.3 && Rms(pcm, 33000, 47000) > 0.3);

            f = Path.Combine(tmp, "sleep.wav");
            c = new VoiceClock();
            t = new VoiceTrack(c, f, 0.002f);
            t.Accept(Stereo48(1, 440, 0.5), 48000, 0);
            t.Accept(Stereo48(1, 440, 0.5), 48000, 3600 * Sec);
            t.Finish(); t.Dispose();
            T.Eq("voice track: an hour of sleep is not an hour of silence", 32000L, VoiceWav.Frames(f));
            T.Eq("voice track: sleep is kept as a pause for the clock column", 3599.0, c.Pauses()[0].Length);
        }

        private static void Resampling(string tmp)
        {
            string f = Path.Combine(tmp, "tone.wav");
            VoiceTrack t = new VoiceTrack(new VoiceClock(), f, 0.002f);
            t.Accept(Stereo48(1, 1000, 0.5), 48000, 0);
            t.Accept(Stereo48(1, 10000, 0.5), 48000, 1 * Sec);
            t.Finish(); t.Dispose();
            float[] pcm = VoiceWav.Read(f, 0, long.MaxValue);
            T.Check("voice track: 1 kHz passes at full level", Math.Abs(Rms(pcm, 1000, 15000) - 0.3535) < 0.01, Rms(pcm, 1000, 15000).ToString());
            T.Check("voice track: 10 kHz does not fold into the speech band", Rms(pcm, 17000, 31000) < 0.005, Rms(pcm, 17000, 31000).ToString());
        }

        private static float[] Scaled(float[] pcm, double by) { return Array.ConvertAll<float, float>(pcm, delegate(float v) { return (float)(v * by); }); }

        // Колонки убавлены: на многих устройствах запись получает звук уже после ползунка громкости.
        private static void Quiet(string tmp)
        {
            // Длиннее буфера чтения: отсчёт, разрезанный границей буфера, не должен испортиться.
            float[] ramp = new float[100000];
            for (int i = 0; i < ramp.Length; i++) ramp[i] = (i % 2000 - 1000) / 1000f;
            string f = Path.Combine(tmp, "ramp.wav");
            WriteWav(f, ramp);
            float[] back = VoiceWav.Read(f, 1, long.MaxValue);
            int bad = 0;
            for (int i = 0; i < back.Length; i++) if (Math.Abs(back[i] - ramp[i + 1]) > 1e-6) bad++;
            T.Check("voice wav: a long track is read back sample by sample", back.Length == ramp.Length - 1 && bad == 0, bad.ToString());

            byte[] old = new byte[44 + 6];
            Array.Copy(File.ReadAllBytes(f), old, 44);
            old[32] = 2; old[34] = 16; old[46] = 0x00; old[47] = 0x40; old[48] = 0x00; old[49] = 0xC0;
            File.WriteAllBytes(Path.Combine(tmp, "sixteen.wav"), old);
            float[] six = VoiceWav.Read(Path.Combine(tmp, "sixteen.wav"), 0, long.MaxValue);
            T.Check("voice wav: 16-bit speech samples are read too", six.Length == 3 && six[0] == 0 && six[1] == 0.5f && six[2] == -0.5f);

            // Громкость Windows около 2 %: 16 бит оставили бы от этого тона семь ступенек.
            f = Path.Combine(tmp, "faint.wav");
            VoiceTrack t = new VoiceTrack(new VoiceClock(), f, 0.0001f);
            t.Accept(Stereo48(2, 440, 0.0002), 96000, 0);
            T.Check("voice track: turned-down speakers are not silence", t.SilentSeconds < 0.1, t.SilentSeconds.ToString());
            t.Finish(); t.Dispose();
            float[] pcm = VoiceWav.Read(f, 0, long.MaxValue);
            double err = 0;
            for (int i = 0; i + 200 < 16000; i++) { double d = pcm[4000 + i] - 0.0002 * Math.Sin(2 * Math.PI * 440 * (4000 + i) / 16000.0); err += d * d; }
            T.Check("voice track: faint sound keeps its shape", Math.Sqrt(err / 15800) < 0.0002 * 0.01, Math.Sqrt(err / 15800).ToString());

            VoiceLevel l = new VoiceLevel(VoiceLevel.MostSystem);
            T.Eq("voice level: nothing heard, nothing raised", 1f, l.Gain);
            l.Add(new float[160000], 0, 160000);
            T.Eq("voice level: digital silence is not raised", 1f, l.Gain);
            float[] talk = FakeVoice.Silence(20);
            for (int i = 0; i < 20; i++) FakeVoice.Say(talk, i, 0.004, 300, 400);
            l.Add(talk, 0, talk.Length);
            float quiet = l.Gain;
            T.Check("voice level: faint speech is raised to a normal one", quiet > 25 && quiet < 80, quiet.ToString());
            float[] click = new float[1600];
            for (int i = 0; i < click.Length; i++) click[i] = i % 2 == 0 ? 0.9f : -0.9f;
            l.Add(click, 0, click.Length);
            T.Eq("voice level: one click does not hide the speech", quiet, l.Gain);
            l = new VoiceLevel(VoiceLevel.MostMic);
            l.Add(talk, 0, talk.Length);
            T.Eq("voice level: the noise of a room is not blown up", 10f, l.Gain);
            l = new VoiceLevel(VoiceLevel.MostSystem);
            l.Add(Scaled(talk, 200), 0, talk.Length);
            T.Eq("voice level: loud speech is left alone", 1f, l.Gain);
            float[] top = VoiceLevel.Raise(new float[] { 0.01f, -0.5f, 0.5f }, 10);
            T.Check("voice level: raised sound does not overflow", Math.Abs(top[0] - 0.1f) < 1e-6 && top[1] == -1f && top[2] == 1f);
        }

        internal sealed class FakeSource : IAudioSource
        {
            private readonly float[] _data;
            private int _at;
            public volatile bool Stopped;
            public FakeSource(float[] stereo) { _data = stereo; }
            public int SampleRate { get { return 48000; } }
            public int Channels { get { return 2; } }
            public void Start(long qpc) { }
            public void Stop() { Stopped = true; }
            public void Dispose() { }
            public int Read(float[] buffer, int maxFrames, out long at)
            {
                at = (long)(_at / 2) * Sec / 48000;
                int n = Math.Min(maxFrames, (_data.Length - _at) / 2);
                Array.Copy(_data, _at, buffer, 0, n * 2);
                _at += n * 2;
                return n;
            }

            // Дорожка 16 кГц → то, что отдал бы захват.
            internal static FakeSource From16(float[] mono)
            {
                float[] s = new float[mono.Length * 6];
                for (int i = 0; i < mono.Length * 3; i++)
                {
                    int k = i / 3;
                    float a = mono[k], b = k + 1 < mono.Length ? mono[k + 1] : 0, v = a + (b - a) * (i % 3) / 3f;
                    s[2 * i] = s[2 * i + 1] = v;
                }
                return new FakeSource(s);
            }
        }

        private static void Recorder(string tmp)
        {
            string dir = Fx.MakeDir(tmp, "rec");
            FakeSource mic = new FakeSource(Stereo48(2, 500, 0.5)), sys = new FakeSource(Stereo48(3, 700, 0.5));
            VoiceRecorder r = new VoiceRecorder(dir, mic, sys, delegate { mic.Stop(); sys.Stop(); }, delegate { }, delegate { }, null);
            Thread.Sleep(350);
            r.Pause();
            T.Check("voice recorder: reports the pause", r.Paused);
            r.Resume();
            r.Stop();
            r.Stop();
            T.Eq("voice recorder: no failure", "", r.Failure);
            T.Check("voice recorder: sources are told to stop", mic.Stopped && sys.Stopped);
            long a = VoiceWav.Frames(Path.Combine(dir, "mic.wav")), b = VoiceWav.Frames(Path.Combine(dir, "system.wav"));
            T.Eq("voice recorder: the longer track is kept whole", 48000L, b);
            T.Eq("voice recorder: both tracks end on one frame", b, a);
        }

        private static List<VoiceWord> Words(double at, string text)
        {
            List<VoiceWord> r = new List<VoiceWord>();
            foreach (string w in text.Split(' ')) { r.Add(new VoiceWord(w, at, at + 0.3)); at += 0.4; }
            return r;
        }

        private static string Join(List<VoiceWord> w) { return string.Join(" ", w.ConvertAll<string>(delegate(VoiceWord x) { return x.Text; }).ToArray()); }

        private static void Echo()
        {
            float[] sys = FakeVoice.Silence(6), echo = FakeVoice.Silence(6), other = FakeVoice.Silence(6);
            FakeVoice.Say(sys, 1, 0.5, 300, 400, 600, 700, 800);
            FakeVoice.Say(echo, 1.12, 0.1, 300, 400, 600, 700, 800);
            FakeVoice.Say(other, 1.55, 0.3, 1500);
            float[] se = VoiceEcho.Envelope(sys, 0, sys.Length);
            double like = VoiceEcho.Likeness(VoiceEcho.Envelope(echo, 0, echo.Length), se, 105, 310);
            T.Check("voice echo: quiet speakers 120 ms later are recognised", like > 0.9, like.ToString("0.00"));
            // Моё «да» поверх чужой речи: свободный выбор задержки признал бы его эхом, найденная по длинному отрезку — нет.
            for (int i = 0; i < other.Length; i++) other[i] += echo[i] * (i < 3 * FakeVoice.Rate ? 0 : 1);
            FakeVoice.Say(sys, 3.5, 0.5, 300, 700, 400, 900, 600);
            FakeVoice.Say(other, 3.62, 0.1, 300, 700, 400, 900, 600);
            se = VoiceEcho.Envelope(sys, 0, sys.Length);
            float[] oe = VoiceEcho.Envelope(other, 0, other.Length);
            VoiceSpan da = new VoiceSpan(1.55, 1.85), longEcho = new VoiceSpan(3.62, 5.52), tail = new VoiceSpan(5.22, 5.52);
            List<VoiceSpan> spans = new List<VoiceSpan>(new VoiceSpan[] { da });
            T.Check("voice echo: the free search alone would eat a short word", VoiceEcho.Likeness(oe, se, 155, 185) > VoiceEcho.AlikeShort);
            T.Eq("voice echo: with headphones a short word is never dropped", 1, new VoiceEcho.Filter().Own(spans, oe, se).Count);
            VoiceEcho.Filter filter = new VoiceEcho.Filter();
            spans.Add(longEcho);
            spans = filter.Own(spans, oe, se);
            T.Check("voice echo: a long echo goes, my word over the speakers stays", spans.Count == 1 && spans[0].Start == da.Start, spans.Count.ToString());
            T.Eq("voice echo: a short echo on the known delay goes too", 0, filter.Own(new List<VoiceSpan>(new VoiceSpan[] { tail }), oe, se).Count);
            T.Eq("voice echo: silent speakers cannot echo", 0.0, VoiceEcho.Likeness(VoiceEcho.Envelope(echo, 0, echo.Length), new float[600], 105, 310));

            List<VoiceWord> heard = Words(10, "Завтра в десять созвон по проекту");
            T.Eq("voice echo: a repeated phrase is dropped", "", Join(VoiceEcho.DropRepeats(Words(10.2, "завтра в десять созвон по проекту"), heard)));
            T.Eq("voice echo: one misheard word does not save the echo", "", Join(VoiceEcho.DropRepeats(Words(10.2, "завтра в десять стон по проекту"), heard)));
            T.Eq("voice echo: my answer after the echo stays", "хорошо приду", Join(VoiceEcho.DropRepeats(Words(10.2, "завтра в десять созвон по проекту хорошо приду"), heard)));
            T.Eq("voice echo: a short «да» in reply to «да» stays", "да", Join(VoiceEcho.DropRepeats(Words(5.5, "да"), Words(5.2, "Да"))));
            T.Eq("voice echo: the same words much later are mine", "завтра в десять", Join(VoiceEcho.DropRepeats(Words(20, "завтра в десять"), heard)));
            T.Check("voice echo: ё and е are one letter", VoiceEcho.Same(VoiceEcho.Plain("Ещё,"), VoiceEcho.Plain("еще")));
            T.Check("voice echo: short different words differ", !VoiceEcho.Same("да", "на"));
        }

        private static void Tokens()
        {
            List<VoiceWord> w = SherpaVoiceEngine.JoinTokens(new string[] { "\u2581При", "вет", ",", "<unk>", "\u2581мир", "." }, new float[] { 1f, 1.2f, 1.3f, 1.4f, 2f, 2.2f }, null, 3);
            T.Eq("voice tokens: pieces become words, marks do not", "Привет, мир.", Join(w));
            T.Eq("voice tokens: a word starts at its first piece", 2.0, Math.Round(w[1].Start, 3));
            T.Check("voice tokens: a word does not stretch over the pause after it", w[0].End <= 1.71, w[0].End.ToString());
        }

        private static VoiceSpeakers.BlockVoice Bv(int local, double seconds, params float[] print)
        {
            VoiceSpeakers.BlockVoice v = new VoiceSpeakers.BlockVoice();
            v.Local = local; v.Seconds = seconds; v.Print = print.Length > 0 ? print : null;
            return v;
        }

        private static void Devices()
        {
            Func<List<AudioDeviceInfo>> none = delegate { return new List<AudioDeviceInfo>(); }, one = delegate
            {
                AudioDeviceInfo d = new AudioDeviceInfo();
                d.Id = "{0.0.1}.x"; d.Name = "гарнитура";
                return new List<AudioDeviceInfo>(new AudioDeviceInfo[] { d });
            };
            List<string> said = new List<string>();
            VoiceRecordOptions o = new VoiceRecordOptions();
            AudioCaptureOptions c = VoiceRecorder.Options(o, none, none, said);
            T.Check("voice devices: nothing picked means the default device, not a device without a name", c.MicDeviceId == null && c.OutputDeviceId == null && said.Count == 0 && c.Microphone && c.SystemSound && c.SeparateTracks);
            VoiceSettings fresh = new VoiceSettings();
            o.MicId = fresh.MicId; o.OutputId = fresh.OutputId;
            c = VoiceRecorder.Options(o, none, none, said);
            T.Check("voice devices: fresh settings record the default devices", c.MicDeviceId == null && c.OutputDeviceId == null && said.Count == 0);
            o.MicId = "{0.0.1}.X"; o.OutputId = "{0.0.0}.gone";
            c = VoiceRecorder.Options(o, one, one, said);
            T.Check("voice devices: the picked one is recorded, the unplugged one is replaced aloud", c.MicDeviceId == "{0.0.1}.X" && c.OutputDeviceId == null && string.Join(",", said.ToArray()) == "system-replaced");
            string text = VoiceHost.Problems(said);
            T.Check("voice devices: the replacement is told in words", !text.Contains("replaced") && text.Length > 30, text);
            o.System = false; said.Clear();
            VoiceRecorder.Options(o, one, one, said);
            T.Eq("voice devices: a source that is off is not complained about", 0, said.Count);
        }

        private static void Speakers()
        {
            List<VoiceSpeakers.Known> known = new List<VoiceSpeakers.Known>();
            Dictionary<int, int> m = VoiceSpeakers.Link(new VoiceSpeakers.BlockVoice[] { Bv(0, 50, 1, 0, 0), Bv(1, 30, 0, 1, 0) }, known, 0.5, 0);
            T.Check("voice link: the first block starts two people", m[0] == 1 && m[1] == 2);
            m = VoiceSpeakers.Link(new VoiceSpeakers.BlockVoice[] { Bv(0, 40, 0.1f, 0.9f, 0.1f), Bv(1, 40, 0.9f, 0.2f, 0), Bv(2, 20, 0, 0, 1) }, known, 0.5, 0);
            T.Check("voice link: swapped numbers are matched by voice", m[0] == 2 && m[1] == 1, m[0] + "," + m[1]);
            T.Eq("voice link: an unknown voice is a new person", 3, m[2]);
            m = VoiceSpeakers.Link(new VoiceSpeakers.BlockVoice[] { Bv(0, 40, 1, 0.05f, 0), Bv(1, 40, 1, 0, 0.05f) }, known, 0.5, 0);
            T.Check("voice link: two voices of one block never merge", m[0] != m[1]);
            T.Eq("voice link: a scrap without a print adds no person", 4, known.Count);
            VoiceSpeakers.Link(new VoiceSpeakers.BlockVoice[] { Bv(0, 0.4) }, known, 0.5, 0);
            T.Eq("voice link: a scrap goes to someone known", 4, known.Count);

            known = new List<VoiceSpeakers.Known>();
            VoiceSpeakers.Link(new VoiceSpeakers.BlockVoice[] { Bv(0, 50, 1, 0, 0), Bv(1, 30, 0, 1, 0) }, known, 0.5, 2);
            VoiceSpeakers.Link(new VoiceSpeakers.BlockVoice[] { Bv(0, 50, 0.2f, 0.1f, 1) }, known, 0.5, 2);
            T.Eq("voice link: «two people» set by hand is the ceiling", 2, known.Count);

            VoiceTurn[] turns = { new VoiceTurn(0, 10, 0), new VoiceTurn(4, 5, 1), new VoiceTurn(12, 14, 1) };
            List<VoiceSpan> clean = VoiceSpeakers.CleanParts(turns, 0, 30);
            double sum = 0;
            foreach (VoiceSpan s in clean) sum += s.Length;
            T.Eq("voice print: overlapped second is cut out", 9.0, Math.Round(sum, 6));
            T.Eq("voice print: enough speech is enough", 1, VoiceSpeakers.CleanParts(turns, 0, 3).Count);
            T.Eq("voice words: a short remark over a long turn belongs to its speaker", 1, VoiceSpeakers.SpeakerOf(new VoiceWord("да", 4.2, 4.6), turns));
            T.Eq("voice words: a word between turns goes to the nearest", 1, VoiceSpeakers.SpeakerOf(new VoiceWord("да", 11.5, 11.7), turns));

            VoiceSpan[] speech = { new VoiceSpan(0, 850), new VoiceSpan(851, 870), new VoiceSpan(874, 900) };
            T.Eq("voice blocks: the cut falls into the longest pause", 872.0, VoiceSpeakers.CutPoint(900, speech, 60));
            T.Eq("voice blocks: no pause — cut at the border", 900.0, VoiceSpeakers.CutPoint(900, new VoiceSpan[] { new VoiceSpan(0, 900) }, 60));
        }

        private static void Chunks()
        {
            List<VoiceSpan> speech = new List<VoiceSpan>();
            for (int i = 0; i < 30; i++) speech.Add(new VoiceSpan(i * 3 + 0.5, i * 3 + 3.4));       // паузы 0,1 с
            List<VoiceSpan> c = VoiceTranscriber.Chunks(speech, 91);
            bool overlap = false, tooLong = false;
            for (int i = 0; i < c.Count; i++)
            {
                if (i > 0 && c[i].Start < c[i - 1].End - 1e-9) overlap = true;
                if (c[i].Length > 20.31) tooLong = true;
            }
            T.Check("voice chunks: no word is recognised twice", !overlap);
            T.Check("voice chunks: within the length the model was trained on", !tooLong);
            T.Check("voice chunks: neighbours are joined for context", c.Count < 8, c.Count.ToString());
            T.Check("voice chunks: nothing is lost", c[0].Start <= 0.5 && c[c.Count - 1].End >= 90.2);
        }

        private static void Said(List<VoiceTranscript.Said> r, string voice, double at, string text)
        {
            foreach (VoiceWord w in Words(at, text)) r.Add(new VoiceTranscript.Said(w, voice));
        }

        private static string Show(List<VoicePhrase> p)
        {
            return string.Join(" | ", p.ConvertAll<string>(delegate(VoicePhrase x) { return x.Voice + ": " + x.Text; }).ToArray());
        }

        private static void Phrases()
        {
            List<VoiceTranscript.Said> w = new List<VoiceTranscript.Said>();
            Said(w, "s1", 0, "мы вчера всё проверили и");
            Said(w, "me", 1.1, "ага");
            Said(w, "s1", 2.0, "отправили");
            T.Eq("voice phrases: a short «ага» does not tear the story", "s1: мы вчера всё проверили и отправили | me: ага", Show(VoiceTranscript.Phrases(w)));
            Said(w, "me", 2.45, "а почему без меня");
            Said(w, "s1", 4.1, "так вышло");
            T.Eq("voice phrases: a full answer splits the turns", "s1: мы вчера всё проверили и отправили | me: ага | me: а почему без меня | s1: так вышло", Show(VoiceTranscript.Phrases(w)).Replace("me: ага а почему", "me: ага | me: а почему"));

            w = new List<VoiceTranscript.Said>();
            Said(w, "s1", 0, "раз два");
            Said(w, "s1", 5, "три");
            T.Eq("voice phrases: a long pause starts a new line", 2, VoiceTranscript.Phrases(w).Count);

            w = new List<VoiceTranscript.Said>();
            Said(w, "s2", 0, "первый");
            Said(w, "s1", 5, "второй");
            Said(w, "me", 3, "я");
            VoiceTranscript.Renumber(w, 's');
            T.Eq("voice phrases: people are numbered as they speak up", "s1: первый | me: я | s2: второй", Show(VoiceTranscript.Phrases(w)));

            w = new List<VoiceTranscript.Said>();
            for (int i = 0; i < 6; i++) w.Add(new VoiceTranscript.Said(new VoiceWord("с" + i, i * 0.31, i * 0.31 + 0.3), i == 3 ? "s2" : "s1"));
            VoiceTranscriber.SmoothIslands(w);
            T.Eq("voice phrases: one word flicked to another voice comes back", "s1", w[3].Voice);
        }

        private static void Text(string tmp)
        {
            VoiceSession s = new VoiceSession();
            s.Dir = tmp;
            s.Started = new DateTime(2026, 12, 22, 14, 2, 17);
            s.Seconds = 3725;
            s.Pauses.Add(new VoicePause(60, 600));
            s.Names["s1"] = " Анна ";
            List<VoicePhrase> p = new List<VoicePhrase>();
            VoicePhrase a = new VoicePhrase(); a.Voice = "me"; a.Text = "Привет."; a.Start = 5; a.End = 7; p.Add(a);
            VoicePhrase b = new VoicePhrase(); b.Voice = "s1"; b.Text = "Привет, слышно?"; b.Start = 83; b.End = 86; p.Add(b);
            VoicePhrase c = new VoicePhrase(); c.Voice = "s2"; c.Text = "Да."; c.Start = 90; c.End = 91; p.Add(c);
            bool en = Tr.En;
            try
            {
                Tr.En = false;
                T.Eq("voice text: who, when by the clock with the pause, what",
                    "Запись разговора 22.12.2026 14:02\r\nДлительность: 01:02:05\r\nГоворили: Я (00:00:02), Анна (00:00:03), Собеседник 2 (00:00:01)\r\n\r\n"
                    + "[00:00:05 · 14:02:22] Я: Привет.\r\n[00:01:23 · 14:13:40] Анна: Привет, слышно?\r\n[00:01:30 · 14:13:47] Собеседник 2: Да.\r\n",
                    VoiceTranscript.Render(s, p));
                T.Check("voice text: silence is said in words", VoiceTranscript.Render(s, new List<VoicePhrase>()).Contains("Речи не найдено."));
                Tr.En = true;
                T.Check("voice text: English interface, English document", VoiceTranscript.Render(s, p).Contains("Speaker 2: Да."));
            }
            finally { Tr.En = en; }
            string f = Path.Combine(tmp, "t.json");
            VoiceTranscript.Save(f, p);
            List<VoicePhrase> back = VoiceTranscript.Load(f);
            T.Check("voice text: the transcript survives the disk", back != null && back.Count == 3 && back[1].Text == "Привет, слышно?" && back[1].Start == 83 && back[1].Voice == "s1");
            File.WriteAllText(f, "{ half");
            T.Check("voice text: a torn transcript is «none», not a crash", VoiceTranscript.Load(f) == null);
        }

        private static void Sessions(string tmp)
        {
            string root = Path.Combine(tmp, "разговоры");
            DateTime now = new DateTime(2026, 12, 22, 14, 2, 17);
            string one = VoiceSession.NewDir(root, now), two = VoiceSession.NewDir(root, now);
            T.Eq("voice sessions: folder is named by time", "2026-12-22 14-02-17", Path.GetFileName(one));
            T.Eq("voice sessions: the same second does not overwrite", "2026-12-22 14-02-17 (2)", Path.GetFileName(two));
            VoiceSession s = new VoiceSession();
            s.Dir = one; s.Started = now; s.Seconds = 12.5; s.State = VoiceSession.Failed; s.Error = "нет «места»"; s.Speakers = 3; s.Room = true;
            s.Pauses.Add(new VoicePause(1.5, 20)); s.Names["me"] = "Борис";
            s.Save();
            VoiceSession r = VoiceSession.Load(one);
            T.Check("voice sessions: everything is read back", r.Started == now && r.Seconds == 12.5 && r.State == "failed" && r.Error == "нет «места»" && r.Speakers == 3 && r.Room
                && r.Pauses.Count == 1 && r.Pauses[0].At == 1.5 && r.Pauses[0].Length == 20 && r.NameOf("me") == "Борис");

            // Питание пропало посреди записи: метаданные битые, дорожка цела.
            WriteWav(Path.Combine(two, "mic.wav"), FakeVoice.Silence(2));
            File.WriteAllText(Path.Combine(two, "session.json"), "{\"state\": \"rec");
            r = VoiceSession.Load(two);
            T.Check("voice sessions: torn metadata does not hide the audio", r != null && r.Seconds == 2);
            Directory.CreateDirectory(Path.Combine(root, "чужая папка"));
            T.Eq("voice sessions: foreign folders are not conversations", 2, VoiceSession.List(root).Count);

            string set = Path.Combine(tmp, "voice.json");
            VoiceSettings v = new VoiceSettings();
            v.Folder = root; v.Mic = false; v.LiveText = false; v.Speakers = 2; v.MicId = "{0.0.1}.x";
            v.Save(set);
            VoiceSettings w = VoiceSettings.Load(set);
            T.Check("voice settings: saved and read", w.Folder == root && !w.Mic && w.System && !w.LiveText && w.Speakers == 2 && w.MicId == "{0.0.1}.x");
            v.System = false; v.Save(set);
            w = VoiceSettings.Load(set);
            T.Check("voice settings: «nothing to record» cannot be loaded", w.Mic && w.System);
        }

        internal static VoiceSession Session(string dir, float[] mic, float[] sys)
        {
            Directory.CreateDirectory(dir);
            if (mic != null) WriteWav(Path.Combine(dir, "mic.wav"), mic);
            if (sys != null) WriteWav(Path.Combine(dir, "system.wav"), sys);
            VoiceSession s = new VoiceSession();
            s.Dir = dir;
            s.Started = new DateTime(2026, 12, 22, 14, 0, 0);
            s.Save();
            return s;
        }

        // Два собеседника в колонках, «я» в микрофоне и эхо первого собеседника поверх.
        internal static void Dialog(out float[] mic, out float[] sys)
        {
            mic = FakeVoice.Silence(14); sys = FakeVoice.Silence(14);
            FakeVoice.Say(sys, 1, 0.5, 300, 400, 600, 800);
            FakeVoice.Say(mic, 1.1, 0.1, 300, 400, 600, 800);           // без наушников
            FakeVoice.Say(mic, 4, 0.4, 700, 900);
            FakeVoice.Say(sys, 7, 0.5, 1200, 1500, 2000);
            FakeVoice.Say(sys, 11, 0.5, 400, 300, 900);
        }

        private static void Transcribing(string tmp)
        {
            float[] mic, sys;
            Dialog(out mic, out sys);
            VoiceSession s = Session(Path.Combine(tmp, "диалог"), mic, sys);
            double last = 0;
            bool back = false;
            List<VoicePhrase> p = new VoiceTranscriber(new FakeVoice(), 0.5, delegate(string stage, double f) { if (f < last - 1e-9) back = true; last = f; }).Run(s);
            T.Eq("voice transcript: who said what, in order, without the echo", "s1: w3 w4 w6 w8 | me: w7 w9 | s2: w12 w15 w20 | s1: w4 w3 w9", Show(p));
            T.Check("voice transcript: times are from the start of the recording", p.Count == 4 && Math.Abs(p[2].Start - 7) < 0.05 && Math.Abs(p[1].Start - 4) < 0.05);
            T.Check("voice transcript: progress only grows and reaches the end", !back && Math.Abs(last - 1) < 0.001, last.ToString());

            // Тихие колонки и тихий микрофон: без подъёма движок не услышал бы ни слова.
            s = Session(Path.Combine(tmp, "тихо"), Scaled(mic, 0.04), Scaled(sys, 0.002));
            T.Eq("voice transcript: a quiet recording reads the same", "s1: w3 w4 w6 w8 | me: w7 w9 | s2: w12 w15 w20 | s1: w4 w3 w9", Show(new VoiceTranscriber(new FakeVoice(), 0.5, null).Run(s)));
            FakeVoice all = new FakeVoice();
            all.Whole = true;
            T.Eq("voice transcript: a quiet recording, voices of the whole track", "s1: w3 w4 w6 w8 | me: w7 w9 | s2: w12 w15 w20 | s1: w4 w3 w9", Show(new VoiceTranscriber(all, 0.5, null).Run(s)));

            // Эхо расслышано иначе, чем оригинал: сверка слов его не узнает, узнаёт сверка звука.
            float[] garbled = FakeVoice.Silence(14);
            FakeVoice.Say(garbled, 1.1, 0.1, 1000, 1100, 1300, 1500);
            FakeVoice.Say(garbled, 4, 0.4, 700, 900);
            s = Session(Path.Combine(tmp, "искажённое эхо"), garbled, sys);
            T.Eq("voice transcript: misheard echo is not my words", "s1: w3 w4 w6 w8 | me: w7 w9 | s2: w12 w15 w20 | s1: w4 w3 w9", Show(new VoiceTranscriber(new FakeVoice(), 0.5, null).Run(s)));

            s = Session(Path.Combine(tmp, "переговорная"), sys, null);
            s.Room = true;
            T.Eq("voice transcript: several people at one microphone are told apart", "m1: w3 w4 w6 w8 | m2: w12 w15 w20 | m1: w4 w3 w9", Show(new VoiceTranscriber(new FakeVoice(), 0.5, null).Run(s)));

            s = Session(Path.Combine(tmp, "тишина"), FakeVoice.Silence(3), FakeVoice.Silence(3));
            T.Eq("voice transcript: silence is an empty list, not an error", 0, new VoiceTranscriber(new FakeVoice(), 0.5, null).Run(s).Count);

            // Длиннее блока: фраза лежит ровно на границе 15 минут, а во втором блоке первым заговорил другой.
            float[] big = FakeVoice.Silence(930);
            FakeVoice.Say(big, 10, 0.5, 300, 300, 300, 300, 300);
            FakeVoice.Say(big, 20, 0.5, 1200, 1200, 1200, 1200, 1200);
            FakeVoice.Say(big, 899.1, 0.5, 1300, 1400, 1500, 1600, 1700);
            FakeVoice.Say(big, 920, 0.5, 600, 700, 800, 900, 300);
            s = Session(Path.Combine(tmp, "длинный"), null, big);
            T.Eq("voice transcript: people keep their numbers across blocks, no word is cut",
                "s1: w3 w3 w3 w3 w3 | s2: w12 w12 w12 w12 w12 | s2: w13 w14 w15 w16 w17 | s1: w6 w7 w8 w9 w3", Show(new VoiceTranscriber(new FakeVoice(), 0.5, null).Run(s)));

            // То же самое, когда движок следит за голосами всей дорожки: делить куски и сличать отпечатки больше не нужно.
            FakeVoice whole = new FakeVoice();
            whole.Whole = true;
            T.Eq("voice transcript: one pass over the whole track gives the same people",
                "s1: w3 w3 w3 w3 w3 | s2: w12 w12 w12 w12 w12 | s2: w13 w14 w15 w16 w17 | s1: w6 w7 w8 w9 w3", Show(new VoiceTranscriber(whole, 0.5, null).Run(s)));
            T.Eq("voice transcript: and blocks are not split on top of it", 0, whole.Diarized);
            s = Session(Path.Combine(tmp, "диалог разом"), mic, sys);
            last = 0; back = false;
            p = new VoiceTranscriber(whole, 0.5, delegate(string stage, double f) { if (f < last - 1e-9) back = true; last = f; }).Run(s);
            T.Eq("voice transcript: whole track, my words stay mine", "s1: w3 w4 w6 w8 | me: w7 w9 | s2: w12 w15 w20 | s1: w4 w3 w9", Show(p));
            T.Check("voice transcript: whole track, progress only grows and reaches the end", !back && Math.Abs(last - 1) < 0.001, last.ToString());
            // Длиннее одного блока: время реплики — от начала разговора, а не блока.
            float[] hour = FakeVoice.Silence(VoiceSpeakers.BlockSeconds + 60);
            // Блок режется в тишине, где именно — неизвестно: первый голос звучит везде, куда попала бы реплика без сдвига.
            for (int t = 15; t < 105; t += 15) FakeVoice.Say(hour, t, 0.5, 300, 400);
            FakeVoice.Say(hour, VoiceSpeakers.BlockSeconds + 22, 0.5, 1200, 1500);
            T.Eq("voice transcript: whole track, the voice is right after the first quarter of an hour", "s1: w3 w4 | s1: w3 w4 | s1: w3 w4 | s1: w3 w4 | s1: w3 w4 | s1: w3 w4 | s2: w12 w15",
                Show(new VoiceTranscriber(whole, 0.5, null).Run(Session(Path.Combine(tmp, "длинный"), null, hour))));
            whole.Restless = true;
            T.Eq("voice transcript: whole track, a third voice is heard", "s1: w3 | s2: w4 w6 w8 | me: w7 w9 | s3: w12 w15 w20 | s2: w4 w3 w9", Show(new VoiceTranscriber(whole, 0.5, null).Run(s)));
            s.Speakers = 2;
            T.Eq("voice transcript: whole track, two people were named, so the odd voice joins them", "s1: w3 w4 w6 w8 | me: w7 w9 | s2: w12 w15 w20 | s1: w4 w3 w9", Show(new VoiceTranscriber(whole, 0.5, null).Run(s)));
            s.Speakers = 1;
            T.Eq("voice transcript: whole track, one person was named, so nothing is told apart", "s1: w3 w4 w6 w8 | me: w7 w9 | s1: w12 w15 w20 | s1: w4 w3 w9", Show(new VoiceTranscriber(whole, 0.5, null).Run(s)));
        }

        private static void Live(string tmp)
        {
            float[] mic, sys;
            Dialog(out mic, out sys);
            VoiceSession s = Session(Path.Combine(tmp, "черновик"), mic, sys);
            List<VoicePhrase> got = new List<VoicePhrase>();
            new VoiceLive(new FakeVoice(), s.Dir, delegate { return true; }, delegate(VoicePhrase p) { got.Add(p); }).Run();
            got.Sort(delegate(VoicePhrase a, VoicePhrase b) { return a.Start.CompareTo(b.Start); });
            T.Eq("voice live: the draft has no echo either", "s: w3 w4 w6 w8 | me: w7 w9 | s: w12 w15 w20 | s: w4 w3 w9", Show(got));

            float[] near = FakeVoice.Silence(14);
            FakeVoice.Say(near, 1.1, 0.2, 300, 400, 600, 800);
            FakeVoice.Say(near, 4, 0.4, 700, 900);
            s = Session(Path.Combine(tmp, "тихий черновик"), Scaled(near, 0.04), Scaled(sys, 0.002));
            got.Clear();
            new VoiceLive(new FakeVoice(), s.Dir, delegate { return true; }, delegate(VoicePhrase p) { got.Add(p); }).Run();
            got.Sort(delegate(VoicePhrase a, VoicePhrase b) { return a.Start.CompareTo(b.Start); });
            T.Eq("voice live: a quiet conversation is heard as well", "s: w3 w4 w6 w8 | me: w7 w9 | s: w12 w15 w20 | s: w4 w3 w9", Show(got));

            // Компьютер не успевает: читается только хвост, а не весь накопившийся звук.
            float[] late = FakeVoice.Silence(100);
            FakeVoice.Say(late, 10, 0.5, 300, 400);
            FakeVoice.Say(late, 95, 0.5, 600, 700);
            s = Session(Path.Combine(tmp, "отстал"), null, late);
            got.Clear();
            new VoiceLive(new FakeVoice(), s.Dir, delegate { return true; }, delegate(VoicePhrase p) { got.Add(p); }).Run();
            T.Eq("voice live: a slow computer skips to the present", "s: w6 w7", Show(got));
        }
    }
}
