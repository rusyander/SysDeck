// SysDeck — «Запись разговора»: микрофон и звук колонок двумя синхронными дорожками. Захват — тот же, что у видеозаписи
// (Capture.AudioCapture.cs); здесь сведение в моно 16 кГц, выравнивание по времени, паузы и сохранность при сбое.
// Сборка: build.bat (csc.exe из .NET Framework 4.x компилирует все src\*.cs).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using SysDeck.Capture;

namespace SysDeck.Voice
{
    // Пауза в записи: At — секунда звука, на которой она случилась, Length — сколько длилась по часам.
    internal struct VoicePause
    {
        public double At, Length;
        public VoicePause(double at, double length) { At = at; Length = length; }
    }

    // Общая для обеих дорожек шкала: время источника (100 нс от старта, паузы внутри) → кадр 48 кГц в файле.
    internal sealed class VoiceClock
    {
        internal const long Second = 10000000;
        internal const long SleepGap = 60 * Second;     // разрыв без паузы длиннее минуты — компьютер спал

        private readonly object _gate = new object();
        private readonly List<long[]> _pauses = new List<long[]>();  // [начало, конец], 100 нс от старта

        public void Pause(long at) { lock (_gate) if (!Open()) _pauses.Add(new long[] { at, long.MaxValue }); }

        public void Resume(long at)
        {
            lock (_gate) if (Open()) _pauses[_pauses.Count - 1][1] = Math.Max(at, _pauses[_pauses.Count - 1][0]);
        }

        private bool Open() { return _pauses.Count > 0 && _pauses[_pauses.Count - 1][1] == long.MaxValue; }

        // Сон замечает та дорожка, что прочитана первой; вторая попадает в уже записанный разрыв.
        public void Sleep(long from, long to)
        {
            lock (_gate)
            {
                foreach (long[] p in _pauses) if (from < p[1] && to > p[0]) return;
                _pauses.Add(new long[] { from, to });
                _pauses.Sort(delegate(long[] a, long[] b) { return a[0].CompareTo(b[0]); });
            }
        }

        // Время звука без пауз.
        public long Audio(long at)
        {
            lock (_gate)
            {
                long r = at;
                foreach (long[] p in _pauses)
                {
                    if (p[0] >= at) break;
                    r -= Math.Min(at, p[1]) - p[0];
                }
                return r;
            }
        }

        public List<VoicePause> Pauses()
        {
            lock (_gate)
            {
                List<VoicePause> r = new List<VoicePause>();
                long before = 0;
                foreach (long[] p in _pauses)
                {
                    if (p[1] == long.MaxValue) break;
                    r.Add(new VoicePause((p[0] - before) / (double)Second, (p[1] - p[0]) / (double)Second));
                    before += p[1] - p[0];
                }
                return r;
            }
        }
    }

    // Одна дорожка: стерео 48 кГц с метками времени → моно 16 кГц без сдвига относительно соседней дорожки.
    internal sealed class VoiceTrack : IDisposable
    {
        private const int InRate = 48000, Tolerance = InRate / 100;     // 10 мс: ниже — округление меток, а не пропуск
        private readonly AudioResampler _rs = new AudioResampler(InRate, VoiceWavWriter.Rate);
        private readonly VoiceClock _clock;
        private readonly VoiceWavWriter _wav;
        private float[] _out = new float[8192], _mono = new float[4096];
        private readonly float[] _zeros = new float[9600];
        private long _in, _lastEnd;         // кадры 48 кГц, отданные в пересчёт; конец прошлого куска по часам источника
        private readonly float _quiet;      // тише — дорожка молчит
        private float _peak;
        private long _heardAt;              // кадр 48 кГц, на котором дорожка в последний раз звучала

        public VoiceTrack(VoiceClock clock, string path, float quiet) { _clock = clock; _quiet = quiet; _wav = new VoiceWavWriter(path); }

        public long InputFrames { get { return Interlocked.Read(ref _in); } }
        public double Seconds { get { return InputFrames / (double)InRate; } }
        public double SilentSeconds { get { return (InputFrames - Interlocked.Read(ref _heardAt)) / (double)InRate; } }

        // Пик с прошлого опроса: индикатор уровня в окне.
        public float TakePeak() { float p = _peak; _peak = 0; return p; }

