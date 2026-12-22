// SysDeck — «Запись разговора»: из чего состоит установка — закреплённые адреса, размеры и суммы, и годится ли видеокарта.
// Комплектов два. Для процессора — базовый; для видеокарты — он же плюс библиотеки NVIDIA и полная модель: если карта
// откажет посреди работы, всё нужное для расчёта на процессоре уже стоит.
// Сборка: build.bat (csc.exe из .NET Framework 4.x компилирует все src\*.cs).

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using SysDeck.Downloads;

namespace SysDeck.Voice
{
    // Файл комплекта. У архива Inner — что из него достать: имя внутри → путь в комплекте, сумма и размер.
    internal sealed class VoicePart
    {
        public sealed class InnerFile
        {
            public string Entry, File, Sha;
            public long Size;
            public InnerFile(string entry, string file, string sha, long size) { Entry = entry; File = file; Sha = sha; Size = size; }
        }

        public string Title, Url, File, Sha;
        public long Size;
        public InnerFile[] Inner;
        // Дописать к скачанному: в модели нет подписей, без которых движок её не берёт. Сумма — уже вместе с ними.
        public byte[] Tail;
        public string TailSha;

        public VoicePart(string title, string url, string file, long size, string sha, params InnerFile[] inner)
        {
            Title = title; Url = url; File = file; Size = size; Sha = sha; Inner = inner;
        }

        public long FinalSize { get { return Size + (Tail == null ? 0 : Tail.Length); } }
        public string FinalSha { get { return Tail == null ? Sha : TailSha; } }

        public long Unpacked
        {
            get
            {
                long n = 0;
                foreach (InnerFile f in Inner) n += f.Size;
                return n;
            }
        }
    }

    internal static class VoicePackage
    {
        public const float ClusterThreshold = 0.9f;
        public const double LinkThreshold = 0.5;
        public const string SampleWord = "похвал";      // есть в образце, которым проверяется установка

        private const string Hf = "https://huggingface.co/csukuangfj/";
        private const string Asr = Hf + "sherpa-onnx-nemo-transducer-punct-giga-am-v4-ru-en-2026-11-28/resolve/963201ca6ea635f0c37efa8b1d1ab62f9b47cdb1/";
        private const string Nemo = "https://huggingface.co/onnx-community/Nemotron-3-Diarization-ONNX/resolve/353b6f8ad2cac3580e982d7fbdf0a010786b0406/onnx/";
        private const string VoicesModel = @"voices\model_fp16.onnx";
        private const string PyPi = "https://files.pythonhosted.org/packages/";
        private const string OrtLib = "onnxruntime-win-x64-gpu_cuda13-1.28.2/lib/", Blas = "nvidia/cu13/bin/x86_64/", Dnn = "nvidia/cudnn/bin/";

        public static string DefaultDir { get { return Path.Combine(Engine.DefaultDataDir(), "voice"); } }

        private static VoicePart.InnerFile Lib(string folder, string name, string dir, long size, string sha)
        {
            return new VoicePart.InnerFile(folder + name, dir + "\\" + name, sha, size);
        }

