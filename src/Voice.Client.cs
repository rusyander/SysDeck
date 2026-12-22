// SysDeck — «Запись разговора»: сторона окна — запуск процесса с движком, разбор его строк, отмена и сторож зависания.
// Сборка: build.bat (csc.exe из .NET Framework 4.x компилирует все src\*.cs).

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace SysDeck.Voice
{
    internal sealed class VoiceClient : IDisposable
    {
        internal int SilenceMs = 5 * 60 * 1000;     // дольше процесс не молчит: этапы отчитываются каждые секунды
        private const int AsleepMs = 5000;          // опрос идёт раз в 0,1 с: такой разрыв — это сон компьютера, а не зависание
        internal Func<long> Now = Stopwatch.GetTimestamp;

        private readonly VoiceJob _job;
        private readonly string _exe, _log;
        private readonly object _gate = new object();
        private readonly StringBuilder _err = new StringBuilder();
        private Process _p;
        private IntPtr _kill;
        private volatile bool _cancelled;
        private bool _done;

        public Action<VoicePhrase> OnPhrase;
        public Action<string, double> OnProgress;

        public string ErrorCode { get; private set; }
        public string ErrorMessage { get; private set; }
        public bool Cancelled { get { return _cancelled; } }

        public VoiceClient(VoiceJob job, string exe, string log)
        {
            _job = job; _exe = exe; _log = log;
            ErrorCode = ""; ErrorMessage = "";
        }

        private static double Ms(long ticks) { return ticks * 1000.0 / Stopwatch.Frequency; }

        // Блокирует до конца работы процесса. true — процесс сам сказал «done» и вышел с нулём.
        public bool Run()
        {
            // Длинную расшифровку оставляют и уходят: компьютер не должен заснуть посреди неё. При записи не спать велит сама запись.
            if (_job.Mode == VoiceJob.Live) return Watch();
            VoiceRecorder.SetThreadExecutionState(0x80000000 | 0x00000001);
            try { return Watch(); }
            finally { VoiceRecorder.SetThreadExecutionState(0x80000000); }
        }

        private bool Watch()
        {
            string file = Path.Combine(Path.GetTempPath(), "sysdeck-voice-" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                File.WriteAllText(file, _job.ToJson(), new UTF8Encoding(false));
                if (!Start(file)) return false;
                long heard = Now(), polled = heard;
                Thread err = Reader(_p.StandardError.BaseStream, delegate(string line)
                {
                    lock (_err) { _err.AppendLine(line); if (_err.Length > 16384) _err.Remove(0, _err.Length - 8192); }
                });
                Thread output = Reader(_p.StandardOutput.BaseStream, delegate(string line)
                {
                    Interlocked.Exchange(ref heard, Now());
                    Handle(line);
                });
                while (!_p.WaitForExit(100))
                {
                    if (_cancelled) break;
                    long now = Now();
                    if (Ms(now - polled) > AsleepMs) Interlocked.Exchange(ref heard, now);
                    polled = now;
                    if (_job.Mode != VoiceJob.Live && Ms(now - Interlocked.Read(ref heard)) > SilenceMs) { Error("hung", Tr.S("распознавание не отвечает", "recognition is not responding")); break; }
                }
                if (!_p.HasExited) Kill();
                output.Join(5000);
                err.Join(5000);
                WriteLog();
                if (_cancelled) { Error("cancelled", Tr.S("отменено", "cancelled")); return false; }
                if (ErrorCode.Length > 0) return false;
                int code = _p.HasExited ? _p.ExitCode : -1;
                if (_done && code == 0) return true;
                Error("crashed", Tr.S("процесс распознавания завершился с кодом ", "the recognition process exited with code ") + "0x" + code.ToString("X8", CultureInfo.InvariantCulture));
                return false;
            }
            catch (IOException ex) { Error("io", ex.Message); return false; }
            catch (UnauthorizedAccessException ex) { Error("io", ex.Message); return false; }
            finally
            {
                Dispose();
                try { File.Delete(file); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        private bool Start(string file)
        {
            ProcessStartInfo psi = new ProcessStartInfo(_exe, SysDeck.Downloads.MdProc.Join(new string[] { VoiceWorker.Switch, file }));
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.ErrorDialog = false;
            psi.RedirectStandardInput = psi.RedirectStandardOutput = psi.RedirectStandardError = true;
            psi.WorkingDirectory = Path.GetDirectoryName(_exe);
            try
            {
                lock (_gate)
                {
                    if (_cancelled) { Error("cancelled", Tr.S("отменено", "cancelled")); return false; }
                    _kill = SysDeck.Downloads.MdProc.NewKillJob();
                    _p = Process.Start(psi);
                    SysDeck.Downloads.MdProc.AddToJob(_kill, _p);
                }
                return true;
            }
            catch (Win32Exception ex) { Error("start", ex.Message); return false; }
        }

        private static Thread Reader(Stream s, Action<string> line)
        {
            Thread t = new Thread(delegate()
            {
                try
                {
                    using (StreamReader r = new StreamReader(s, Encoding.UTF8))
                    {
                        string l;
                        while ((l = r.ReadLine()) != null) line(l);
                    }
                }
                catch (IOException) { }
                catch (ObjectDisposedException) { }
            });
            t.IsBackground = true;
            t.Start();
            return t;
        }

        // Библиотека может напечатать в stdout своё: строка не нашего вида пропускается.
        internal void Handle(string line)
        {
            if (line.Length == 0 || line[0] != '{') return;
            JVal o;
            try { o = Jsn.Parse(line); }
            catch (FormatException) { return; }
            string type = o.GetStr("type");
            if (type == "done") _done = true;
            else if (type == "error") Error(o.GetStr("code") ?? "internal", o.GetStr("message") ?? "");
            else if (type == "phrase")
            {
                JVal p = o.Get("phrase");
                if (p != null && OnPhrase != null) OnPhrase(VoiceTranscript.FromJson(p));
            }
            else if (type == "progress")
            {
                double f;
                if (OnProgress != null && double.TryParse(o.GetStr("fraction") ?? "", NumberStyles.Float, CultureInfo.InvariantCulture, out f))
                    OnProgress(o.GetStr("stage") ?? "", Math.Max(0, Math.Min(1, f)));
            }
        }

        private void Error(string code, string message)
        {
            if (ErrorCode.Length > 0) return;
            ErrorCode = code; ErrorMessage = message;
        }

        // Мягкая остановка: процесс дочитает хвост дорожек и выйдет сам.
        public void Finish()
        {
            lock (_gate)
            {
                if (_p == null) return;
                try { _p.StandardInput.WriteLine("stop"); _p.StandardInput.Flush(); }
                catch (IOException) { }
                catch (InvalidOperationException) { }
            }
        }

        public void Cancel() { _cancelled = true; }

        private void Kill()
        {
            try { if (!_p.HasExited) _p.Kill(); }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
            _p.WaitForExit(5000);
        }

        // Журнал могут кому-то отправить: имени человека (папка профиля) и компьютера в нём быть не должно.
        internal static string Clean(string text, string profile)
        {
            string s = Regex.Replace(text, @"\s*\bhostname=\S*", "");
            if (string.IsNullOrEmpty(profile)) return s;
            string any = Regex.Escape(profile).Replace(@"\\", @"[\\/]+");
            return Regex.Replace(s, any + @"(?!\w)", "%USERPROFILE%", RegexOptions.IgnoreCase);
        }

        private void WriteLog()
        {
            if (string.IsNullOrEmpty(_log)) return;
            string text;
            lock (_err) text = _err.ToString();
            if (text.Length == 0 && ErrorCode.Length == 0) return;
            try
            {
                if (File.Exists(_log) && new FileInfo(_log).Length > 1 << 20) File.Delete(_log);
                File.AppendAllText(_log, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " " + _job.Mode + " " + Clean(ErrorCode + " " + ErrorMessage + "\r\n" + text, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)), Encoding.UTF8);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_kill != IntPtr.Zero) { SysDeck.Downloads.MdProc.CloseJob(_kill); _kill = IntPtr.Zero; }
                if (_p != null) { _p.Dispose(); _p = null; }
            }
        }
    }
}