        public void Accept(float[] stereo, int frames, long at)
        {
            long end = at + frames * VoiceClock.Second / InRate;
            if (at - _lastEnd >= VoiceClock.SleepGap && _clock.Audio(at) - _clock.Audio(_lastEnd) >= VoiceClock.SleepGap)
                _clock.Sleep(_lastEnd, at);
            _lastEnd = end;
            long want = _clock.Audio(at) * InRate / VoiceClock.Second;
            int skip = 0;
            if (want - _in > Tolerance) Silence(want - _in);
            else if (_in - want > Tolerance) skip = (int)Math.Min(frames, _in - want);
            for (int i = skip; i < frames; i++)
            {
                float m = (stereo[2 * i] + stereo[2 * i + 1]) * 0.5f;
                stereo[2 * i] = m; stereo[2 * i + 1] = m;
                if (m < 0) m = -m;
                if (m > _peak) _peak = m;
                if (m > _quiet) Interlocked.Exchange(ref _heardAt, _in + i - skip);
            }
            Feed(stereo, skip, frames - skip);
        }

        // Добить тишиной до нужной длины: дорожки заканчиваются одним кадром.
        public void PadTo(long frames48) { if (frames48 > _in) Silence(frames48 - _in); }

        private void Silence(long frames)
        {
            while (frames > 0)
            {
                int n = (int)Math.Min(frames, _zeros.Length / 2);
                Feed(_zeros, 0, n);
                frames -= n;
            }
        }

        private void Feed(float[] stereo, int offset, int frames)
        {
            if (frames <= 0) return;
            _rs.Write(stereo, offset, frames);
            Interlocked.Add(ref _in, frames);
            Drain(long.MaxValue);
        }

        private void Drain(long limit)
        {
            int n;
            while (limit > 0 && (n = _rs.Read(_out, (int)Math.Min(limit, _out.Length / 2))) > 0)
            {
                if (_mono.Length < n) _mono = new float[n];
                for (int i = 0; i < n; i++) _mono[i] = _out[2 * i];
                _wav.Write(_mono, 0, n);
                limit -= n;
            }
        }

        // Хвост фильтра: последние миллисекунды лежат в пересчёте и без этого пропали бы.
        public void Finish()
        {
            long want = _in / 3;
            _rs.Write(_zeros, 0, AudioResampler.Half * 2);
            Drain(want - _wav.Frames);
        }

        public void Flush(bool disk) { _wav.Flush(disk); }
        public void Dispose() { _wav.Dispose(); }
    }

    internal sealed class VoiceRecordOptions
    {
        public bool Mic = true, System = true;
        public string MicId = "", OutputId = "";
    }

    internal sealed class VoiceRecorder
    {
        internal const long StartFreeBytes = 500L << 20, StopFreeBytes = 200L << 20;

        private readonly VoiceClock _clock = new VoiceClock();
        private readonly VoiceTrack _mic, _sys;
        private readonly IAudioSource _micSrc, _sysSrc;
        private readonly Action<long> _stopSources, _pauseSources, _resumeSources;
        private readonly IDisposable _owner;
        private readonly string _dir;
        private readonly long _startQpc;
        // Слушает один поток, на диск пишет другой: уснувший диск или сеть держат запись секундами, а у захвата запас
        // всего 10 секунд — звук копится в памяти.
        private readonly Thread _thread, _listener;
        private readonly Queue<Chunk> _heard = new Queue<Chunk>();
        private long _waiting;                                  // кадров в _heard
        internal long MaxWaiting = 300 * 48000;                 // 5 минут одной дорожки, около 115 МБ
        internal int DiskMs = 5000;                             // как часто сбрасывать на диск и смотреть на свободное место
        private readonly object _gate = new object();
        private volatile bool _stop, _paused;
        private long _stopQpc;
        private volatile string _failure = "";
        private int _told;

        public readonly DateTime Started = DateTime.Now;
        public readonly List<string> Unavailable = new List<string>();
        // Запись остановилась сама: нет места или ошибка диска. Вызывается из потока записи.
        public event Action<string> Failed;
        // Пауза закончилась (или компьютер проснулся). Из потока записи.
        public event Action PausesChanged;
        internal Action BeforeWrite = null;                     // тест останавливает здесь «диск»

        private struct Chunk
        {
            public VoiceTrack Track;
            public float[] Stereo;
            public int Frames;
            public long At;
        }

        public bool Paused { get { return _paused; } }
        public string Failure { get { return _failure; } }
        public double Seconds { get { return Math.Max(_mic != null ? _mic.Seconds : 0, _sys != null ? _sys.Seconds : 0); } }
        public float MicPeak() { return _mic != null ? _mic.TakePeak() : 0; }
        public float SystemPeak() { return _sys != null ? _sys.TakePeak() : 0; }
        public double MicSilent { get { return _mic != null ? _mic.SilentSeconds : 0; } }
        public double SystemSilent { get { return _sys != null ? _sys.SilentSeconds : 0; } }
        public List<VoicePause> Pauses() { return _clock.Pauses(); }