        // Мелочь первой: обрыв сети или запрет прокси виден сразу, а не после четверти гигабайта.
        public static VoicePart[] Parts()
        {
            return new VoicePart[]
            {
                new VoicePart(Tr.S("Словарь распознавания", "Recognition vocabulary"), Asr + "tokens.txt", @"asr\tokens.txt", 9982,
                    "4af4f59269ff664ea6a55838b12fa0cb5e07bd5e019202b4d38b3fbc9275e923"),
                new VoicePart(Tr.S("Образец для проверки", "Sample for the check"), Asr + "test_wavs/example.wav", "sample.wav", 361324,
                    "d8aaaa18a5098d7c6de0595ae7ac1e64cacd0d4022af3595213bdaf23be77e69"),
                new VoicePart(Tr.S("Поиск речи", "Speech detector"), "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/silero_vad.onnx", "vad.onnx", 643854,
                    "9e2449e1087496d8d4caba907f23e0bd3f78d91fa552479bb9c23ac09cbb1fd6"),
                new VoicePart(Tr.S("Движок речи", "Speech engine"),
                    "https://api.nuget.org/v3-flatcontainer/org.k2fsa.sherpa.onnx.runtime.win-x64/1.13.8/org.k2fsa.sherpa.onnx.runtime.win-x64.1.13.8.nupkg", "engine.nupkg", 8535869,
                    "2257c06893d1d90792ea3157606de33a51122d935b6913bed5442d2ffb9e9bd7",
                    Lib("runtimes/win-x64/native/", VoiceNative.RuntimeDll, "engine", 17799168, "7f66f939a881baf4f46a2216496798edf4a1429878b646d12674aa62f27d8a25"),
                    Lib("runtimes/win-x64/native/", VoiceNative.ApiDll, "engine", 4605952, "2729a0da3fbd20fb4e14e157f7cc0e00af848b55f04121319d445c138aeba214")),
                new VoicePart(Tr.S("Смена голосов", "Voice changes"), Hf + "sherpa-onnx-pyannote-segmentation-3-0/resolve/9403a6902bb58e3d5ae8c7e77c3422de279db2e0/model.onnx", "segmentation.onnx", 5992913,
                    "220ad67ca923bef2fa91f2390c786097bf305bceb5e261d4af67b38e938e1079"),
                new VoicePart(Tr.S("Распознавание речи (3 из 3)", "Speech recognition (3 of 3)"), Asr + "joiner.onnx", @"asr\joiner.onnx", 2712927,
                    "5dd00da87105cefba92ee239a04d6e1fdb8b22c3e8240223aa435da732828aee"),
                new VoicePart(Tr.S("Распознавание речи (2 из 3)", "Speech recognition (2 of 3)"), Asr + "decoder.onnx", @"asr\decoder.onnx", 4600143,
                    "af4b2b18119edd8886f7f1707e425fdf6d33b04fecee10694946c097b75073d2"),
                new VoicePart(Tr.S("Отпечатки голосов", "Voice prints"), Hf + "speaker-embedding-models/resolve/7829dca2f727a909e19d85983779c16db91a8f98/3dspeaker_speech_campplus_sv_zh_en_16k-common_advanced.onnx", "voiceprint.onnx", 28281165,
                    "53cab20ba8f2eb2f6e2d89ecc18e88ef3222169b61b4419cbc13666744a4574b"),
                new VoicePart(Tr.S("Распознавание речи (1 из 3)", "Speech recognition (1 of 3)"), Asr + "encoder.int8.onnx", @"asr\encoder.int8.onnx", 240077125,
                    "fb46dc31e87e4984dae9a2505dceb2cb9bf7b45dc12992dd09425dc0a773ce9d"),
            };
        }

