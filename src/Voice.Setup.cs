// SysDeck — «Запись разговора»: установка движка речи и моделей одной кнопкой.
// Всё качается по закреплённым адресам, сверяется с закреплённым SHA-256 и продолжается с места обрыва.
// «Готово» говорится только после того, как установленное само расшифровало образец.
// Сборка: build.bat (csc.exe из .NET Framework 4.x компилирует все src\*.cs).

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using SysDeck.Downloads;
using SysDeck.TvStream;

namespace SysDeck.Voice
{
    internal sealed class VoiceSetupException : Exception
    {
        public VoiceSetupException(string message) : base(message) { }
    }

    internal sealed class VoiceSetup
    {
        private const string Marker = "installed.json";
        private const long Spare = 100L << 20, MaxUnpacked = 600L << 20;
        internal static int[] RetryMs = { 1000, 3000, 8000 };

        private readonly string _dir;
        private readonly VoicePart[] _parts;
        private readonly Func<Func<bool>, string> _check;
        private readonly object _gate = new object();
        private HttpWebRequest _live;
        private volatile bool _cancel;
        private long _doneBytes;

        // Что качается сейчас, байт готово, байт всего. Пустое название — идёт проверка образцом.
        public Action<string, long, long> OnProgress;
        // Почему установленной видеокартой не пользуемся; пишется в отметку об установке. Заполняет проверка.
        public string GpuOff = "";
        internal Func<string, long> FreeSpace = VoiceRecorder.FreeBytes;

        // check(отменено?) — проверка установленного делом: null — работает, иначе причина.
        public VoiceSetup(string dir, VoicePart[] parts, Func<Func<bool>, string> check)
        {
            _dir = dir; _parts = parts; _check = check;
        }

        public static long TotalBytes(VoicePart[] parts)
        {
            long n = 0;
            foreach (VoicePart p in parts) n += p.Size;
            return n;
        }

        // Отпечаток комплекта: сменилась любая модель — прежняя установка больше не годится.
        private static string Id(VoicePart[] parts)
        {
            StringBuilder sb = new StringBuilder();
            foreach (VoicePart p in parts) sb.Append(p.File).Append('=').Append(p.Sha).Append(';');
            return VoiceHash.Of(new MemoryStream(Encoding.UTF8.GetBytes(sb.ToString())));
        }

        private static List<string> Files(VoicePart p)
        {
            List<string> r = new List<string>();
            if (p.Inner.Length == 0) r.Add(p.File);
            foreach (VoicePart.InnerFile f in p.Inner) r.Add(f.File);
            return r;
        }

