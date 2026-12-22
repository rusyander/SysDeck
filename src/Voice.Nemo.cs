// SysDeck — «Запись разговора»: кто говорит, модель Nemotron-3-Diarization прямо через ONNX Runtime (без sherpa).
// Один проход по записи окнами 30,4 с; память о голосах переносится между окнами, поэтому сшивать блоки не нужно.
// Отказ видеокарты или нехватка её памяти приходят обычным исключением с текстом, а не падением процесса.
// Сборка: build.bat (csc.exe из .NET Framework 4.x компилирует все src\*.cs).

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace SysDeck.Voice
{
    internal sealed class OrtException : Exception
    {
        public OrtException(string message) : base(OrtLite.Plain(message)) { }
    }

    // Узкая обёртка над C API ONNX Runtime: таблица функций по номерам из onnxruntime_c_api.h (они только дописываются).
    internal sealed class OrtLite
    {
        private const uint ApiVersion = 17;
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr LoadLibraryExW(string name, IntPtr file, uint flags);
        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)] private static extern IntPtr GetProcAddress(IntPtr module, string name);

        private delegate IntPtr FnBase();
        private delegate IntPtr FnGetApi(uint version);
        private delegate IntPtr FnMessage(IntPtr status);
        private delegate void FnRelease(IntPtr p);
        private delegate IntPtr FnCreateEnv(int level, [MarshalAs(UnmanagedType.LPStr)] string id, out IntPtr env);
        private delegate IntPtr FnCreateSession(IntPtr env, [MarshalAs(UnmanagedType.LPWStr)] string path, IntPtr options, out IntPtr session);
        private delegate IntPtr FnRun(IntPtr session, IntPtr runOptions, IntPtr[] inNames, IntPtr[] inputs, UIntPtr inCount, IntPtr[] outNames, UIntPtr outCount, [In, Out] IntPtr[] outputs);
        private delegate IntPtr FnOut(out IntPtr result);
        private delegate IntPtr FnSetInt(IntPtr options, int value);
        private delegate IntPtr FnTensor(IntPtr memory, IntPtr data, UIntPtr bytes, long[] shape, UIntPtr rank, int type, out IntPtr value);
        private delegate IntPtr FnGet(IntPtr value, out IntPtr result);
        private delegate IntPtr FnCount(IntPtr info, out UIntPtr count);
        private delegate IntPtr FnMemory(int allocator, int type, out IntPtr info);
        private delegate IntPtr FnTwo(IntPtr a, IntPtr b);
        private delegate IntPtr FnCudaSet(IntPtr options, IntPtr[] keys, IntPtr[] values, UIntPtr count);

        private readonly IntPtr _api;
        private readonly IntPtr _env, _memory;
        private readonly FnRun _run;
        private readonly FnTensor _tensor;
        private readonly FnGet _data, _shape;
        private readonly FnCount _elements;
        private readonly FnMessage _message;
        private readonly FnRelease _freeStatus, _freeValue, _freeShape, _freeSession;

        public OrtLite(string dll)
        {
            // 8 = LOAD_WITH_ALTERED_SEARCH_PATH: соседние библиотеки берутся из папки движка.
            IntPtr m = LoadLibraryExW(dll, IntPtr.Zero, 8);
            if (m == IntPtr.Zero) throw new OrtException("onnxruntime.dll: " + Marshal.GetLastWin32Error());
            IntPtr p = GetProcAddress(m, "OrtGetApiBase");
            if (p == IntPtr.Zero) throw new OrtException("OrtGetApiBase");
            IntPtr b = ((FnBase)Marshal.GetDelegateForFunctionPointer(p, typeof(FnBase)))();
            _api = ((FnGetApi)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(b), typeof(FnGetApi)))(ApiVersion);
            if (_api == IntPtr.Zero) throw new OrtException("ONNX Runtime API " + ApiVersion);
            _message = Fn<FnMessage>(2); _freeStatus = Fn<FnRelease>(93);
            _run = Fn<FnRun>(9); _tensor = Fn<FnTensor>(49); _data = Fn<FnGet>(51); _elements = Fn<FnCount>(64); _shape = Fn<FnGet>(65);
            _freeSession = Fn<FnRelease>(95); _freeValue = Fn<FnRelease>(96); _freeShape = Fn<FnRelease>(99);
            Check(Fn<FnCreateEnv>(3)(3, "sysdeck", out _env));
            Check(Fn<FnMemory>(69)(1, 0, out _memory));
        }

        private T Fn<T>(int index) where T : class
        {
            return (T)(object)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(_api, index * IntPtr.Size), typeof(T));
        }

        private void Check(IntPtr status)
        {
            if (status == IntPtr.Zero) return;
            IntPtr p = _message(status);
            int n = 0;
            while (Marshal.ReadByte(p, n) != 0) n++;
            byte[] raw = new byte[n];
            Marshal.Copy(p, raw, 0, n);
            _freeStatus(status);
            throw new OrtException(Encoding.UTF8.GetString(raw));
        }

        // В тексте ошибки CUDA стоит имя компьютера, а читают его в окне и в журнале, который могут кому-то отправить.
        internal static string Plain(string message)
        {
            string s = Regex.Replace(message, @"\s*\bhostname=\S*", "").Trim();
            int line = s.IndexOf('\n');
            if (line > 0) s = s.Substring(0, line).Trim();
            return s.Length > 300 ? s.Substring(0, 300) + "…" : s;
        }

        public IntPtr Open(string model, bool cuda, int threads)
        {
            IntPtr options, session, c = IntPtr.Zero;
            Check(Fn<FnOut>(10)(out options));
            try
            {
                Check(Fn<FnSetInt>(24)(options, threads));
                if (cuda)
                {
                    Check(Fn<FnOut>(205)(out c));
                    string[] kv = { "device_id", "0", "arena_extend_strategy", "kSameAsRequested", "cudnn_conv_algo_search", "HEURISTIC" };
                    IntPtr[] keys = new IntPtr[kv.Length / 2], values = new IntPtr[kv.Length / 2];
                    for (int i = 0; i < keys.Length; i++) { keys[i] = Marshal.StringToHGlobalAnsi(kv[2 * i]); values[i] = Marshal.StringToHGlobalAnsi(kv[2 * i + 1]); }
                    try { Check(Fn<FnCudaSet>(206)(c, keys, values, (UIntPtr)(uint)keys.Length)); }
                    finally { for (int i = 0; i < keys.Length; i++) { Marshal.FreeHGlobal(keys[i]); Marshal.FreeHGlobal(values[i]); } }
                    Check(Fn<FnTwo>(204)(options, c));
                }
                Check(Fn<FnCreateSession>(7)(_env, model, options, out session));
                return session;
            }
            finally
            {
                if (c != IntPtr.Zero) Fn<FnRelease>(208)(c);
                Fn<FnRelease>(100)(options);
            }
        }

        public void Close(IntPtr session) { if (session != IntPtr.Zero) _freeSession(session); }

        // data — закреплённый массив; тип: 1 — float32, 7 — int64.
        public IntPtr Tensor(IntPtr data, long bytes, long[] shape, int type)
        {
            IntPtr v;
            Check(_tensor(_memory, data, (UIntPtr)(ulong)bytes, shape, (UIntPtr)(uint)shape.Length, type, out v));
            return v;
        }

        public void Free(IntPtr value) { if (value != IntPtr.Zero) _freeValue(value); }

        public IntPtr[] Run(IntPtr session, IntPtr[] inNames, IntPtr[] inputs, IntPtr[] outNames)
        {
            IntPtr[] r = new IntPtr[outNames.Length];
            Check(_run(session, IntPtr.Zero, inNames, inputs, (UIntPtr)(uint)inputs.Length, outNames, (UIntPtr)(uint)outNames.Length, r));
            return r;
        }

        public float[] Floats(IntPtr value)
        {
            IntPtr info, p;
            UIntPtr n;
            Check(_shape(value, out info));
            try { Check(_elements(info, out n)); }
            finally { _freeShape(info); }
            Check(_data(value, out p));
            float[] a = new float[(int)n];
            Marshal.Copy(p, a, 0, a.Length);
            return a;
        }
    }

    // Модель одна на процесс, на каждую запись — свой NemoStream.
    internal sealed class NemoDiarizer : IDisposable
    {
        private static readonly string[] In = { "input_features", "cached_embeds", "attention_mask" }, Out = { "logits", "chunk_embeds", "silence_embeds" };
        private readonly OrtLite _ort;
        private readonly IntPtr[] _in = new IntPtr[3], _out = new IntPtr[3];
        private IntPtr _session;

        public NemoDiarizer(OrtLite ort, string model, bool cuda, int threads)
        {
            _ort = ort;
            _session = ort.Open(model, cuda, threads);
            for (int i = 0; i < 3; i++) { _in[i] = Marshal.StringToHGlobalAnsi(In[i]); _out[i] = Marshal.StringToHGlobalAnsi(Out[i]); }
        }

        public void Dispose()
        {
            if (_session == IntPtr.Zero) return;
            _ort.Close(_session); _session = IntPtr.Zero;
            for (int i = 0; i < 3; i++) { Marshal.FreeHGlobal(_in[i]); Marshal.FreeHGlobal(_out[i]); }
        }

        internal float[][] Run(float[] mel, int melFrames, float[] context, int contextFrames, long[] mask)
        {
            float[] ctx = contextFrames == 0 ? new float[1] : context;
            GCHandle a = GCHandle.Alloc(mel, GCHandleType.Pinned), b = GCHandle.Alloc(ctx, GCHandleType.Pinned), c = GCHandle.Alloc(mask, GCHandleType.Pinned);
            IntPtr[] v = new IntPtr[3], r = new IntPtr[0];
            try
            {
                v[0] = _ort.Tensor(a.AddrOfPinnedObject(), 4L * melFrames * NemoStream.Mel, new long[] { 1, melFrames, NemoStream.Mel }, 1);
                v[1] = _ort.Tensor(b.AddrOfPinnedObject(), 4L * contextFrames * NemoStream.Hidden, new long[] { 1, contextFrames, NemoStream.Hidden }, 1);
                v[2] = _ort.Tensor(c.AddrOfPinnedObject(), 8L * mask.Length, new long[] { 1, mask.Length }, 7);
                r = _ort.Run(_session, _in, v, _out);
                return new float[][] { _ort.Floats(r[0]), _ort.Floats(r[1]), _ort.Floats(r[2]) };
            }
            finally
            {
                foreach (IntPtr x in v) _ort.Free(x);
                foreach (IntPtr x in r) _ort.Free(x);
                a.Free(); b.Free(); c.Free();
            }
        }
    }

    // mel [1, melFrames, 128], context [1, contextFrames, 512], mask [1, contextFrames + rows] → logits, chunk_embeds, silence_embeds
    internal delegate float[][] NemoRun(float[] mel, int melFrames, float[] context, int contextFrames, long[] mask);

    // Состояние одной записи. Звук — 16 кГц моно, значения −1…1, кусками любого размера. Кадр маски — 10 мс, бит i — голос i.
    internal sealed class NemoStream
    {
        internal const int Mel = 128, Hidden = 512;
        private const int Speakers = 8, Sub = 8, Hop = 160, Fft = 512, Win = 400;
        private const int Chunk = 340, Right = 40, Fifo = 40, Update = 300, Cache = 264;
        private const int WindowFrames = (Chunk + Right) * Sub, WindowSamples = (WindowFrames - 1) * Hop + Win / 2;
        private const int History = Fft / 2 + 1;

        private static readonly float[] Hann = MakeHann();
        private static readonly double[] Cos = Twiddle(true), Sin = Twiddle(false);
        private static readonly int[] BandFrom = new int[Mel];
        private static readonly float[][] Bands = MakeBands();

        private readonly NemoRun _run;
        private readonly List<byte> _masks = new List<byte>();
        private float[] _pcm = new float[WindowSamples + History + 16000];
        private int _have, _pos;                  // отсчётов в _pcm; откуда начинается следующее окно
        private float[] _context = new float[0];  // [кадры × 512]: сначала память о голосах, за ней последние кадры
        private int _contextFrames, _cached;
        private double[][] _saved = new double[0][];
        private bool _finished;

        public NemoStream(NemoRun run) { _run = run; }

        public IList<byte> Masks { get { return _masks; } }

        public void Accept(float[] pcm, int offset, int count)
        {
            if (_finished) throw new InvalidOperationException("finished");
            while (count > 0)
            {
                int n = Math.Min(count, _pcm.Length - _have);
                Array.Copy(pcm, offset, _pcm, _have, n);
                _have += n; offset += n; count -= n;
                while (_have - _pos >= WindowSamples) Step(WindowSamples);
            }
        }

        public void Finish()
        {
            if (_finished) return;
            _finished = true;
            while (_have - _pos >= Hop) Step(Math.Min(_have - _pos, WindowSamples));
            if (_have > _pos) _masks.Add(0);
        }

        private void Step(int available)
        {
            int valid = available / Hop, frames = Math.Min(WindowFrames, valid + 1), commit = Math.Min(Chunk * Sub, valid);
            float[] mel = Features(frames, valid);
            int rows = (frames + Sub - 1) / Sub, real = (valid + Sub - 1) / Sub;
            long[] mask = new long[_contextFrames + rows];
            for (int i = 0; i < _contextFrames + real; i++) mask[i] = 1;
            float[][] r = _run(mel, frames, _context, _contextFrames, mask);
            float[] logits = r[0];
            int at = _contextFrames * Sub * Speakers;
            for (int f = 0; f < commit; f++, at += Speakers)
            {
                int m = 0;
                for (int s = 0; s < Speakers; s++) if (logits[at + s] > 0) m |= 1 << s;
                _masks.Add((byte)m);
            }
            if (valid > commit) Remember(r[1], logits, r[2]);
            _pos += commit * Hop;
            int drop = _pos - History;
            if (drop > 0)
            {
                Array.Copy(_pcm, drop, _pcm, 0, _have - drop);
                _have -= drop; _pos -= drop;
            }
        }

        // Логарифм мел-спектра [кадры × 128]; кадры за концом звука — нули.
        private float[] Features(int frames, int valid)
        {
            float[] mel = new float[frames * Mel];
            double[] re = new double[Fft], im = new double[Fft];
            float[] power = new float[Fft / 2 + 1];
            for (int f = 0; f < Math.Min(frames, valid); f++)
            {
                int start = _pos + f * Hop - Win / 2;
                for (int i = 0; i < Fft; i++) { re[i] = 0; im[i] = 0; }
                for (int i = 0; i < Win; i++)
                {
                    int k = start + i;
                    if (k < 0 || k >= _have) continue;
                    float previous = k == 0 ? 0 : _pcm[k - 1];
                    re[i + (Fft - Win) / 2] = (_pcm[k] - 0.97f * previous) * Hann[i];
                }
                Transform(re, im);
                for (int i = 0; i < power.Length; i++) power[i] = (float)(re[i] * re[i] + im[i] * im[i]);
                for (int b = 0; b < Mel; b++)
                {
                    double sum = 0;
                    float[] w = Bands[b];
                    for (int i = 0; i < w.Length; i++) sum += w[i] * power[BandFrom[b] + i];
                    mel[f * Mel + b] = (float)Math.Log(sum + 1.0 / (1 << 24));
                }
            }
            return mel;
        }

        private void Remember(float[] chunkEmbeds, float[] logits, float[] silence)
        {
            int end = _contextFrames + Chunk, fifo = end - _cached;
            float[] all = new float[end * Hidden];
            Array.Copy(_context, 0, all, 0, _contextFrames * Hidden);
            Array.Copy(chunkEmbeds, 0, all, _contextFrames * Hidden, Chunk * Hidden);
            int popped = Math.Min(fifo, Math.Max(Update, fifo - Fifo)), candidates = _cached + popped;
            if (fifo <= Fifo || candidates <= Cache)
            {
                if (fifo > Fifo) _cached = candidates;
                _context = all; _contextFrames = end;
                return;
            }
            double[][] probs = new double[candidates][];
            for (int f = 0; f < candidates; f++)
            {
                if (f < _saved.Length) { probs[f] = _saved[f]; continue; }
                double[] p = new double[Speakers];
                for (int s = 0; s < Speakers; s++)
                {
                    for (int k = 0; k < Sub; k++) p[s] += 1 / (1 + Math.Exp(-logits[(f * Sub + k) * Speakers + s]));
                    p[s] /= Sub;
                }
                probs[f] = p;
            }
            int[] keep = Select(probs);
            int rest = end - candidates;
            float[] next = new float[(Cache + rest) * Hidden];
            double[][] saved = new double[Cache][];
            for (int i = 0; i < Cache; i++)
            {
                bool pad = keep[i] == candidates;
                saved[i] = pad ? new double[Speakers] : probs[keep[i]];
                Array.Copy(pad ? silence : all, pad ? 0 : keep[i] * Hidden, next, i * Hidden, Hidden);
            }
            Array.Copy(all, candidates * Hidden, next, Cache * Hidden, rest * Hidden);
            _saved = saved; _cached = Cache; _context = next; _contextFrames = Cache + rest;
        }

        // Какие кадры оставить в памяти о голосах: самые уверенные у каждого, свежим — небольшая надбавка.
        private static int[] Select(double[][] probs)
        {
            int n = probs.Length, stride = n + 1, total = Speakers * stride, budget = Cache / Speakers - 1;
            double boost = Math.Log(2);
            double[] score = new double[total];
            for (int i = 0; i < total; i++) score[i] = double.NegativeInfinity;
            for (int f = 0; f < n; f++)
            {
                double sum = 0;
                for (int s = 0; s < Speakers; s++) sum += Math.Log(Math.Max(0.25, 1 - probs[f][s]));
                for (int s = 0; s < Speakers; s++)
                    if (probs[f][s] > 0.5) score[s * stride + f] = Math.Log(probs[f][s]) - Math.Log(Math.Max(0.25, 1 - probs[f][s])) + sum + boost;
            }
            Comparison<int> higher = delegate(int a, int b)
            {
                int c = score[b].CompareTo(score[a]);
                return c != 0 ? c : a.CompareTo(b);
            };
            int[] order = new int[n];
            for (int s = 0; s < Speakers; s++)
            {
                int from = s * stride, positive = 0;
                for (int f = 0; f < n; f++) if (score[from + f] > 0) positive++;
                for (int f = 0; f < n; f++)
                {
                    if (positive >= budget / 2 && score[from + f] <= 0) score[from + f] = double.NegativeInfinity;
                    else if (f >= Cache) score[from + f] += 0.05;
                }
                for (int f = 0; f < n; f++) order[f] = from + f;
                Array.Sort(order, higher);
                int weak = Math.Min(n, budget * 3 / 2);
                for (int i = 0; i < weak; i++) score[order[i]] += i < budget * 3 / 4 ? 3 * boost : boost;
                score[from + n] = double.PositiveInfinity;
            }
            int[] every = new int[total], keep = new int[Cache];
            for (int i = 0; i < total; i++) every[i] = i;
            Array.Sort(every, higher);
            for (int i = 0; i < Cache; i++) keep[i] = i < total && !double.IsNegativeInfinity(score[every[i]]) ? every[i] : total;
            Array.Sort(keep);
            for (int i = 0; i < Cache; i++) keep[i] = keep[i] == total ? n : keep[i] % stride;
            return keep;
        }

        // Реплики по маскам: паузы короче gap склеиваются, реплики короче min отбрасываются. Одновременная речь даёт пересекающиеся реплики.
        public static List<VoiceTurn> Turns(IList<byte> masks, double min, double gap)
        {
            List<VoiceTurn> r = new List<VoiceTurn>();
            int minFrames = (int)Math.Round(min * 100), gapFrames = (int)Math.Round(gap * 100);
            for (int s = 0; s < Speakers; s++)
            {
                int from = -1, to = -1;
                for (int f = 0; f <= masks.Count; f++)
                {
                    bool on = f < masks.Count && (masks[f] >> s & 1) != 0;
                    if (on)
                    {
                        if (from < 0) from = f;
                        else if (f > to && f - to >= gapFrames) { Add(r, s, from, to, minFrames); from = f; }
                        to = f + 1;
                    }
                }
                if (from >= 0) Add(r, s, from, to, minFrames);
            }
            r.Sort(delegate(VoiceTurn a, VoiceTurn b) { int c = a.Start.CompareTo(b.Start); return c != 0 ? c : a.Speaker.CompareTo(b.Speaker); });
            return r;
        }

        private static void Add(List<VoiceTurn> r, int speaker, int from, int to, int minFrames)
        {
            if (to - from >= minFrames) r.Add(new VoiceTurn(from / 100.0, to / 100.0, speaker));
        }

        private static float[] MakeHann()
        {
            float[] w = new float[Win];
            for (int i = 0; i < Win; i++) w[i] = (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (Win - 1)));
            return w;
        }

        private static double[] Twiddle(bool cos)
        {
            double[] t = new double[Fft / 2];
            for (int i = 0; i < t.Length; i++) t[i] = cos ? Math.Cos(2 * Math.PI * i / Fft) : -Math.Sin(2 * Math.PI * i / Fft);
            return t;
        }

        // Шкала Слейни, 0…8000 Гц, площадь каждой полосы — 1.
        private static float[][] MakeBands()
        {
            double log = Math.Log(6.4) / 27, top = 15 + Math.Log(8) / log;
            double[] p = new double[Mel + 2];
            for (int i = 0; i < p.Length; i++)
            {
                double m = top * i / (Mel + 1);
                p[i] = m < 15 ? m * 200 / 3 : 1000 * Math.Exp((m - 15) * log);
            }
            float[][] r = new float[Mel][];
            for (int b = 0; b < Mel; b++)
            {
                List<float> w = new List<float>();
                BandFrom[b] = 0;
                for (int k = 0; k <= Fft / 2; k++)
                {
                    double f = k * 16000.0 / Fft, v = Math.Min((f - p[b]) / (p[b + 1] - p[b]), (p[b + 2] - f) / (p[b + 2] - p[b + 1]));
                    if (v <= 0) continue;
                    if (w.Count == 0) BandFrom[b] = k;
                    w.Add((float)(v * 2 / (p[b + 2] - p[b])));
                }
                r[b] = w.ToArray();
            }
            return r;
        }

        private static void Transform(double[] re, double[] im)
        {
            for (int i = 1, j = 0; i < Fft; i++)
            {
                int bit = Fft >> 1;
                for (; (j & bit) != 0; bit >>= 1) j ^= bit;
                j ^= bit;
                if (i < j) { double t = re[i]; re[i] = re[j]; re[j] = t; t = im[i]; im[i] = im[j]; im[j] = t; }
            }
            for (int len = 2; len <= Fft; len <<= 1)
            {
                int half = len / 2, step = Fft / len;
                for (int i = 0; i < Fft; i += len)
                    for (int k = 0; k < half; k++)
                    {
                        double c = Cos[k * step], s = Sin[k * step];
                        double x = re[i + k + half] * c - im[i + k + half] * s, y = re[i + k + half] * s + im[i + k + half] * c;
                        re[i + k + half] = re[i + k] - x; im[i + k + half] = im[i + k] - y;
                        re[i + k] += x; im[i + k] += y;
                    }
            }
        }
    }

    // Голоса одной дорожки для расшифровки: ошибки видеокарты выходят с тем же кодом, что у распознавания.
    internal sealed class NemoTracker : IVoiceTracker
    {
        // Подобраны на разговорах с известным ответом: короче 0,3 с — вздох или щелчок, пауза до 0,5 с реплику не рвёт.
        internal const double MinTurn = 0.3, MinGap = 0.5;
        private readonly NemoStream _s;
        public NemoTracker(NemoRun run) { _s = new NemoStream(run); }

        public void Accept(float[] pcm, int offset, int count)
        {
            try { _s.Accept(pcm, offset, count); }
            catch (OrtException ex) { throw new VoiceEngineException("gpu", ex.Message); }
        }

        public List<VoiceTurn> Finish()
        {
            try { _s.Finish(); }
            catch (OrtException ex) { throw new VoiceEngineException("gpu", ex.Message); }
            return NemoStream.Turns(_s.Masks, MinTurn, MinGap);
        }
    }
}