        // Библиотеки NVIDIA — только те, без которых распознавание не создаётся: остальное в их пакетах — ещё 400 МБ.
        public static VoicePart[] GpuParts()
        {
            List<VoicePart> all = new List<VoicePart>(Parts());
            // Веса ищутся рядом с моделью и ровно под этим именем: оно записано внутри неё.
            all.Add(new VoicePart(Tr.S("Разделение голосов (1 из 2)", "Telling voices apart (1 of 2)"), Nemo + "model_fp16.onnx", VoicesModel, 351782,
                "286f56d64d80755eb0c84f9158c3620c9eccccb84ec53b48942c3795cf5a0c7b"));
            all.Add(new VoicePart(Tr.S("Разделение голосов (2 из 2)", "Telling voices apart (2 of 2)"), Nemo + "model_fp16.onnx_data", VoicesModel + "_data", 199287808,
                "affecf841c462d78c86b56a6eee6216b119809285bcbdb4d5c4d541810e9d317"));
            all.Add(new VoicePart(Tr.S("Движок для видеокарты (1 из 3)", "Graphics card engine (1 of 3)"),
                "https://github.com/microsoft/onnxruntime/releases/download/v1.28.2/onnxruntime-win-x64-gpu_cuda13-1.28.2.zip", "gpu-runtime.zip", 365562963,
                "4b7a2d01a3cc96b12d06c8266af2c8f42c96365c4a0100d45fd874c71b4a2e19",
                Lib(OrtLib, VoiceNative.RuntimeDll, "gpu", 16283488, "acea7dcd8cc2bc51806382bd5bdeed5dd1bddfdcee38f4e6d67a6823b1980604"),
                Lib(OrtLib, "onnxruntime_providers_shared.dll", "gpu", 21816, "6b980b6c52f9849a20953d70a2ae5c09d9c7365be151cab9f55b38fc41e7f296"),
                Lib(OrtLib, VoiceNative.CudaDll, "gpu", 267632952, "26bce13391d2178c4fbb1ffeca6e828594ad1c1393c89f2a934bc977b0d1b5b7")));
            all.Add(new VoicePart(Tr.S("Движок для видеокарты (2 из 3)", "Graphics card engine (2 of 3)"),
                PyPi + "a9/c8/1cffcc871945b15f841dc38b0667cc9c47581e355765f6a334e5718bdf5f/nvidia_cublas-13.11.0.59-py3-none-win_amd64.whl", "gpu-blas.zip", 382714188,
                "d588500dea1bbb55139862456cfb9d869c984ffd408a28f04351a47f19eec3b0",
                Lib(Blas, "cublas64_13.dll", "gpu", 45290096, "5add17ca3a604bc2ab87dae529bfeee92d03ff02d080356a8a063c8cda59d935"),
                Lib(Blas, "cublasLt64_13.dll", "gpu", 462043760, "b956f770feb0005a087a7c8f7becf0c2f51496997dc4bbc3080f4a4feee16a03")));
            all.Add(new VoicePart(Tr.S("Движок для видеокарты (3 из 3)", "Graphics card engine (3 of 3)"),
                PyPi + "72/1f/be49a32a69014d8fb1d11542928deb9bb23c187c8164a3b4d091d33986a4/nvidia_cudnn_cu13-9.29.0.40-py3-none-win_amd64.whl", "gpu-dnn.zip", 408467699,
                "62d58751d449331dd064c94935a8c89b39c8812b27c10b793e1c457f7a87b0c5",
                Lib(Dnn, "cudnn64_9.dll", "gpu", 275056, "c93a4c275f9dde5dbdae66b37e43f89efcd4da6371d3377c4435e4cd24728a21"),
                Lib(Dnn, "cudnn_graph64_9.dll", "gpu", 126057584, "7137a840d3c699b044ac2cf9e2842e8c7bde538b78d4b55b95cbcde81cac934e"),
                Lib(Dnn, "cudnn_ops64_9.dll", "gpu", 33081968, "460f5c5d2d00d25eb25c381cb43da4aa6870c76b454de3a5413b65fbd394be78"),
                Lib(Dnn, "cudnn_adv64_9.dll", "gpu", 89197168, "a944375b8fcc683f40024c3d8607d3583e01f2efed3b49294dd69d337628238b"),
                Lib(Dnn, "cudnn_heuristic64_9.dll", "gpu", 97306224, "0a89d20332dd317298f3a0d17e8c35b67f987ac02fe578e85c6066c0fd1aa7b3"),
                Lib(Dnn, "cudnn_engines_precompiled64_9.dll", "gpu", 220987504, "8251b559404daaf0dff2d03834069c528325c297ce697d1447899bd7196dae43"),
                Lib(Dnn, "cudnn_engines_runtime_compiled64_9.dll", "gpu", 35322992, "490c3d017f176b63b1e8286281085dd49fb5ff5c92677f838caec59c6a5ae03e"),
                Lib(Dnn, "cudnn_engines_tensor_ir64_9.dll", "gpu", 156784, "03c2bc97bcc89e6a313c6383d8b253fb3a8eea3aba51b73e70174dc6ce15c7a8")));
            VoicePart model = new VoicePart(Tr.S("Полная модель для видеокарты", "Full model for the graphics card"),
                "https://huggingface.co/istupakov/gigaam-v4-onnx/resolve/ca06ac6f19de8e321a12e6a7804fc0975a04d293/v4_rnnt_encoder.fp16.onnx", @"asr\encoder.fp16.onnx", 473611549,
                "b2aa1f45e7ccbd414373c9e30b9dee0c2b1e87e40deb048df41bf834b1f27f96");
            // Поля metadata_props файла ONNX: vocab_size 1024, pred_rnn_layers 1, pred_hidden 320, normalize_type "",
            // subsampling_factor 4, model_type EncDecRNNTBPEModel, version 4, is_giga_am 1. В protobuf дописанное в конец
            // читается как часть сообщения, веса при этом не меняются.
            model.Tail = Convert.FromBase64String("chIKCnZvY2FiX3NpemUSBDEwMjRyFAoPcHJlZF9ybm5fbGF5ZXJzEgExchIKC3ByZWRfaGlkZGVuEgMzMjByEgoObm9ybWFsaXplX3R5cGUSAHIXChJzdWJzYW1wbGluZ19mYWN0b3ISATRyIAoKbW9kZWxfdHlwZRISRW5jRGVjUk5OVEJQRU1vZGVscgwKB3ZlcnNpb24SATRyDwoKaXNfZ2lnYV9hbRIBMQ==");
            model.TailSha = "05e5d02d616aa8ada0a72e6d97aeb8f05754efe07e1f5a584bbc45e25901382f";
            all.Add(model);
            return all.ToArray();
        }

        // Библиотеки одной папки комплекта — с теми же суммами, по которым их принимала установка.
        private static List<VoicePart.InnerFile> Libs(string folder)
        {
            List<VoicePart.InnerFile> r = new List<VoicePart.InnerFile>();
            foreach (VoicePart p in GpuParts())
                foreach (VoicePart.InnerFile f in p.Inner) if (f.File.StartsWith(folder + "\\", StringComparison.Ordinal)) r.Add(f);
            return r;
        }