        // Быстрая проверка для окна: отметка об удачной установке и все файлы на месте.
        public static bool Installed(string dir, VoicePart[] parts)
        {
            try
            {
                string m = Path.Combine(dir, Marker);
                if (!File.Exists(m) || Jsn.Parse(File.ReadAllText(m, Encoding.UTF8)).GetStr("id") != Id(parts)) return false;
                foreach (VoicePart p in parts)
                    foreach (string f in Files(p))
                    {
                        FileInfo i = new FileInfo(Path.Combine(dir, f));
                        if (!i.Exists || p.Inner.Length == 0 && i.Length != p.FinalSize) return false;
                    }
                return true;
            }
            catch (FormatException) { return false; }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        public static string ReadGpuOff(string dir)
        {
            try { return Jsn.Parse(File.ReadAllText(Path.Combine(dir, Marker), Encoding.UTF8)).GetStr("gpuOff") ?? ""; }
            catch (FormatException) { return ""; }
            catch (IOException) { return ""; }
            catch (UnauthorizedAccessException) { return ""; }
        }

        // Удаляются только файлы комплекта: в папке лежит ещё журнал и настройки.
        public static void Remove(string dir, VoicePart[] parts)
        {
            File.Delete(Path.Combine(dir, Marker));
            foreach (VoicePart p in parts)
            {
                List<string> all = Files(p);
                all.Add(p.File);
                all.Add(p.File + ".part");
                foreach (string f in all) if (File.Exists(Path.Combine(dir, f))) File.Delete(Path.Combine(dir, f));
            }
        }

        public void Cancel()
        {
            _cancel = true;
            lock (_gate) if (_live != null) _live.Abort();      // иначе чтение ждало бы своего тайм-аута
        }

        private void ThrowIfCancelled() { if (_cancel) throw new OperationCanceledException(); }

        // Блокирует. Бросает VoiceSetupException с причиной для человека или OperationCanceledException.
        public void Run()
        {
            try { Install(); }
            catch (UnauthorizedAccessException ex) { throw new VoiceSetupException(ex.Message); }
            catch (IOException ex)
            {
                ThrowIfCancelled();
                throw new VoiceSetupException(ex.Message);
            }
        }

        private void Install()
        {
            Directory.CreateDirectory(_dir);
            string marker = Path.Combine(_dir, Marker);
            File.Delete(marker);
            List<VoicePart> left = new List<VoicePart>();
            long total = TotalBytes(_parts), need = 0;
            foreach (VoicePart p in _parts)
            {
                ThrowIfCancelled();
                if (Good(p)) { _doneBytes += p.Size; continue; }
                left.Add(p);
                need += p.Size - PartBytes(p) + p.Unpacked;
            }
            long free = FreeSpace(_dir);
            if (need > 0 && free >= 0 && free < need + Spare)
                throw new VoiceSetupException(string.Format(Tr.S("На диске {0} мало места: нужно {1} МБ, свободно {2} МБ.", "Not enough space on {0}: {1} MB needed, {2} MB free."),
                    Path.GetPathRoot(_dir), (need + Spare) >> 20, free >> 20));
            foreach (VoicePart p in left)
            {
                Fetch(p, total);
                if (p.Inner.Length > 0) Unpack(p);
                _doneBytes += p.Size;
            }
            ThrowIfCancelled();
            Report("", 0, total);
            string bad = _check(delegate { return _cancel; });
            ThrowIfCancelled();
            if (bad != null) throw new VoiceSetupException(Tr.S("Всё скачано, но проверка на образце не прошла: ", "Everything is downloaded, but the check on a sample failed: ") + bad);
            JVal o = JVal.NewObj();
            o.Set("id", JVal.NewStr(Id(_parts)));
            o.Set("gpuOff", JVal.NewStr(GpuOff));
            o.Set("at", JVal.NewStr(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)));
            VoiceSession.WriteAtomic(marker, Jsn.Write(o), false);
        }

        private void Report(string title, long got, long total) { if (OnProgress != null) OnProgress(title, Math.Min(total, _doneBytes + got), total); }

        private string Full(string file) { return Path.Combine(_dir, file); }

        private bool Good(VoicePart p)
        {
            if (p.Inner.Length == 0)
            {
                FileInfo i = new FileInfo(Full(p.File));
                return i.Exists && i.Length == p.FinalSize && VoiceHash.OfFile(i.FullName) == p.FinalSha;
            }
            foreach (VoicePart.InnerFile f in p.Inner)
                if (!File.Exists(Full(f.File)) || VoiceHash.OfFile(Full(f.File)) != f.Sha) return false;
            return true;
        }

        private long PartBytes(VoicePart p)
        {
            FileInfo i = new FileInfo(Full(p.File) + ".part");
            return i.Exists ? Math.Min(i.Length, p.Size) : 0;
        }