        internal static AudioCaptureOptions Options(VoiceRecordOptions o, Func<List<AudioDeviceInfo>> mics, Func<List<AudioDeviceInfo>> outputs, List<string> replaced)
        {
            AudioCaptureOptions c = new AudioCaptureOptions();
            c.SystemSound = o.System;
            c.Microphone = o.Mic;
            c.MicMono = true;
            c.SeparateTracks = true;
            c.MicDeviceId = Device(o.Mic, o.MicId, mics, "mic-replaced", replaced);
            c.OutputDeviceId = Device(o.System, o.OutputId, outputs, "system-replaced", replaced);
            return c;
        }

        // null — устройство по умолчанию; пустую строку захват звука понял бы как имя устройства и не нашёл бы его.
        // Выбранную гарнитуру вынули — пишется то, что стоит по умолчанию, а не тишина.
        private static string Device(bool wanted, string id, Func<List<AudioDeviceInfo>> present, string code, List<string> replaced)
        {
            if (!wanted || string.IsNullOrEmpty(id)) return null;
            if (present().Exists(delegate(AudioDeviceInfo d) { return string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase); })) return id;
            replaced.Add(code);
            return null;
        }

        // Источники, не открывшиеся на старте, пишут тишину и пробуют открыться снова — об этом скажет Unavailable.
        public static VoiceRecorder Start(VoiceRecordOptions o, string dir)
        {
            List<string> replaced = new List<string>();
            AudioCaptureOptions c = Options(o, AudioDevices.Microphones, AudioDevices.Outputs, replaced);
            AudioCapture cap = AudioCapture.Create(c);
            bool ok = false;
            try
            {
                VoiceRecorder r = new VoiceRecorder(dir, cap.MicTrack, cap.SystemTrack, cap.Stop, cap.Pause, cap.Resume, cap);
                r.Unavailable.AddRange(replaced);
                r.Unavailable.AddRange(cap.Unavailable);
                ok = true;
                return r;
            }
            finally { if (!ok) cap.Dispose(); }
        }

        internal VoiceRecorder(string dir, IAudioSource mic, IAudioSource sys, Action<long> stop, Action<long> pause, Action<long> resume, IDisposable owner)
        {
            _dir = dir;
            _micSrc = mic; _sysSrc = sys;
            _stopSources = stop; _pauseSources = pause; _resumeSources = resume; _owner = owner;
            bool ok = false;
            try
            {
                if (mic != null) _mic = new VoiceTrack(_clock, Path.Combine(dir, VoiceSession.MicFile), 0.002f);
                if (sys != null) _sys = new VoiceTrack(_clock, Path.Combine(dir, VoiceSession.SystemFile), 0.0001f);   // убавленные колонки — ещё не тишина: без звука там ровный ноль
                _startQpc = Stopwatch.GetTimestamp();
                if (mic != null) mic.Start(_startQpc);
                if (sys != null) sys.Start(_startQpc);
                ok = true;
            }
            finally
            {
                if (!ok) { Close(_mic); Close(_sys); }      // иначе открытый файл не дал бы убрать пустую папку
            }
            _listener = new Thread(Listen);
            _listener.IsBackground = true;
            _listener.Name = "voice-listen";
            _listener.Priority = ThreadPriority.AboveNormal;
            _thread = new Thread(Loop);
            _thread.IsBackground = true;
            _thread.Name = "voice-record";
            _listener.Start();
            _thread.Start();
        }

        private long Since(long qpc) { return (long)((qpc - _startQpc) * (double)VoiceClock.Second / Stopwatch.Frequency); }

        public void Pause()
        {
            lock (_gate)
            {
                if (_paused || _stop) return;
                long q = Stopwatch.GetTimestamp();
                _pauseSources(q);
                _clock.Pause(Since(q));
                _paused = true;
            }
        }

        public void Resume()
        {
            lock (_gate)
            {
                if (!_paused || _stop) return;
                long q = Stopwatch.GetTimestamp();
                _resumeSources(q);
                _clock.Resume(Since(q));
                _paused = false;
            }
        }

        // Не из потока окна: ждёт хвост звука до секунды. Повторный вызов безвреден.
        public void Stop()
        {
            Halt();
            _thread.Join();
        }

