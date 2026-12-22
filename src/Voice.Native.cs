// SysDeck — «Запись разговора»: мост к sherpa-onnx (C API 1.13.8, x64).
// Библиотеки лежат в папке данных, поэтому перед загрузкой сверяются по SHA-256 и до конца работы держатся
// открытыми без права записи: подменить файл между проверкой и загрузкой нельзя.
// Сборка: build.bat (csc.exe из .NET Framework 4.x компилирует все src\*.cs).

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace SysDeck.Voice
{
    internal sealed class VoiceEngineException : Exception
    {
        public readonly string Code;    // engine-missing | engine-hash | engine-load | model-load | recognize | gpu | x64-only
        public VoiceEngineException(string code, string message) : base(message) { Code = code; }
    }

    // Структуры настроек пишутся по смещениям, а не через StructLayout: в C API они состоят из десятков вложенных
    // структур под модели, которые здесь не нужны. Смещения сняты с c-api.h версии 1.13.8 и верны только для неё —
    // за соответствие отвечает закреплённый SHA-256 библиотеки.
    internal sealed class VoiceBlock : IDisposable
    {
        private readonly List<IntPtr> _strings = new List<IntPtr>();
        public IntPtr Ptr { get; private set; }

        public VoiceBlock(int size)
        {
            Ptr = Marshal.AllocHGlobal(size);
            for (int i = 0; i < size; i++) Marshal.WriteByte(Ptr, i, 0);
        }

        public VoiceBlock Int(int offset, int value) { Marshal.WriteInt32(Ptr, offset, value); return this; }

        public VoiceBlock Float(int offset, float value)
        {
            Marshal.WriteInt32(Ptr, offset, BitConverter.ToInt32(BitConverter.GetBytes(value), 0));
            return this;
        }

        // Строки — UTF-8: путь к моделям часто содержит кириллицу имени пользователя.
        public VoiceBlock Str(int offset, string value)
        {
            byte[] b = Encoding.UTF8.GetBytes(value ?? "");
            IntPtr p = Marshal.AllocHGlobal(b.Length + 1);
            Marshal.Copy(b, 0, p, b.Length);
            Marshal.WriteByte(p, b.Length, 0);
            _strings.Add(p);
            Marshal.WriteIntPtr(Ptr, offset, p);
            return this;
        }

        public void Dispose()
        {
            foreach (IntPtr p in _strings) Marshal.FreeHGlobal(p);
            _strings.Clear();
            if (Ptr != IntPtr.Zero) { Marshal.FreeHGlobal(Ptr); Ptr = IntPtr.Zero; }
        }
    }

    internal sealed class VoiceNative
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate IntPtr FnPtr0();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate IntPtr FnPtr1(IntPtr a);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate IntPtr FnPtr2(IntPtr a, IntPtr b);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void FnVoid1(IntPtr a);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void FnVoid2(IntPtr a, IntPtr b);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int FnInt1(IntPtr a);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int FnInt2(IntPtr a, IntPtr b);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void FnWave(IntPtr stream, int rate, IntPtr samples, int n);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void FnVadWave(IntPtr vad, IntPtr samples, int n);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate IntPtr FnCreateVad(IntPtr config, float bufferSeconds);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int FnProgress(int done, int total, IntPtr arg);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate IntPtr FnDiarize(IntPtr sd, IntPtr samples, int n, FnProgress callback, IntPtr arg);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr LoadLibraryExW(string name, IntPtr file, uint flags);
        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)] private static extern IntPtr GetProcAddress(IntPtr module, string name);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool SetDllDirectoryW(string dir);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string name);

        private const uint LoadWithAlteredSearchPath = 8;
        internal const string RuntimeDll = "onnxruntime.dll";
        internal const string ApiDll = "sherpa-onnx-c-api.dll";
        internal const string CudaDll = "onnxruntime_providers_cuda.dll";

        private static readonly List<FileStream> Held = new List<FileStream>();
        private readonly IntPtr _module;

        internal FnPtr0 Version;
        internal FnPtr1 CreateRecognizer, CreateStream, StreamResult;
        internal FnVoid1 DestroyRecognizer, DestroyStream, DestroyResult;
        internal FnWave StreamWave;
        internal FnVoid2 Decode;
        internal FnCreateVad CreateVad;
        internal FnVoid1 DestroyVad, VadPop, VadFlush, DestroyVadSegment;
        internal FnVadWave VadWave;
        internal FnInt1 VadEmpty;
        internal FnPtr1 VadFront;
        internal FnPtr1 CreateDiarizer, DiarizerSegments;
        internal FnVoid1 DestroyDiarizer, DestroyDiarizerSegments, DestroyDiarizerResult;
        internal FnInt1 DiarizerRate, DiarizerCount;
        internal FnDiarize Diarize;
        internal FnPtr1 CreateEmbedder, EmbedderStream;
        internal FnVoid1 DestroyEmbedder, DestroyOnlineStream, OnlineFinished, DestroyEmbedding;
        internal FnWave OnlineWave;
        internal FnInt1 EmbedderDim;
        internal FnInt2 EmbedderReady;
        internal FnPtr2 Embed;

        private VoiceNative(IntPtr module)
        {
            _module = module;
            Version = Fn<FnPtr0>("GetVersionStr");
            CreateRecognizer = Fn<FnPtr1>("CreateOfflineRecognizer");
            DestroyRecognizer = Fn<FnVoid1>("DestroyOfflineRecognizer");
            CreateStream = Fn<FnPtr1>("CreateOfflineStream");
            DestroyStream = Fn<FnVoid1>("DestroyOfflineStream");
            StreamWave = Fn<FnWave>("AcceptWaveformOffline");
            Decode = Fn<FnVoid2>("DecodeOfflineStream");
            StreamResult = Fn<FnPtr1>("GetOfflineStreamResult");
            DestroyResult = Fn<FnVoid1>("DestroyOfflineRecognizerResult");
            CreateVad = Fn<FnCreateVad>("CreateVoiceActivityDetector");
            DestroyVad = Fn<FnVoid1>("DestroyVoiceActivityDetector");
            VadWave = Fn<FnVadWave>("VoiceActivityDetectorAcceptWaveform");
            VadEmpty = Fn<FnInt1>("VoiceActivityDetectorEmpty");
            VadFront = Fn<FnPtr1>("VoiceActivityDetectorFront");
            VadPop = Fn<FnVoid1>("VoiceActivityDetectorPop");
            VadFlush = Fn<FnVoid1>("VoiceActivityDetectorFlush");
            DestroyVadSegment = Fn<FnVoid1>("DestroySpeechSegment");
            CreateDiarizer = Fn<FnPtr1>("CreateOfflineSpeakerDiarization");
            DestroyDiarizer = Fn<FnVoid1>("DestroyOfflineSpeakerDiarization");
            DiarizerRate = Fn<FnInt1>("OfflineSpeakerDiarizationGetSampleRate");
            Diarize = Fn<FnDiarize>("OfflineSpeakerDiarizationProcessWithCallback");
            DiarizerCount = Fn<FnInt1>("OfflineSpeakerDiarizationResultGetNumSegments");
            DiarizerSegments = Fn<FnPtr1>("OfflineSpeakerDiarizationResultSortByStartTime");
            DestroyDiarizerSegments = Fn<FnVoid1>("OfflineSpeakerDiarizationDestroySegment");
            DestroyDiarizerResult = Fn<FnVoid1>("OfflineSpeakerDiarizationDestroyResult");
            CreateEmbedder = Fn<FnPtr1>("CreateSpeakerEmbeddingExtractor");
            DestroyEmbedder = Fn<FnVoid1>("DestroySpeakerEmbeddingExtractor");
            EmbedderDim = Fn<FnInt1>("SpeakerEmbeddingExtractorDim");
            EmbedderStream = Fn<FnPtr1>("SpeakerEmbeddingExtractorCreateStream");
            EmbedderReady = Fn<FnInt2>("SpeakerEmbeddingExtractorIsReady");
            Embed = Fn<FnPtr2>("SpeakerEmbeddingExtractorComputeEmbedding");
            DestroyEmbedding = Fn<FnVoid1>("SpeakerEmbeddingExtractorDestroyEmbedding");
            OnlineWave = Fn<FnWave>("OnlineStreamAcceptWaveform");
            OnlineFinished = Fn<FnVoid1>("OnlineStreamInputFinished");
            DestroyOnlineStream = Fn<FnVoid1>("DestroyOnlineStream");
        }

        private T Fn<T>(string name) where T : class
        {
            IntPtr p = GetProcAddress(_module, "SherpaOnnx" + name);
            if (p == IntPtr.Zero) throw new VoiceEngineException("engine-load", "SherpaOnnx" + name + " not exported");
            return Marshal.GetDelegateForFunctionPointer(p, typeof(T)) as T;
        }

        // Порядок важен: в System32 лежит своя onnxruntime.dll другой версии. Загруженная первой по полному пути
        // наша копия удовлетворит импорт sherpa по имени модуля.
        internal static VoiceNative Load(VoiceModelPaths m)
        {
            if (IntPtr.Size != 8) throw new VoiceEngineException("x64-only", "64-bit process required");
            List<VoiceLib> all = new List<VoiceLib>(m.GpuLibs);
            all.Add(m.Runtime);
            all.Add(m.Api);
            // Библиотек видеокарты — 1,4 ГБ: сверяются разом, иначе запуск ждал бы их по очереди.
            object gate = new object();
            VoiceEngineException bad = null;
            ParallelOptions few = new ParallelOptions();
            few.MaxDegreeOfParallelism = 4;
            Parallel.ForEach(all, few, delegate(VoiceLib l)
            {
                try { Hold(l); }
                catch (VoiceEngineException ex) { lock (gate) bad = ex; }
                catch (IOException ex) { lock (gate) bad = new VoiceEngineException("engine-load", ex.Message); }
                catch (UnauthorizedAccessException ex) { lock (gate) bad = new VoiceEngineException("engine-load", ex.Message); }
            });
            if (bad != null) throw bad;
            // cudnn64_9.dll ищется уже во время расчёта и по одному имени: без этой папки в поиске процесс завершится аварийно.
            if (m.GpuDir != null) SetDllDirectoryW(m.GpuDir);
            LoadHeld(m.Runtime);
            return new VoiceNative(LoadHeld(m.Api));
        }

        internal static bool Loaded(string dll) { return GetModuleHandleW(dll) != IntPtr.Zero; }

        private static void Hold(VoiceLib l)
        {
            if (!File.Exists(l.File)) throw new VoiceEngineException("engine-missing", l.File);
            FileStream fs = new FileStream(l.File, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
            bool keep = false;
            try
            {
                if (!string.Equals(VoiceHash.Of(fs), l.Sha, StringComparison.OrdinalIgnoreCase))
                    throw new VoiceEngineException("engine-hash", Path.GetFileName(l.File));
                lock (Held) Held.Add(fs);
                keep = true;
            }
            finally { if (!keep) fs.Dispose(); }
        }

        private static IntPtr LoadHeld(VoiceLib l)
        {
            IntPtr m = LoadLibraryExW(l.File, IntPtr.Zero, LoadWithAlteredSearchPath);
            if (m == IntPtr.Zero)
                throw new VoiceEngineException("engine-load", Path.GetFileName(l.File) + ", error " + Marshal.GetLastWin32Error());
            return m;
        }

        internal static string Utf8(IntPtr p)
        {
            if (p == IntPtr.Zero) return "";
            int n = 0;
            while (Marshal.ReadByte(p, n) != 0) n++;
            byte[] b = new byte[n];
            Marshal.Copy(p, b, 0, n);
            return Encoding.UTF8.GetString(b);
        }
    }

    internal static class VoiceHash
    {
        internal static string Of(Stream s)
        {
            // Не SHA256.Create(): тот считает управляемым кодом и на гигабайтах заметно медленнее.
            using (SHA256 sha = new SHA256Cng()) return Hex(sha.ComputeHash(s));
        }

        internal static string OfFile(string path)
        {
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20)) return Of(fs);
        }

        internal static string Hex(byte[] hash)
        {
            StringBuilder sb = new StringBuilder(hash.Length * 2);
            foreach (byte b in hash) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }
    }
}