        private void Unpack(VoicePart p)
        {
            Dictionary<string, string> wanted = new Dictionary<string, string>();
            foreach (VoicePart.InnerFile f in p.Inner)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Full(f.File)));
                wanted[f.Entry] = Full(f.File);
            }
            string error;
            using (FileStream zip = new FileStream(Full(p.File), FileMode.Open, FileAccess.Read, FileShare.Read))
                if (!TvZip.Extract(zip, wanted, MaxUnpacked, delegate { return _cancel; }, delegate(string name, string entry) { return name == entry; }, out error))
                {
                    ThrowIfCancelled();
                    throw new VoiceSetupException(p.Title + ": " + error);
                }
            if (!Good(p)) throw new VoiceSetupException(p.Title + ": " + Tr.S("содержимое архива не то, что ожидалось.", "the archive content is not what was expected."));
            File.Delete(Full(p.File));
        }

        private void Fetch(VoicePart p, long total)
        {
            string file = Full(p.File), part = file + ".part";
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            bool again = false;
            int failed = 0;
            while (true)
            {
                ThrowIfCancelled();
                long before = PartBytes(p);
                Report(p.Title, before, total);
                if (new FileInfo(part).Exists && new FileInfo(part).Length >= p.Size)
                {
                    if (new FileInfo(part).Length == p.Size && VoiceHash.OfFile(part) == p.Sha)
                    {
                        if (p.Tail != null)
                            using (FileStream o = new FileStream(part, FileMode.Append, FileAccess.Write, FileShare.Read)) o.Write(p.Tail, 0, p.Tail.Length);
                        File.Delete(file);
                        File.Move(part, file);
                        return;
                    }
                    // Битое не продолжают: один раз заново с нуля, потом — честная ошибка.
                    File.Delete(part);
                    if (again) throw new VoiceSetupException(p.Title + ": " + Tr.S("скачанный файл не совпал с контрольной суммой. Файл удалён, попробуйте позже.", "the downloaded file does not match its checksum. It was deleted, try again later."));
                    again = true;
                    continue;
                }
                string error = null;
                try { Pull(p, part, before, total); continue; }
                catch (WebException ex) { error = Reason(ex); }
                catch (IOException ex)
                {
                    if (!(ex.InnerException is System.Net.Sockets.SocketException) && FreeSpace(_dir) < 1 << 20) throw;
                    error = ex.Message;
                }
                ThrowIfCancelled();
                if (PartBytes(p) > before) failed = 0;      // дело движется — обрывы не считаются
                if (failed >= RetryMs.Length)
                    throw new VoiceSetupException(p.Title + ": " + error + " " + Tr.S("Скачанное сохранено — следующая попытка продолжит с этого места.", "What was downloaded is kept — the next attempt resumes from here."));
                for (int left = RetryMs[failed++]; left > 0 && !_cancel; left -= 100) Thread.Sleep(Math.Min(100, left));
            }
        }

        private static string Reason(WebException ex)
        {
            HttpWebResponse r = ex.Response as HttpWebResponse;
            if (r == null) return Tr.S("нет связи с сервером", "no connection to the server") + " (" + ex.Message.TrimEnd('.') + ").";
            using (r) return Tr.S("сервер ответил ошибкой ", "the server answered with error ") + (int)r.StatusCode + ".";
        }

        // Дочитывает файл в .part. Выход без исключения — сервер отдал всё, что обещал; полноту проверяет Fetch.
        private void Pull(VoicePart p, string part, long from, long total)
        {
            using (HttpWebResponse resp = Open(p, from))
            {
                long start, end, whole;
                bool append = resp.StatusCode == HttpStatusCode.PartialContent && DlHttp.TryParseContentRange(resp.Headers["Content-Range"], out start, out end, out whole) && start == from;
                if (!append && resp.StatusCode == HttpStatusCode.PartialContent) throw new WebException(Tr.S("сервер прислал не тот кусок файла", "the server sent a wrong part of the file"));
                using (Stream s = resp.GetResponseStream())
                using (FileStream o = new FileStream(part, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.Read))
                {
                    byte[] buf = new byte[1 << 17];
                    long got = append ? from : 0;
                    int n;
                    while ((n = s.Read(buf, 0, buf.Length)) > 0)
                    {
                        ThrowIfCancelled();
                        o.Write(buf, 0, n);
                        got += n;
                        if (got > p.Size) break;        // файл не наш: Fetch увидит лишнее и отвергнет
                        Report(p.Title, got, total);
                    }
                    if (got < p.Size) throw new WebException(Tr.S("соединение оборвалось", "the connection was cut off"));
                }
            }
        }

        // Перенаправления разбираются здесь: .NET молча увёл бы с https на http.
        private HttpWebResponse Open(VoicePart p, long from)
        {
            DlHttp.Init();
            string url = p.Url;
            for (int hop = 0; hop <= DlHttp.MaxRedirects; hop++)
            {
                HttpWebRequest r = (HttpWebRequest)WebRequest.Create(url);
                r.UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64)";
                r.AllowAutoRedirect = false;
                r.Timeout = r.ReadWriteTimeout = 30000;
                if (from > 0) r.AddRange(from);
                lock (_gate) _live = r;
                ThrowIfCancelled();
                HttpWebResponse resp = (HttpWebResponse)r.GetResponse();
                int code = (int)resp.StatusCode;
                if (code < 300) return resp;
                string to = resp.Headers["Location"];
                resp.Close();
                if (string.IsNullOrEmpty(to)) throw new WebException("HTTP " + code);
                Uri target;
                if (!Uri.TryCreate(new Uri(url), to, out target)) throw new VoiceSetupException(p.Title + ": " + Tr.S("сервер перенаправил на неверный адрес", "the server redirected to an invalid address"));
                string next = target.AbsoluteUri;
                DlFailure bad = DlHttp.CheckRedirect(url, next, false);
                if (bad != null) throw new VoiceSetupException(p.Title + ": " + bad.Message);
                url = next;
            }
            throw new WebException(Tr.S("слишком много перенаправлений", "too many redirects"));
        }
    }
}
