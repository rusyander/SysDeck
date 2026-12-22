// SysDeck — «Запись разговора»: папка одного разговора — дорожки, метаданные, расшифровка и итоговый текст.
// Текст всегда строится заново из transcript.json: переименовать собеседника можно и через месяц.
// Сборка: build.bat (csc.exe из .NET Framework 4.x компилирует все src\*.cs).

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace SysDeck.Voice
{
    // Реплика: кто (идентификатор голоса), когда (секунды звука) и что.
    internal sealed class VoicePhrase
    {
        public string Voice, Text;
        public double Start, End;
    }

    internal sealed class VoiceSession
    {
        public const string MicFile = "mic.wav", SystemFile = "system.wav", MetaFile = "session.json", TranscriptFile = "transcript.json";
        public const string Recording = "recording", Recorded = "recorded", Done = "done", Failed = "failed";

        public string Dir;
        public DateTime Started;
        public double Seconds;
        public string State = Recorded, Error = "";
        public int Speakers;            // собеседников в колонках: 0 — определить самим
        public bool Room;               // у микрофона несколько человек
        public List<VoicePause> Pauses = new List<VoicePause>();
        public Dictionary<string, string> Names = new Dictionary<string, string>();

        public string MicPath { get { return Path.Combine(Dir, MicFile); } }
        public string SystemPath { get { return Path.Combine(Dir, SystemFile); } }
        public string TranscriptPath { get { return Path.Combine(Dir, TranscriptFile); } }
        public string TextPath { get { return Path.Combine(Dir, Tr.S("Разговор ", "Conversation ") + Path.GetFileName(Dir) + ".txt"); } }

        private static readonly Regex OwnText = new Regex(@"^(Разговор|Conversation) \d{4}-\d\d-\d\d \d\d-\d\d-\d\d( \(\d+\))?\.txt$", RegexOptions.IgnoreCase);

        // Имя текстового файла зависит от языка интерфейса, а язык могли сменить — найдётся любой наш. Чужой .txt
        // (заметки, положенные рядом) своим не считается: этот файл потом перезаписывается.
        public string ExistingText()
        {
            if (File.Exists(TextPath)) return TextPath;
            if (Directory.Exists(Dir))
                foreach (string f in Directory.GetFiles(Dir, "*.txt")) if (OwnText.IsMatch(Path.GetFileName(f))) return f;
            return null;
        }

        public static string NewDir(string root, DateTime now)
        {
            string name = now.ToString("yyyy-MM-dd HH-mm-ss", CultureInfo.InvariantCulture), dir = Path.Combine(root, name);
            for (int i = 2; Directory.Exists(dir); i++) dir = Path.Combine(root, name + " (" + i + ")");
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static string Num(double v) { return v.ToString("0.###", CultureInfo.InvariantCulture); }

        private static double Dbl(JVal o, string name)
        {
            double v;
            return double.TryParse(o.GetStr(name) ?? "", NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : 0;
        }

        // Через временный файл: обрыв посреди записи не оставит половину метаданных.
        internal static void WriteAtomic(string path, string text, bool bom)
        {
            string tmp = path + ".tmp";
            bool ok = false;
            try
            {
                File.WriteAllText(tmp, text, new UTF8Encoding(bom));
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
                ok = true;
            }
            finally
            {
                if (!ok)        // документ открыт в другой программе — не оставлять рядом с ним мусор
                    try { File.Delete(tmp); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
            }
        }

        private readonly object _saving = new object();     // паузу сохраняет поток записи, остальное — другие

        public void Save() { lock (_saving) Write(); }

        private void Write()
        {
            JVal o = JVal.NewObj();
            o.Set("started", JVal.NewStr(Started.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture)));
            o.Set("seconds", JVal.NewNum(Num(Seconds)));
            o.Set("state", JVal.NewStr(State));
            o.Set("error", JVal.NewStr(Error));
            o.Set("speakers", JVal.NewNum(Speakers.ToString(CultureInfo.InvariantCulture)));
            o.Set("room", JVal.NewNum(Room ? "1" : "0"));
            JVal pauses = JVal.NewArr();
            foreach (VoicePause p in Pauses)
            {
                JVal j = JVal.NewObj();
                j.Set("at", JVal.NewNum(Num(p.At)));
                j.Set("length", JVal.NewNum(Num(p.Length)));
                pauses.V.Add(j);
            }
            o.Set("pauses", pauses);
            JVal names = JVal.NewObj();
            foreach (KeyValuePair<string, string> n in Names) names.Set(n.Key, JVal.NewStr(n.Value));
            o.Set("names", names);
            WriteAtomic(Path.Combine(Dir, MetaFile), Jsn.Write(o), false);
        }

        // null — это не папка разговора. Повреждённые метаданные разговор не прячут: дорожки важнее.
        public static VoiceSession Load(string dir)
        {
            string meta = Path.Combine(dir, MetaFile);
            VoiceSession s = new VoiceSession();
            s.Dir = dir;
            bool audio = File.Exists(s.MicPath) || File.Exists(s.SystemPath);
            if (!audio && !File.Exists(meta)) return null;
            s.Started = Directory.GetCreationTime(dir);
            try
            {
                if (File.Exists(meta))
                {
                    JVal o = Jsn.Parse(File.ReadAllText(meta, Encoding.UTF8));
                    DateTime t;
                    if (DateTime.TryParseExact(o.GetStr("started") ?? "", "yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out t)) s.Started = t;
                    s.Seconds = Dbl(o, "seconds");
                    s.State = o.GetStr("state") ?? Recorded;
                    s.Error = o.GetStr("error") ?? "";
                    s.Speakers = (int)Dbl(o, "speakers");
                    s.Room = Dbl(o, "room") > 0;
                    JVal p = o.Get("pauses");
                    if (p != null && p.Kind == JKind.Arr) foreach (JVal j in p.V) s.Pauses.Add(new VoicePause(Dbl(j, "at"), Dbl(j, "length")));
                    JVal n = o.Get("names");
                    if (n != null && n.Kind == JKind.Obj) for (int i = 0; i < n.K.Count; i++) s.Names[n.K[i]] = n.V[i].Raw ?? "";
                }
            }
            catch (FormatException) { }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }     // один нечитаемый разговор остальные не прячет
            if (s.Seconds <= 0)
            {
                // Запись оборвалась: длительность — по самим дорожкам.
                try
                {
                    if (File.Exists(s.MicPath)) s.Seconds = Math.Max(s.Seconds, VoiceWav.Frames(s.MicPath) / (double)VoiceWavWriter.Rate);
                    if (File.Exists(s.SystemPath)) s.Seconds = Math.Max(s.Seconds, VoiceWav.Frames(s.SystemPath) / (double)VoiceWavWriter.Rate);
                }
                catch (IOException) { }
                catch (InvalidDataException) { }
                catch (UnauthorizedAccessException) { }
            }
            return s;
        }

        public static List<VoiceSession> List(string root)
        {
            List<VoiceSession> r = new List<VoiceSession>();
            if (!Directory.Exists(root)) return r;
            try
            {
                foreach (string d in Directory.GetDirectories(root))
                {
                    VoiceSession s = Load(d);
                    if (s != null) r.Add(s);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            r.Sort(delegate(VoiceSession a, VoiceSession b) { return b.Started.CompareTo(a.Started); });
            return r;
        }

        // Время по часам для секунды звука: паузы, случившиеся раньше, сдвигают его вперёд.
        public DateTime Clock(double at)
        {
            double t = at;
            foreach (VoicePause p in Pauses) if (p.At <= at) t += p.Length;
            return Started.AddSeconds(t);
        }

        public string NameOf(string voice)
        {
            string n;
            if (Names.TryGetValue(voice, out n) && n.Trim().Length > 0) return n.Trim();
            return DefaultName(voice);
        }

        internal static string DefaultName(string voice)
        {
            if (voice == VoiceTranscript.Me) return Tr.S("Я", "Me");
            string num = voice.Length > 1 ? voice.Substring(1) : "";
            return (voice.StartsWith("m") ? Tr.S("У микрофона ", "At the mic ") : Tr.S("Собеседник ", "Speaker ")) + num;
        }
    }

    internal static class VoiceTranscript
    {
        public const string Me = "me";
        private const double SameVoiceGap = 1.5, LongPhrase = 45;
        private const int Interjection = 3;     // столько чужих слов подряд уже разрывают реплику

        internal sealed class Said
        {
            public VoiceWord Word;
            public string Voice;
            public Said(VoiceWord w, string voice) { Word = w; Voice = voice; }
        }

        // Слова всех голосов → реплики. Короткое «ага» собеседника чужую реплику не рвёт, развёрнутый ответ — рвёт:
        // так порядок строк совпадает с ходом разговора, а рассказ не рассыпается на обрывки.
        internal static List<VoicePhrase> Phrases(List<Said> words)
        {
            List<Said> all = new List<Said>(words);
            all.Sort(delegate(Said a, Said b)
            {
                int c = a.Word.Start.CompareTo(b.Word.Start);
                return c != 0 ? c : string.CompareOrdinal(a.Voice, b.Voice);
            });
            List<VoicePhrase> result = new List<VoicePhrase>();
            Dictionary<string, VoicePhrase> open = new Dictionary<string, VoicePhrase>();
            Dictionary<string, int> foreign = new Dictionary<string, int>();
            foreach (Said s in all)
            {
                VoicePhrase p;
                bool join = open.TryGetValue(s.Voice, out p) && s.Word.Start - p.End < SameVoiceGap && foreign[s.Voice] < Interjection
                            && !(s.Word.Start - p.Start > LongPhrase && EndsSentence(p.Text));
                if (join)
                {
                    p.Text += " " + s.Word.Text;
                    p.End = Math.Max(p.End, s.Word.End);
                }
                else
                {
                    p = new VoicePhrase();
                    p.Voice = s.Voice; p.Text = s.Word.Text; p.Start = s.Word.Start; p.End = s.Word.End;
                    result.Add(p);
                    open[s.Voice] = p;
                }
                foreign[s.Voice] = 0;
                foreach (string v in new List<string>(foreign.Keys)) if (v != s.Voice) foreign[v]++;
            }
            return result;
        }

        private static bool EndsSentence(string t) { return t.Length > 0 && ".!?…".IndexOf(t[t.Length - 1]) >= 0; }

        // Номера голосов — в порядке, в котором люди заговорили.
        internal static void Renumber(List<Said> words, char prefix)
        {
            List<Said> own = words.FindAll(delegate(Said s) { return s.Voice != Me && s.Voice[0] == prefix; });
            own.Sort(delegate(Said a, Said b) { return a.Word.Start.CompareTo(b.Word.Start); });
            Dictionary<string, string> map = new Dictionary<string, string>();
            foreach (Said s in own)
            {
                string to;
                if (!map.TryGetValue(s.Voice, out to)) map[s.Voice] = to = prefix + (map.Count + 1).ToString(CultureInfo.InvariantCulture);
                s.Voice = to;
            }
        }

        internal static string Time(double seconds)
        {
            long s = (long)Math.Max(0, seconds);
            return (s / 3600).ToString("00") + ":" + (s / 60 % 60).ToString("00") + ":" + (s % 60).ToString("00");
        }

        internal static string Render(VoiceSession session, List<VoicePhrase> phrases)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append(Tr.S("Запись разговора ", "Conversation recorded ")).Append(session.Started.ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture)).Append("\r\n");
            sb.Append(Tr.S("Длительность: ", "Length: ")).Append(Time(session.Seconds)).Append("\r\n");
            List<string> order = new List<string>();
            Dictionary<string, double> spoke = new Dictionary<string, double>();
            foreach (VoicePhrase p in phrases)
            {
                string n = session.NameOf(p.Voice);
                if (!spoke.ContainsKey(n)) { spoke[n] = 0; order.Add(n); }
                spoke[n] += p.End - p.Start;
            }
            if (order.Count > 0)
            {
                sb.Append(Tr.S("Говорили: ", "Speaking time: "));
                for (int i = 0; i < order.Count; i++) sb.Append(i > 0 ? ", " : "").Append(order[i]).Append(" (").Append(Time(spoke[order[i]])).Append(')');
                sb.Append("\r\n");
            }
            sb.Append("\r\n");
            if (phrases.Count == 0) sb.Append(Tr.S("Речи не найдено.", "No speech found.")).Append("\r\n");
            foreach (VoicePhrase p in phrases)
                sb.Append('[').Append(Time(p.Start)).Append(" · ").Append(session.Clock(p.Start).ToString("HH:mm:ss", CultureInfo.InvariantCulture)).Append("] ")
                  .Append(session.NameOf(p.Voice)).Append(": ").Append(p.Text).Append("\r\n");
            return sb.ToString();
        }

        internal static void Save(string path, List<VoicePhrase> phrases)
        {
            JVal arr = JVal.NewArr();
            foreach (VoicePhrase p in phrases) arr.V.Add(ToJson(p));
            JVal o = JVal.NewObj();
            o.Set("version", JVal.NewNum("1"));
            o.Set("phrases", arr);
            VoiceSession.WriteAtomic(path, Jsn.Write(o), false);
        }

        internal static JVal ToJson(VoicePhrase p)
        {
            JVal j = JVal.NewObj();
            j.Set("voice", JVal.NewStr(p.Voice));
            j.Set("start", JVal.NewNum(p.Start.ToString("0.##", CultureInfo.InvariantCulture)));
            j.Set("end", JVal.NewNum(p.End.ToString("0.##", CultureInfo.InvariantCulture)));
            j.Set("text", JVal.NewStr(p.Text));
            return j;
        }

        internal static VoicePhrase FromJson(JVal j)
        {
            VoicePhrase p = new VoicePhrase();
            p.Voice = j.GetStr("voice") ?? Me;
            p.Text = j.GetStr("text") ?? "";
            double.TryParse(j.GetStr("start") ?? "0", NumberStyles.Float, CultureInfo.InvariantCulture, out p.Start);
            double.TryParse(j.GetStr("end") ?? "0", NumberStyles.Float, CultureInfo.InvariantCulture, out p.End);
            return p;
        }

        // null — файла нет или он не читается.
        internal static List<VoicePhrase> Load(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                JVal o = Jsn.Parse(File.ReadAllText(path, Encoding.UTF8)), a = o.Get("phrases");
                if (a == null || a.Kind != JKind.Arr) return null;
                List<VoicePhrase> r = new List<VoicePhrase>();
                foreach (JVal j in a.V) r.Add(FromJson(j));
                return r;
            }
            catch (FormatException) { return null; }
            catch (IOException) { return null; }
        }
    }
}