        public static VoiceModelPaths Paths(string dir, bool gpu)
        {
            VoiceModelPaths m = new VoiceModelPaths();
            foreach (VoicePart.InnerFile f in Libs("engine"))
            {
                VoiceLib l = new VoiceLib(Path.Combine(dir, f.File), f.Sha);
                if (f.File.EndsWith("\\" + VoiceNative.ApiDll, StringComparison.Ordinal)) m.Api = l; else m.Runtime = l;
            }
            if (gpu)
            {
                m.GpuDir = Path.Combine(dir, "gpu");
                m.Voices = Path.Combine(dir, VoicesModel);
                foreach (VoicePart.InnerFile f in Libs("gpu"))
                {
                    VoiceLib l = new VoiceLib(Path.Combine(dir, f.File), f.Sha);
                    if (f.File.EndsWith("\\" + VoiceNative.RuntimeDll, StringComparison.Ordinal)) m.Runtime = l; else m.GpuLibs.Add(l);
                }
            }
            m.Encoder = Path.Combine(dir, gpu ? @"asr\encoder.fp16.onnx" : @"asr\encoder.int8.onnx");
            m.Decoder = Path.Combine(dir, @"asr\decoder.onnx");
            m.Joiner = Path.Combine(dir, @"asr\joiner.onnx");
            m.Tokens = Path.Combine(dir, @"asr\tokens.txt");
            m.Vad = Path.Combine(dir, "vad.onnx");
            m.Segmentation = Path.Combine(dir, "segmentation.onnx");
            m.Embedding = Path.Combine(dir, "voiceprint.onnx");
            return m;
        }

        public static string SamplePath(string dir) { return Path.Combine(dir, "sample.wav"); }
    }

    // Годится ли видеокарта — до того, как скачивать ради неё два гигабайта.
    internal static class VoiceGpu
    {
        internal const int MinDriver = 580, MinMemoryMb = 3500;
        internal const double MinCompute = 7.5;         // Turing: GTX 16xx, RTX 20xx и новее

        private static readonly string[] CppRuntime = { "msvcp140.dll", "msvcp140_1.dll", "vcruntime140.dll", "vcruntime140_1.dll" };

        // null — годится; "" — видеокарты NVIDIA нет, говорить не о чем; иначе — почему не подошла и что с этим сделать.
        public static string Probe()
        {
            string sys = Environment.GetFolderPath(Environment.SpecialFolder.System), smi = Path.Combine(sys, "nvidia-smi.exe");
            if (IntPtr.Size != 8 || !File.Exists(smi)) return "";
            MdRunResult r = MdProc.Run(smi, "--query-gpu=driver_version,memory.total,compute_cap --format=csv,noheader,nounits", 10000, null, 1 << 16);
            return Verdict(r.Stdout, delegate(string dll) { return File.Exists(Path.Combine(sys, dll)); });
        }

        // Строка на карту: «621.01, 24564, 8.9». Из нескольких карт берётся та, что ближе всех к подходящей.
        internal static string Verdict(string csv, Func<string, bool> inSystem)
        {
            string why = "";
            int best = 0;
            foreach (string line in (csv ?? "").Split('\n'))
            {
                string[] c = line.Split(',');
                double driver, memory, compute;
                if (c.Length != 3 || !Num(c[0], out driver) || !Num(c[1], out memory) || !Num(c[2], out compute)) continue;
                int rank;
                string bad;
                if (compute < MinCompute) { rank = 1; bad = Tr.S("Видеокарта NVIDIA старше, чем нужно движку (подходят GTX 16xx, RTX 20xx и новее), — речь распознаёт процессор.", "The NVIDIA card is older than the engine needs (GTX 16xx, RTX 20xx and newer fit), so the processor recognises the speech."); }
                else if (memory < MinMemoryMb) { rank = 2; bad = Tr.S("Видеокарте NVIDIA не хватает памяти (нужно 4 ГБ) — речь распознаёт процессор.", "The NVIDIA card has too little memory (4 GB needed), so the processor recognises the speech."); }
                else if (driver < MinDriver) { rank = 3; bad = string.Format(Tr.S("Видеокарта подходит, но драйвер NVIDIA старый ({0}, нужен {1} или новее). Обновите его и откройте это окно снова — или ставьте так, распознавать будет процессор.", "The card fits, but the NVIDIA driver is old ({0}; {1} or newer is needed). Update it and open this window again — or install as is, and the processor will do the work."), c[0].Trim(), MinDriver); }
                else
                {
                    if (Array.TrueForAll(CppRuntime, delegate(string d) { return inSystem(d); })) return null;
                    rank = 4;
                    bad = Tr.S("Видеокарта подходит, но в Windows нет пакета Microsoft Visual C++ 2015–2022 (x64). Поставьте его и откройте это окно снова — или ставьте так, распознавать будет процессор.", "The card fits, but Windows lacks the Microsoft Visual C++ 2015–2022 package (x64). Install it and open this window again — or install as is, and the processor will do the work.");
                }
                if (rank > best) { best = rank; why = bad; }
            }
            return why;
        }

        private static bool Num(string s, out double v) { return double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v); }
    }
}