        private void Halt()
        {
            lock (_gate)
            {
                if (!_stop)
                {
                    _stopQpc = Stopwatch.GetTimestamp();
                    if (_paused) _clock.Resume(Since(_stopQpc));
                    _stop = true;
                }
            }
        }

        [DllImport("kernel32.dll")] internal static extern uint SetThreadExecutionState(uint flags);

        private void Listen()
        {
            float[] buf = new float[9600];
            while (!_stop)
            {
                Pump(buf);
                Thread.Sleep(50);
            }
            _stopSources(_stopQpc);
            Pump(buf);
        }

        private void Loop()
        {
            int pauses = 0;
            Stopwatch flush = Stopwatch.StartNew(), disk = Stopwatch.StartNew();
            SetThreadExecutionState(0x80000000 | 0x00000001);   // не засыпать, пока идёт запись; снимается сама вместе с потоком
            try
            {
                while (!_listener.Join(100))
                {
                    Write();
                    if (flush.ElapsedMilliseconds >= 1000) { Flush(false); flush.Restart(); }
                    if (disk.ElapsedMilliseconds >= DiskMs)
                    {
                        Flush(true);
                        disk.Restart();
                        if (FreeBytes(_dir) < StopFreeBytes) throw new IOException(Tr.S("на диске осталось меньше 200 МБ", "less than 200 MB left on the disk"));
                        int n = _clock.Pauses().Count;
                        Action changed = PausesChanged;
                        if (n != pauses && changed != null) changed();
                        pauses = n;
                    }
                }
                Write();
                long end = Math.Max(_mic != null ? _mic.InputFrames : 0, _sys != null ? _sys.InputFrames : 0);
                if (_mic != null) { _mic.PadTo(end); _mic.Finish(); }
                if (_sys != null) { _sys.PadTo(end); _sys.Finish(); }
            }
            catch (IOException ex) { if (_failure.Length == 0) _failure = ex.Message; }
            catch (UnauthorizedAccessException ex) { if (_failure.Length == 0) _failure = ex.Message; }
            finally
            {
                Halt();
                _listener.Join();
                Close(_mic);
                Close(_sys);
                if (_owner != null) _owner.Dispose();
            }
            if (_failure.Length > 0) Tell();
        }

        private void Close(VoiceTrack t)
        {
            if (t == null) return;
            try { t.Dispose(); }
            catch (IOException ex) { if (_failure.Length == 0) _failure = ex.Message; }
        }

        private void Flush(bool disk)
        {
            if (_mic != null) _mic.Flush(disk);
            if (_sys != null) _sys.Flush(disk);
        }

        private void Pump(float[] buf)
        {
            Pump(_micSrc, _mic, buf);
            Pump(_sysSrc, _sys, buf);
        }

        private void Pump(IAudioSource src, VoiceTrack track, float[] buf)
        {
            if (src == null) return;
            long at;
            int n;
            while ((n = src.Read(buf, buf.Length / 2, out at)) > 0)
            {
                Chunk c = new Chunk();
                c.Track = track; c.Frames = n; c.At = at;
                c.Stereo = new float[n * 2];
                Array.Copy(buf, c.Stereo, n * 2);
                lock (_heard)
                {
                    if (_waiting + n > MaxWaiting) break;
                    _heard.Enqueue(c);
                    _waiting += n;
                    continue;
                }
            }
            if (n > 0 && !_stop)
            {
                // Записанное до этого места допишется, когда диск очнётся.
                _failure = Tr.S("диск не успевает записывать звук", "the disk cannot keep up with the sound");
                Halt();
                Tell();
            }
        }

        // Один раз: диск, который не очнулся, до конца записи дойти не даст, и сказать надо сразу.
        private void Tell()
        {
            Action<string> f = Failed;
            if (Interlocked.Exchange(ref _told, 1) == 0 && f != null) f(_failure);
        }

        private void Write()
        {
            while (true)
            {
                Chunk c;
                lock (_heard)
                {
                    if (_heard.Count == 0) return;
                    c = _heard.Dequeue();
                    _waiting -= c.Frames;
                }
                if (BeforeWrite != null) BeforeWrite();
                c.Track.Accept(c.Stereo, c.Frames, c.At);
            }
        }

        // Папка может лежать на сетевом диске, о котором DriveInfo не знает, — тогда место не проверяем.
        internal static long FreeBytes(string dir)
        {
            try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(dir))).AvailableFreeSpace; }
            catch (ArgumentException) { return long.MaxValue; }
            catch (IOException) { return long.MaxValue; }
            catch (UnauthorizedAccessException) { return long.MaxValue; }
        }
    }
}
