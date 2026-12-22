// SysDeck — «Запись разговора»: состояние и действия — установка, запись, очередь расшифровки. Об окне не знает.
// Живёт, пока работает SysDeck: окно можно закрыть, запись и расшифровка от этого не прервутся.
// Сборка: build.bat (csc.exe из .NET Framework 4.x компилирует все src\*.cs).

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using SysDeck.Capture;

namespace SysDeck.Voice
{
    internal sealed class VoiceSettings
    {
        public string Folder = "", MicId = "", OutputId = "";
        public bool Mic = true, System = true, Room, LiveText = true;
        public int Speakers;        // 0 — определить самим

        // Документы под OneDrive уезжали бы в облако вместе с чужими голосами — тогда папка пользователя.
        public static string DefaultFolder()
        {
            string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            bool cloud = docs.Length == 0 || docs.IndexOf("OneDrive", StringComparison.OrdinalIgnoreCase) >= 0;
            return Path.Combine(cloud ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) : docs, "SysDeck Voice");
        }

        public VoiceSettings Clone() { return (VoiceSettings)MemberwiseClone(); }

        private static string Flag(bool b) { return b ? "1" : "0"; }

        public void Save(string path)
        {
            JVal o = JVal.NewObj();
            o.Set("folder", JVal.NewStr(Folder));
            o.Set("mic", JVal.NewNum(Flag(Mic)));
            o.Set("system", JVal.NewNum(Flag(System)));
            o.Set("micId", JVal.NewStr(MicId));
            o.Set("outputId", JVal.NewStr(OutputId));
            o.Set("room", JVal.NewNum(Flag(Room)));
            o.Set("liveText", JVal.NewNum(Flag(LiveText)));
            o.Set("speakers", JVal.NewNum(Speakers.ToString(CultureInfo.InvariantCulture)));
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            VoiceSession.WriteAtomic(path, Jsn.Write(o), false);
        }

