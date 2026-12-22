// SysDeck — «Запись разговора»: распознавание речи, поиск речи и разделение голосов поверх sherpa-onnx.
// Всё считается в отдельном процессе (Voice.Worker.cs): сбой нативной библиотеки не должен задеть запись.
// Сборка: build.bat (csc.exe из .NET Framework 4.x компилирует все src\*.cs).

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace SysDeck.Voice
{
    // Слово с временем от начала дорожки, секунды.
    internal sealed class VoiceWord
    {
        public string Text;
        public double Start, End;

        public VoiceWord() { }
        public VoiceWord(string text, double start, double end) { Text = text; Start = start; End = end; }
    }

    internal struct VoiceSpan
    {
        public double Start, End;
        public VoiceSpan(double start, double end) { Start = start; End = end; }
        public double Length { get { return End - Start; } }
    }

    // Отрезок речи одного голоса; Speaker — номер внутри одного вызова Diarize.
    internal struct VoiceTurn
    {
        public double Start, End;
        public int Speaker;
        public VoiceTurn(double start, double end, int speaker) { Start = start; End = end; Speaker = speaker; }
        public double Length { get { return End - Start; } }
    }

    internal interface IVoiceEngine : IDisposable
    {
        // Отсчёты — 16 кГц, моно. Время в ответах — от начала переданного куска; у Embed отрезки — от начала массива.
        List<VoiceWord> Recognize(float[] pcm, int offset, int count);
        List<VoiceSpan> FindSpeech(float[] pcm, int offset, int count, double maxSeconds);
        List<VoiceTurn> Diarize(float[] pcm, int offset, int count, int speakers, Action<double> progress);
        float[] Embed(float[] pcm, IList<VoiceSpan> spans);
        // Голоса всей дорожки одним проходом, номера в нём не меняются. null — движок умеет только кусками, через Diarize.
        IVoiceTracker Tracker();
    }

    // Дорожка подаётся подряд, кусками любой длины; время в ответе — от её начала.
    internal interface IVoiceTracker
    {
        void Accept(float[] pcm, int offset, int count);
        List<VoiceTurn> Finish();
    }

    internal sealed class VoiceLib
    {
        public readonly string File, Sha;
        public VoiceLib(string file, string sha) { File = file; Sha = sha; }
    }

    internal sealed class VoiceModelPaths
    {
        public string Encoder, Decoder, Joiner, Tokens, Vad, Segmentation, Embedding;
        public VoiceLib Runtime, Api;
        public string GpuDir;       // null — всё считает процессор
        public string Voices;       // модель голосов для видеокарты; null — голоса делит процессор
        public readonly List<VoiceLib> GpuLibs = new List<VoiceLib>();
    }

    internal sealed class SherpaVoiceEngine : IVoiceEngine
    {
        public const int Rate = 16000;
        private const int VadWindow = 512;

        private readonly VoiceModelPaths _m;
        private readonly VoiceNative _n;
        private readonly int _threads;
        private readonly float _clusterThreshold;
        private IntPtr _recognizer, _embedder;
        private NemoDiarizer _voices;

        public SherpaVoiceEngine(VoiceModelPaths models, int threads, float clusterThreshold)
        {
            _m = models;
            _threads = Math.Max(1, threads);
            _clusterThreshold = clusterThreshold;
            _n = VoiceNative.Load(models);
        }

        public string Version { get { return VoiceNative.Utf8(_n.Version()); } }

        // На отсутствующем файле C API пишет в stderr и может завершить процесс — проверка заранее даёт внятную ошибку.
        private static void Need(params string[] files)
        {
            foreach (string f in files)
                if (string.IsNullOrEmpty(f) || !File.Exists(f)) throw new VoiceEngineException("model-load", "missing " + f);
        }

        private bool Gpu { get { return _m.GpuDir != null; } }

        // На видеокарте — распознавание и Tracker. Поиск речи, Diarize и Embed остаются на процессоре: у них каждый кусок
        // своей длины, и видеокарта тратит на подготовку к новой длине больше, чем выигрывает.
        private IntPtr Recognizer()
        {
            if (_recognizer != IntPtr.Zero) return _recognizer;
            Need(_m.Encoder, _m.Decoder, _m.Joiner, _m.Tokens);
            using (VoiceBlock c = new VoiceBlock(608))
            {
                c.Int(0, Rate).Int(4, 80);
                c.Str(8, _m.Encoder).Str(16, _m.Decoder).Str(24, _m.Joiner);
                c.Str(104, _m.Tokens).Int(112, _threads).Str(120, Gpu ? "cuda" : "cpu").Str(128, "nemo_transducer");
                c.Str(528, "greedy_search").Int(536, 4);
                try { _recognizer = _n.CreateRecognizer(c.Ptr); }
                catch (SEHException) { throw Refused(Gpu, "model-load"); }
            }
            if (_recognizer == IntPtr.Zero) throw new VoiceEngineException("model-load", Path.GetFileName(_m.Encoder));
            // Движок без поддержки видеокарты не отказывает, а молча считает на процессоре — и мы обещали бы лишнее.
            if (Gpu && !VoiceNative.Loaded(VoiceNative.CudaDll)) throw new VoiceEngineException("gpu", VoiceNative.CudaDll + " not loaded");
            return _recognizer;
        }

        // Причину движок наружу не отдаёт: до нас доходит только «внешний компонент создал исключение».
        internal static VoiceEngineException Refused(bool gpu, string code)
        {
            return gpu ? new VoiceEngineException("gpu", Tr.S("драйвер не отвечает или не хватило видеопамяти", "the driver does not respond or video memory ran out"))
                       : new VoiceEngineException(code, "sherpa-onnx");
        }

        public List<VoiceWord> Recognize(float[] pcm, int offset, int count)
        {
            Check(pcm, offset, count);
            if (count < Rate / 10) return new List<VoiceWord>();
            IntPtr rec = Recognizer();
            IntPtr stream = _n.CreateStream(rec);
            if (stream == IntPtr.Zero) throw new VoiceEngineException("recognize", "stream");
            GCHandle h = GCHandle.Alloc(pcm, GCHandleType.Pinned);
            try
            {
                _n.StreamWave(stream, Rate, Marshal.UnsafeAddrOfPinnedArrayElement(pcm, offset), count);
                _n.Decode(rec, stream);
                IntPtr r = _n.StreamResult(stream);
                if (r == IntPtr.Zero) return new List<VoiceWord>();
                try { return ReadWords(r, (double)count / Rate); }
                finally { _n.DestroyResult(r); }
            }
            catch (SEHException) { throw Refused(Gpu, "recognize"); }
            finally { h.Free(); _n.DestroyStream(stream); }
        }

        private static List<VoiceWord> ReadWords(IntPtr r, double seconds)
        {
            IntPtr times = Marshal.ReadIntPtr(r, 8), arr = Marshal.ReadIntPtr(r, 32), durations = Marshal.ReadIntPtr(r, 72);
            int n = Marshal.ReadInt32(r, 16);
            if (n <= 0 || arr == IntPtr.Zero || times == IntPtr.Zero)
            {
                // Модель без времени токенов: текст не теряется, время — весь кусок.
                List<VoiceWord> whole = new List<VoiceWord>();
                string text = VoiceNative.Utf8(Marshal.ReadIntPtr(r, 0)).Trim();
                if (text.Length > 0) whole.Add(new VoiceWord(text, 0, seconds));
                return whole;
            }
            string[] tokens = new string[n];
            float[] at = new float[n];
            Marshal.Copy(times, at, 0, n);
            float[] len = null;
            if (durations != IntPtr.Zero) { len = new float[n]; Marshal.Copy(durations, len, 0, n); }
            for (int i = 0; i < n; i++) tokens[i] = VoiceNative.Utf8(Marshal.ReadIntPtr(arr, i * IntPtr.Size));
            return JoinTokens(tokens, at, len, seconds);
        }

        // Токены модели — части слов; начало слова отмечено пробелом или «▁». Конец слова: длительность последнего
        // токена, а без неё — начало следующего слова, но не дальше 0,4 с от последнего токена.
        internal static List<VoiceWord> JoinTokens(string[] tokens, float[] at, float[] len, double seconds)
        {
            List<VoiceWord> words = new List<VoiceWord>();
            StringBuilder cur = new StringBuilder();
            double start = 0, last = 0;
            for (int i = 0; i <= tokens.Length; i++)
            {
                string t = i < tokens.Length ? (tokens[i] ?? "").Replace('\u2581', ' ') : null;
                if (t != null && t.Length > 2 && t[0] == '<' && t[t.Length - 1] == '>') continue;   // <unk>, служебные метки
                bool opens = t == null || (t.Length > 0 && t[0] == ' ');
                if (opens && cur.ToString().Trim().Length > 0)
                {
                    double end = last;
                    if (t != null) end = Math.Min(Math.Max(at[i], last), last + 0.4);
                    else if (len == null) end = Math.Min(seconds, last + 0.4);
                    words.Add(new VoiceWord(cur.ToString().Trim(), start, Math.Max(end, start)));
                    cur.Length = 0;
                }
                if (t == null) break;
                if (cur.ToString().Trim().Length == 0) { cur.Length = 0; start = at[i]; }
                cur.Append(t);
                last = at[i] + (len != null ? len[i] : 0);
            }
            return words;
        }

        public List<VoiceSpan> FindSpeech(float[] pcm, int offset, int count, double maxSeconds)
        {
            Check(pcm, offset, count);
            Need(_m.Vad);
            List<VoiceSpan> spans = new List<VoiceSpan>();
            IntPtr vad;
            using (VoiceBlock c = new VoiceBlock(88))
            {
                c.Str(0, _m.Vad).Float(8, 0.4f).Float(12, 0.35f).Float(16, 0.15f).Int(20, VadWindow).Float(24, (float)maxSeconds);
                c.Int(32, Rate).Int(36, 1).Str(40, "cpu");
                vad = _n.CreateVad(c.Ptr, (float)Math.Max(30, maxSeconds * 2 + 10));
            }
            if (vad == IntPtr.Zero) throw new VoiceEngineException("model-load", Path.GetFileName(_m.Vad));
            GCHandle h = GCHandle.Alloc(pcm, GCHandleType.Pinned);
            try
            {
                for (int i = 0; i + VadWindow <= count; i += VadWindow)
                {
                    _n.VadWave(vad, Marshal.UnsafeAddrOfPinnedArrayElement(pcm, offset + i), VadWindow);
                    DrainVad(vad, spans, count);
                }
                _n.VadFlush(vad);
                DrainVad(vad, spans, count);
            }
            finally { h.Free(); _n.DestroyVad(vad); }
            return spans;
        }

        private void DrainVad(IntPtr vad, List<VoiceSpan> spans, int count)
        {
            while (_n.VadEmpty(vad) == 0)
            {
                IntPtr s = _n.VadFront(vad);
                if (s != IntPtr.Zero)
                {
                    int start = Math.Max(0, Marshal.ReadInt32(s, 0)), n = Marshal.ReadInt32(s, 16);
                    _n.DestroyVadSegment(s);
                    int end = Math.Min(count, start + n);
                    if (end > start) spans.Add(new VoiceSpan((double)start / Rate, (double)end / Rate));
                }
                _n.VadPop(vad);
            }
        }

        public List<VoiceTurn> Diarize(float[] pcm, int offset, int count, int speakers, Action<double> progress)
        {
            Check(pcm, offset, count);
            Need(_m.Segmentation, _m.Embedding);
            List<VoiceTurn> turns = new List<VoiceTurn>();
            if (count < Rate / 2) return turns;
            IntPtr sd;
            using (VoiceBlock c = new VoiceBlock(80))
            {
                c.Str(0, _m.Segmentation).Int(16, _threads).Str(24, "cpu");
                c.Str(32, _m.Embedding).Int(40, _threads).Str(48, "cpu");
                c.Int(56, speakers > 0 ? speakers : -1).Float(60, _clusterThreshold);
                c.Float(68, 0.2f).Float(72, 0.5f);
                sd = _n.CreateDiarizer(c.Ptr);
            }
            if (sd == IntPtr.Zero) throw new VoiceEngineException("model-load", Path.GetFileName(_m.Segmentation));
            VoiceNative.FnProgress cb = delegate(int done, int total, IntPtr arg)
            {
                if (progress != null && total > 0) progress(Math.Min(1.0, (double)done / total));
                return 0;
            };
            GCHandle h = GCHandle.Alloc(pcm, GCHandleType.Pinned);
            try
            {
                if (_n.DiarizerRate(sd) != Rate) throw new VoiceEngineException("model-load", "sample rate");
                IntPtr r = _n.Diarize(sd, Marshal.UnsafeAddrOfPinnedArrayElement(pcm, offset), count, cb, IntPtr.Zero);
                if (r == IntPtr.Zero) return turns;
                try
                {
                    int n = _n.DiarizerCount(r);
                    IntPtr seg = n > 0 ? _n.DiarizerSegments(r) : IntPtr.Zero;
                    if (seg == IntPtr.Zero) return turns;
                    float[] f = new float[2];
                    for (int i = 0; i < n; i++)
                    {
                        IntPtr p = new IntPtr(seg.ToInt64() + i * 16L);
                        Marshal.Copy(p, f, 0, 2);
                        turns.Add(new VoiceTurn(f[0], f[1], Marshal.ReadInt32(p, 8)));
                    }
                    _n.DestroyDiarizerSegments(seg);
                }
                finally { _n.DestroyDiarizerResult(r); }
            }
            finally { h.Free(); _n.DestroyDiarizer(sd); GC.KeepAlive(cb); }
            return turns;
        }

        public IVoiceTracker Tracker()
        {
            if (_m.Voices == null) return null;
            if (_voices == null)
            {
                Need(_m.Voices, _m.Voices + "_data");
                try { _voices = new NemoDiarizer(new OrtLite(_m.Runtime.File), _m.Voices, true, 2); }
                catch (OrtException ex) { throw new VoiceEngineException("gpu", ex.Message); }
            }
            return new NemoTracker(_voices.Run);
        }

        // Отпечаток голоса по нескольким отрезкам, длина вектора 1. null — речи не хватило.
        public float[] Embed(float[] pcm, IList<VoiceSpan> spans)
        {
            Need(_m.Embedding);
            if (_embedder == IntPtr.Zero)
            {
                using (VoiceBlock c = new VoiceBlock(24))
                {
                    c.Str(0, _m.Embedding).Int(8, _threads).Str(16, "cpu");
                    _embedder = _n.CreateEmbedder(c.Ptr);
                }
                if (_embedder == IntPtr.Zero) throw new VoiceEngineException("model-load", Path.GetFileName(_m.Embedding));
            }
            IntPtr stream = _n.EmbedderStream(_embedder);
            GCHandle h = GCHandle.Alloc(pcm, GCHandleType.Pinned);
            try
            {
                foreach (VoiceSpan s in spans)
                {
                    int a = Math.Max(0, (int)(s.Start * Rate)), b = Math.Min(pcm.Length, (int)(s.End * Rate));
                    if (b > a) _n.OnlineWave(stream, Rate, Marshal.UnsafeAddrOfPinnedArrayElement(pcm, a), b - a);
                }
                _n.OnlineFinished(stream);
                if (_n.EmbedderReady(_embedder, stream) == 0) return null;
                IntPtr v = _n.Embed(_embedder, stream);
                if (v == IntPtr.Zero) return null;
                float[] e = new float[_n.EmbedderDim(_embedder)];
                Marshal.Copy(v, e, 0, e.Length);
                _n.DestroyEmbedding(v);
                return VoiceSpeakers.Normalize(e);
            }
            finally { h.Free(); _n.DestroyOnlineStream(stream); }
        }

        private static void Check(float[] pcm, int offset, int count)
        {
            if (pcm == null) throw new ArgumentNullException("pcm");
            if (offset < 0 || count < 0 || offset + count > pcm.Length || pcm.Length == 0) throw new ArgumentOutOfRangeException("count");
        }

        public void Dispose()
        {
            if (_recognizer != IntPtr.Zero) { _n.DestroyRecognizer(_recognizer); _recognizer = IntPtr.Zero; }
            if (_embedder != IntPtr.Zero) { _n.DestroyEmbedder(_embedder); _embedder = IntPtr.Zero; }
            if (_voices != null) { _voices.Dispose(); _voices = null; }
        }
    }
}