        public static VoiceSettings Load(string path)
        {
            VoiceSettings s = new VoiceSettings();
            try
            {
                if (File.Exists(path))
                {
                    JVal o = Jsn.Parse(File.ReadAllText(path, Encoding.UTF8));
                    s.Folder = o.GetStr("folder") ?? "";
                    s.MicId = o.GetStr("micId") ?? "";
                    s.OutputId = o.GetStr("outputId") ?? "";
                    s.Mic = o.GetStr("mic") != "0";
                    s.System = o.GetStr("system") != "0";
                    s.Room = o.GetStr("room") == "1";
                    s.LiveText = o.GetStr("liveText") != "0";
                    int.TryParse(o.GetStr("speakers") ?? "0", NumberStyles.Integer, CultureInfo.InvariantCulture, out s.Speakers);
                    s.Speakers = Math.Max(0, Math.Min(8, s.Speakers));
                }
            }
            catch (FormatException) { }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            if (s.Folder.Length == 0) s.Folder = DefaultFolder();
            if (!s.Mic && !s.System) s.Mic = s.System = true;
            return s;
        }
    }

    internal sealed class VoiceHost
    {
        internal const string OpInstall = "install", OpRecord = "record", OpTranscribe = "transcribe";

        private readonly object _gate = new object();
        private readonly string _dir, _exe;
        private readonly VoicePart[] _cpuParts, _gpuParts;     // _gpuParts — null: видеокарта не рассматривается
        private readonly Func<string> _probe;
        private VoicePart[] _parts;                             // что установлено или будет установлено
        private bool _gpu, _looked;
        private VoiceSettings _settings;
        private VoiceSetup _setup;
        private VoiceRecorder _rec;
        private VoiceClient _live, _job;
        private Thread _liveThread, _worker;
        private readonly List<VoiceSession> _queue = new List<VoiceSession>();
        private readonly List<VoicePhrase> _phrases = new List<VoicePhrase>();
        private List<VoiceSession> _sessions = new List<VoiceSession>();
        private bool _installed, _switching, _shut;
        private volatile bool _liveOff;
        private readonly object _names = new object();     // имена правит окно, а дописывает разговор поток расшифровки

        internal Func<VoiceRecordOptions, string, VoiceRecorder> StartRecorder = VoiceRecorder.Start;

        // Из любого потока: состояние изменилось. Окно перечитывает его у себя.
        public event Action Changed;
        // Операция началась/закончилась — чтобы выход из программы спросил, прежде чем её прервать.
        public Action<string, bool> Busy;
        // Готовая расшифровка (null — готова установка).
        public event Action<VoiceSession> Finished;
        // Случилось то, чего человек не заказывал и без открытого окна не заметит: запись встала, расшифровка не удалась.
        public event Action<string> Trouble;

        public string InstallTitle { get; private set; }
        public double InstallFraction { get; private set; }
        public string InstallError { get; private set; }
        public string RecordError { get; private set; }
        public VoiceSession Recording { get; private set; }
        public VoiceSession Transcribing { get; private set; }
        public string Stage { get; private set; }
        public double Fraction { get; private set; }
        // До установки — почему видеокарта не пойдёт в дело; пусто — пойдёт или её нет.
        public string GpuAdvice { get; private set; }
        // Видеокарта отказала, и последнюю работу доделал процессор.
        public string GpuNote { get; private set; }
        public bool OnGpu { get { return _installed && _gpu; } }
        public bool GpuKit { get { return _parts == _gpuParts; } }

        public VoiceHost(string dir, string exe, VoicePart[] parts) : this(dir, exe, parts, null, null) { }

        // probe — годится ли видеокарта: null — да, иначе причина (VoiceGpu.Probe).
        public VoiceHost(string dir, string exe, VoicePart[] cpuParts, VoicePart[] gpuParts, Func<string> probe)
        {
            _dir = dir; _exe = exe; _cpuParts = cpuParts; _gpuParts = gpuParts; _probe = probe;
            InstallTitle = InstallError = RecordError = Stage = GpuAdvice = GpuNote = "";
            _settings = VoiceSettings.Load(SettingsFile);
            _parts = gpuParts != null && VoiceSetup.Installed(dir, gpuParts) ? gpuParts : cpuParts;
            _installed = VoiceSetup.Installed(dir, _parts);
            _gpu = GpuKit && VoiceSetup.ReadGpuOff(dir).Length == 0;
        }

        // Какой комплект ставить: спрашивает видеокарту. Каждый раз, пока ничего не стоит, — драйвер могли обновить.
        public void Look()
        {
            if (_gpuParts != null && !_installed && _setup == null) Start("voice-gpu", LookNow);
        }

        private void LookNow()
        {
            string why = _probe();
            lock (_gate)
            {
                _looked = true;
                if (_setup != null || _installed) return;
                _parts = why == null ? _gpuParts : _cpuParts;
                GpuAdvice = why ?? "";
            }
            Fire();
        }

        private string SettingsFile { get { return Path.Combine(_dir, "voice.json"); } }
        public string LogFile { get { return Path.Combine(_dir, "worker.log"); } }
        public bool Installed { get { return _installed; } }
        public bool Installing { get { return _setup != null; } }
        public bool Starting { get { return _switching && _rec == null; } }
        public bool Stopping { get { return _switching && _rec != null; } }
        public VoiceRecorder Recorder { get { return _rec; } }
        public long PackageBytes { get { return VoiceSetup.TotalBytes(_parts); } }
        public VoiceSettings Settings { get { lock (_gate) return _settings.Clone(); } }
        public List<VoiceSession> Sessions { get { lock (_gate) return new List<VoiceSession>(_sessions); } }
        public List<VoicePhrase> LivePhrases { get { lock (_gate) return new List<VoicePhrase>(_phrases); } }
        public bool Queued(string dir) { lock (_gate) return _queue.Exists(delegate(VoiceSession s) { return s.Dir == dir; }); }

        private void Fire()
        {
            Action c = Changed;
            if (c != null && !_shut) c();
        }

        private void Mark(string op, bool on) { if (Busy != null) Busy(op, on); }

        public void Apply(VoiceSettings s)
        {
            lock (_gate) _settings = s.Clone();
            try { s.Save(SettingsFile); }
            catch (IOException ex) { RecordError = ex.Message; }
            catch (UnauthorizedAccessException ex) { RecordError = ex.Message; }
            Fire();
        }

        // Папка может лежать на медленном диске — список читается не в потоке окна.
        public void Reload() { ThreadPool.QueueUserWorkItem(delegate { ReloadNow(); }); }

        internal void ReloadNow()
        {
            List<VoiceSession> all = VoiceSession.List(Settings.Folder);
            lock (_gate) _sessions = all;
            Fire();
        }

        // ================= установка =================
        public void Install()
        {
            if (_gpuParts != null && !_looked) { Start("voice-gpu", delegate { LookNow(); Install(); }); return; }
            lock (_gate)
            {
                if (_setup != null || _shut) return;
                _setup = new VoiceSetup(_dir, _parts, SelfCheck);
            }
            InstallError = ""; InstallFraction = 0; InstallTitle = Tr.S("Подготовка…", "Preparing…");
            Mark(OpInstall, true);
            Start("voice-install", RunInstall);
            Fire();
        }

        private void RunInstall()
        {
            VoiceSetup s = _setup;
            int last = -1;
            s.OnProgress = delegate(string title, long got, long total)
            {
                bool check = title.Length == 0;
                string t = check ? Tr.S("Проверка на образце речи…", "Checking on a speech sample…") : title;
                double f = total > 0 ? got / (double)total : 0;
                int step = (int)(f * 500);
                if (step == last && t == InstallTitle) return;
                last = step;
                InstallTitle = t; InstallFraction = f;
                Fire();
            };
            bool ok = false;
            try { s.Run(); ok = true; }
            catch (OperationCanceledException) { InstallError = Tr.S("Установка остановлена. Скачанное сохранено — можно продолжить.", "Installation stopped. What was downloaded is kept — you can resume."); }
            catch (VoiceSetupException ex) { InstallError = ex.Message; Warn(Tr.S("Модели речи не установились: ", "The speech models were not installed: ") + ex.Message); }
            finally
            {
                lock (_gate) { _setup = null; _installed = ok; _gpu = GpuKit && s.GpuOff.Length == 0; }
                Mark(OpInstall, false);
            }
            Fire();
            if (!ok) return;
            Tell(null);
            // Записанное, пока моделей не было, ждало именно этого — и запись, которую оборвало отключение питания, тоже.
            foreach (VoiceSession w in VoiceSession.List(Settings.Folder))
                if ((w.State == VoiceSession.Recorded || w.State == VoiceSession.Recording) && (Recording == null || Recording.Dir != w.Dir)) Transcribe(w);
        }

        // null — установленное расшифровало образец.
        private string SelfCheck(Func<bool> cancelled)
        {
            VoiceClient now = null, last;
            using (Timer poll = new Timer(delegate { VoiceClient c = now; if (c != null && cancelled()) c.Cancel(); }, null, 200, 200))
            {
                if (!RunJob(VoiceJob.SelfCheck, "", JobThreads, GpuKit, delegate(VoiceClient c) { now = c; }, out last)) return Reason(last);
                _setup.GpuOff = GpuNote;
                return null;
            }
        }

        // Ошибки, в которых видеокарта ни при чём: повторять на процессоре незачем.
        private static readonly string[] NotGpu = { "io", "session", "job", "start", "x64-only" };

        // Работа на видеокарте, а если та отказала (память заняла игра, обновился драйвер) — заново на процессоре.
        // started — перед каждым запуском: кого останавливать, если человек передумает.
        private bool RunJob(string mode, string session, int threads, bool gpu, Action<VoiceClient> started, out VoiceClient last)
        {
            GpuNote = "";
            VoiceClient first = last = new VoiceClient(Job(mode, session, threads, gpu), _exe, LogFile);
            started(first);
            if (first.Run()) return true;
            if (!gpu || first.Cancelled || _shut || Array.IndexOf(NotGpu, first.ErrorCode) >= 0) return false;
            GpuNote = string.Format(Tr.S("Видеокарта не справилась ({0}) — речь распознал процессор.", "The graphics card failed ({0}), so the processor recognised the speech."), first.ErrorMessage);
            last = new VoiceClient(Job(mode, session, threads, false), _exe, LogFile);
            started(last);
            if (first.Cancelled) last.Cancel();     // остановили между двумя запусками
            return last.Run();
        }

        public void CancelInstall()
        {
            VoiceSetup s = _setup;
            if (s != null) ThreadPool.QueueUserWorkItem(delegate { s.Cancel(); });
        }

        // Удалить модели нельзя, пока ими пользуются.
        public bool CanRemove { get { return _installed && _setup == null && _rec == null && Transcribing == null; } }

        public void RemoveModels()
        {
            if (!CanRemove) return;
            try { VoiceSetup.Remove(_dir, _gpuParts ?? _parts); InstallError = GpuNote = ""; }
            catch (IOException ex) { InstallError = ex.Message; }
            catch (UnauthorizedAccessException ex) { InstallError = ex.Message; }
            _installed = VoiceSetup.Installed(_dir, _parts);
            Look();
            Fire();
        }

        private static int JobThreads { get { return Math.Max(1, Math.Min(8, Environment.ProcessorCount / 2)); } }

        private VoiceJob Job(string mode, string session, int threads, bool gpu)
        {
            VoiceJob j = new VoiceJob();
            j.Mode = mode; j.DataDir = _dir; j.SessionDir = session; j.Threads = threads; j.English = Tr.En; j.Gpu = gpu;
            return j;
        }

        // Коды движка — в слова, по которым понятно, что делать.
        internal static string Reason(VoiceClient c)
        {
            string why;
            switch (c.ErrorCode)
            {
                case "engine-hash":
                case "engine-missing":
                case "engine-load":
                case "model-load":
                case "selfcheck": why = Tr.S("файлы моделей повреждены — установите их заново", "the model files are damaged — install them again"); break;
                case "x64-only": why = Tr.S("нужна 64-разрядная Windows", "64-bit Windows is required"); break;
                case "memory": why = Tr.S("не хватило памяти — закройте тяжёлые программы и повторите", "not enough memory — close heavy programs and try again"); break;
                case "crashed": why = Tr.S("движок речи аварийно завершился", "the speech engine crashed"); break;
                default: return c.ErrorMessage;
            }
            return why + " (" + c.ErrorMessage + ")";
        }

        private Thread Start(string name, ThreadStart body)
        {
            Thread t = new Thread(body);
            t.IsBackground = true;
            t.Name = name;
            t.Start();
            return t;
        }

        // ================= запись =================
        public void StartRecording()
        {
            lock (_gate)
            {
                if (_rec != null || _switching || _shut) return;
                _switching = true;
                _phrases.Clear();
            }
            RecordError = "";
            Mark(OpRecord, true);
            Fire();
            Start("voice-start", RunStart);
        }

        private void RunStart()
        {
            VoiceSettings o = Settings;
            string dir = null, error = null;
            try
            {
                if (VoiceRecorder.FreeBytes(o.Folder) < VoiceRecorder.StartFreeBytes)
                    throw new IOException(Tr.S("для записи нужно хотя бы 500 МБ свободного места", "recording needs at least 500 MB of free space"));
                dir = VoiceSession.NewDir(o.Folder, DateTime.Now);
                VoiceRecordOptions r = new VoiceRecordOptions();
                r.Mic = o.Mic; r.System = o.System; r.MicId = o.MicId; r.OutputId = o.OutputId;
                VoiceRecorder rec = StartRecorder(r, dir);
                VoiceSession s = new VoiceSession();
                s.Dir = dir; s.Started = rec.Started; s.State = VoiceSession.Recording;
                s.Speakers = o.Speakers; s.Room = o.Room && o.Mic;
                bool broken = false;
                Action<string> failed = delegate(string why)
                {
                    lock (_gate) { if (broken) return; broken = true; }
                    RecordError = Tr.S("Запись остановлена: ", "Recording stopped: ") + why + Tr.S(". Записанное сохранено.", ". What was recorded is kept.");
                    Warn(RecordError);
                    ThreadPool.QueueUserWorkItem(delegate { StopRecording(); });
                };
                rec.Failed += failed;
                // Паузы нужны тексту для времени на часах: сохраняются сразу, иначе пропали бы вместе с питанием.
                rec.PausesChanged += delegate { s.Pauses = rec.Pauses(); SaveQuiet(s); };
                SaveQuiet(s);
                if (o.LiveText && _installed) StartLive(s);
                // Остановить можно только то, что запущено целиком: до этой строки «Стоп» ждёт.
                lock (_gate) { Recording = s; _switching = false; _rec = rec; }     // _rec последним: кто его увидел без замка, видит и остальное
                if (rec.Failure.Length > 0) failed(rec.Failure);     // сломалась раньше, чем мы о ней узнали
                if (broken) ThreadPool.QueueUserWorkItem(delegate { StopRecording(); });
            }
            catch (IOException ex) { error = ex.Message; }
            catch (UnauthorizedAccessException ex) { error = ex.Message; }
            catch (AudioException ex) { error = Problems(ex.Reason.Split(',')); }       // ни один источник звука не открылся
            if (error != null)
            {
                RecordError = Tr.S("Запись не началась: ", "Recording did not start: ") + error;
                lock (_gate) _switching = false;
                DropEmpty(dir);
                Mark(OpRecord, false);
            }
            Fire();
            if (_shut) StopRecording();
        }

        private void SaveQuiet(VoiceSession s)
        {
            try { s.Save(); }
            catch (IOException ex) { RecordError = ex.Message; }
            catch (UnauthorizedAccessException ex) { RecordError = ex.Message; }
        }

        internal static string Problems(IEnumerable<string> codes)
        {
            List<string> r = new List<string>();
            foreach (string c in codes) r.Add(SysDeck.Capture.RecordSession.AudioReasonText(c));
            return string.Join("; ", r.ToArray());
        }

        // Папка неудавшейся записи: дорожек в ней нет или они пустые.
        private static void DropEmpty(string dir)
        {
            if (dir == null) return;
            try
            {
                foreach (string f in new string[] { VoiceSession.MicFile, VoiceSession.SystemFile })
                {
                    FileInfo i = new FileInfo(Path.Combine(dir, f));
                    if (i.Exists && i.Length <= VoiceWavWriter.HeaderBytes) i.Delete();
                }
                Directory.Delete(dir, false);       // не пустая — останется
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        // Дорожки распознаются независимо, и реплика одной приходит позже следующей реплики другой.
        internal static void InOrder(List<VoicePhrase> list, VoicePhrase p)
        {
            int at = list.Count;
            while (at > 0 && list[at - 1].Start > p.Start) at--;
            list.Insert(at, p);
        }

        private void StartLive(VoiceSession s)
        {
            Action<VoiceClient> started = delegate(VoiceClient c)
            {
                bool first = true;
                c.OnPhrase = delegate(VoicePhrase p)
                {
                    lock (_gate)
                    {
                        // Второй заход, после отказа видеокарты, слышит то же самое заново.
                        if (first) _phrases.RemoveAll(delegate(VoicePhrase x) { return x.End > p.Start; });
                        first = false;
                        InOrder(_phrases, p);
                    }
                    Fire();
                };
                lock (_gate) { _live = c; if (_liveOff) c.Cancel(); }
            };
            _liveOff = false;
            lock (_gate) _liveThread = Start("voice-live", delegate { VoiceClient last; RunJob(VoiceJob.Live, s.Dir, 2, _gpu, started, out last); });
        }

        public void TogglePause()
        {
            VoiceRecorder r = _rec;
            if (r == null || _switching) return;
            if (r.Paused) r.Resume(); else r.Pause();
            Fire();
        }

        public void StopRecording()
        {
            lock (_gate)
            {
                if (_rec == null || _switching) return;
                _switching = true;
            }
            Fire();
            Start("voice-stop", delegate { FinishRecording(true); });
        }

        private void FinishRecording(bool transcribe)
        {
            VoiceRecorder r = _rec;
            VoiceSession s = Recording;
            r.Stop();
            // Черновик больше не нужен: итоговый проход прочитает дорожки заново. Процесс гасится, чтобы не делить с ним ядра.
            Thread draft;
            lock (_gate) { _liveOff = true; draft = _liveThread; if (_live != null) _live.Cancel(); }
            if (draft != null) draft.Join(3000);
            s.Seconds = r.Seconds;
            s.Pauses = r.Pauses();
            s.State = VoiceSession.Recorded;
            SaveQuiet(s);
            lock (_gate) { _rec = null; Recording = null; _live = null; _liveThread = null; _switching = false; }
            Mark(OpRecord, false);
            if (transcribe && _installed) Transcribe(s);
            ReloadNow();
        }

        // ================= расшифровка =================
        public void Transcribe(VoiceSession s)
        {
            lock (_gate)
            {
                if (_shut || !_installed || Queued(s.Dir) || Transcribing != null && Transcribing.Dir == s.Dir) return;
                _queue.Add(s);
                if (_worker != null) { Monitor.PulseAll(_gate); }
                else { Mark(OpTranscribe, true); _worker = Start("voice-transcribe", RunQueue); }
            }
            Fire();
        }

        private void RunQueue()
        {
            while (true)
            {
                VoiceSession s;
                VoiceClient c;
                lock (_gate)
                {
                    if (_queue.Count == 0 || _shut) { _worker = null; Transcribing = null; Mark(OpTranscribe, false); break; }
                    s = _queue[0];
                    _queue.RemoveAt(0);
                    Transcribing = s;
                }
                bool ok = RunJob(VoiceJob.Transcribe, s.Dir, JobThreads, _gpu, delegate(VoiceClient x)
                {
                    x.OnProgress = delegate(string stage, double f) { Stage = stage; Fraction = f; Fire(); };
                    lock (_gate) { _job = x; Stage = "voices"; Fraction = 0; }
                    Fire();
                }, out c);
                string why = Complete(s, ok, c);
                lock (_gate) { _job = null; Transcribing = null; }
                ReloadNow();
                if (why == null) Tell(s);
                else if (why.Length > 0) Warn(why);
            }
            Fire();
        }

        // Что сказать человеку: null — текст готов, "" — остановил сам, иначе — что не получилось.
        private string Complete(VoiceSession s, bool ok, VoiceClient c)
        {
            lock (_names)
            {
                VoiceSession now = VoiceSession.Load(s.Dir);
                if (now != null) s.Names = now.Names;       // пока шла расшифровка, собеседника могли переименовать
                string why = null;
                try
                {
                    List<VoicePhrase> p = ok ? VoiceTranscript.Load(s.TranscriptPath) : null;
                    if (p != null)
                    {
                        s.State = VoiceSession.Done;
                        s.Error = why = Document(s, p);
                    }
                    else
                    {
                        // Повторная попытка не удалась — прежний текст всё ещё готов, и его видно.
                        bool before = VoiceTranscript.Load(s.TranscriptPath) != null;
                        why = c.Cancelled ? "" : ok ? Tr.S("расшифровка не записалась на диск", "the transcript was not written to disk") : Reason(c);
                        s.Error = !before || why.Length == 0 ? why : Tr.S("Текст прежний, заново не получилось: ", "The text is the old one, the new attempt failed: ") + why;
                        s.State = before ? VoiceSession.Done : c.Cancelled ? VoiceSession.Recorded : VoiceSession.Failed;
                        if (why.Length > 0) why = Tr.S("Разговор не расшифрован: ", "The conversation was not transcribed: ") + why;
                    }
                }
                catch (IOException ex) { s.State = VoiceSession.Failed; s.Error = why = ex.Message; }
                catch (UnauthorizedAccessException ex) { s.State = VoiceSession.Failed; s.Error = why = ex.Message; }
                if (s.Error == null) s.Error = "";
                try { s.Save(); }
                catch (IOException ex) { why = why ?? ex.Message; }
                catch (UnauthorizedAccessException ex) { why = why ?? ex.Message; }
                return why;
            }
        }

        // null — документ записан. Расшифровка при отказе цела, поэтому разговор всё равно готов: его видно в окне.
        private static string Document(VoiceSession s, List<VoicePhrase> p)
        {
            string why;
            try { WriteText(s, p); return null; }
            catch (IOException ex) { why = ex.Message; }
            catch (UnauthorizedAccessException ex) { why = ex.Message; }
            return Tr.S("Текстовый файл не записался, возможно, он открыт в другой программе: ", "The text file was not written, it may be open in another program: ") + why;
        }

        internal static void WriteText(VoiceSession s, List<VoicePhrase> p)
        {
            VoiceSession.WriteAtomic(s.ExistingText() ?? s.TextPath, VoiceTranscript.Render(s, p), true);
        }

        public void CancelTranscribe()
        {
            VoiceClient c = _job;
            if (c != null) c.Cancel();
        }

        private void Tell(VoiceSession s)
        {
            Action<VoiceSession> f = Finished;
            if (f != null && !_shut) f(s);
        }

        private void Warn(string what)
        {
            Action<string> f = Trouble;
            if (f != null && !_shut) f(what);
        }

        // Имена собеседников: текст собирается заново из расшифровки, правки самого .txt при этом заменяются.
        public string Rename(VoiceSession s, Dictionary<string, string> names)
        {
            try
            {
                lock (_names)
                {
                    List<VoicePhrase> p = VoiceTranscript.Load(s.TranscriptPath);
                    if (p == null) return Tr.S("Расшифровка не читается.", "The transcript cannot be read.");
                    s.Names = new Dictionary<string, string>(names);
                    s.Save();
                    string why = Document(s, p);
                    if (why == null && s.Error.Length > 0) { s.Error = ""; s.Save(); }     // документ, не записавшийся в прошлый раз, теперь на месте
                    Reload();
                    return why;
                }
            }
            catch (IOException ex) { return ex.Message; }
            catch (UnauthorizedAccessException ex) { return ex.Message; }
        }

        public bool InUse(string dir)
        {
            lock (_gate)
                return Recording != null && Recording.Dir == dir || Transcribing != null && Transcribing.Dir == dir || Queued(dir);
        }

        private bool Switching() { lock (_gate) return _rec != null || _switching; }

        // Выход из программы: запись дописывается и закрывается, процессы гасятся. Повторный вызов безвреден.
        public void Shutdown()
        {
            lock (_gate)
            {
                if (_shut) return;
                _shut = true;
                _queue.Clear();
            }
            VoiceSetup setup = _setup;
            if (setup != null) setup.Cancel();
            CancelTranscribe();
            lock (_gate) { _liveOff = true; if (_live != null) _live.Cancel(); }
            Thread stop = null;
            lock (_gate)
                if (_rec != null && !_switching) { _switching = true; stop = Start("voice-stop", delegate { FinishRecording(false); }); }
            if (stop != null) stop.Join(5000);
            else for (int i = 0; i < 50 && Switching(); i++) Thread.Sleep(100);        // запуск или остановка уже шли
            Thread w = _worker;
            if (w != null) w.Join(2000);
        }
    }
}
