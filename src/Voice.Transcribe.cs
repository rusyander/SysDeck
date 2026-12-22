// SysDeck — «Запись разговора»: из двух дорожек — реплики по голосам. Идёт блоками до 15 минут, разрезанными по
// тишине: память не растёт с длиной разговора. Сам движок — за IVoiceEngine, поэтому порядок шагов проверяется
// тестами без моделей.
// Сборка: build.bat (csc.exe из .NET Framework 4.x компилирует все src\*.cs).

using System;
using System.Collections.Generic;
using System.IO;

namespace SysDeck.Voice
{
    internal sealed class VoiceTranscriber
    {
        internal const int Rate = VoiceWavWriter.Rate;
        // Модель обучена на отрезках до 25 с; длиннее — точность падает.
        internal const double ChunkSeconds = 20, ChunkGap = 1.0, Pad = 0.15;
        private const double DiarizeWeight = 1.0, RecognizeWeight = 0.6;

        private readonly IVoiceEngine _e;
        private readonly double _linkThreshold;
        private readonly Action<string, double> _report;
        private double _done, _total;

        // report(этап, доля 0…1); этапы: voices, text.
        public VoiceTranscriber(IVoiceEngine engine, double linkThreshold, Action<string, double> report)
        {
            _e = engine;
            _linkThreshold = linkThreshold;
            _report = report ?? delegate { };
        }

        private sealed class TrackJob
        {
            public string Path;
            public char Prefix;             // s — колонки, m — микрофон на несколько человек
            public int Speakers;            // 0 — сколько найдётся, 1 — разделять не нужно
            public string Single;           // голос, когда он один
            public float[] SystemEnvelope;  // только для микрофона: по ней узнаётся эхо
            public long Frames;
            public float Gain;              // тихая дорожка поднимается до обычной громкости речи
            public bool Splits { get { return Speakers != 1; } }
            public double Weight { get { return Frames / (double)Rate * (Splits ? DiarizeWeight + RecognizeWeight : RecognizeWeight); } }
        }

        public List<VoicePhrase> Run(VoiceSession s)
        {
            List<TrackJob> jobs = new List<TrackJob>();
            TrackJob sys = null, mic = null;
            if (File.Exists(s.SystemPath))
            {
                sys = new TrackJob();
                sys.Path = s.SystemPath; sys.Prefix = 's'; sys.Speakers = s.Speakers; sys.Single = "s1";
                jobs.Add(sys);
            }
            if (File.Exists(s.MicPath))
            {
                mic = new TrackJob();
                mic.Path = s.MicPath; mic.Prefix = 'm'; mic.Speakers = s.Room ? 0 : 1; mic.Single = VoiceTranscript.Me;
                jobs.Add(mic);
            }
            foreach (TrackJob j in jobs)
            {
                j.Frames = VoiceWav.Frames(j.Path);
                j.Gain = VoiceLevel.Of(j.Path, j == mic ? VoiceLevel.MostMic : VoiceLevel.MostSystem);
                _total += j.Weight;
            }

            List<VoiceTranscript.Said> system = new List<VoiceTranscript.Said>(), own = new List<VoiceTranscript.Said>();
            List<float> envelope = mic != null ? new List<float>() : null;
            if (sys != null) system = Track(sys, envelope);
            if (mic != null)
            {
                if (envelope.Count > 0) mic.SystemEnvelope = envelope.ToArray();
                own = Track(mic, null);
                if (system.Count > 0) own = WithoutEcho(own, system);
            }
            List<VoiceTranscript.Said> all = new List<VoiceTranscript.Said>(system);
            all.AddRange(own);
            VoiceTranscript.Renumber(all, 's');
            VoiceTranscript.Renumber(all, 'm');
            return VoiceTranscript.Phrases(all);
        }

        private static List<VoiceTranscript.Said> WithoutEcho(List<VoiceTranscript.Said> own, List<VoiceTranscript.Said> system)
        {
            Comparison<VoiceTranscript.Said> byTime = delegate(VoiceTranscript.Said a, VoiceTranscript.Said b) { return a.Word.Start.CompareTo(b.Word.Start); };
            own.Sort(byTime);
            system.Sort(byTime);
            List<VoiceWord> mine = own.ConvertAll<VoiceWord>(delegate(VoiceTranscript.Said x) { return x.Word; });
            HashSet<VoiceWord> keep = new HashSet<VoiceWord>(VoiceEcho.DropRepeats(mine, system.ConvertAll<VoiceWord>(delegate(VoiceTranscript.Said x) { return x.Word; })));
            return own.FindAll(delegate(VoiceTranscript.Said x) { return keep.Contains(x.Word); });
        }

        private void Report(string stage, double add) { _report(stage, _total > 0 ? Math.Min(1, (_done + add) / _total) : 0); }

        private List<VoiceTranscript.Said> Track(TrackJob job, List<float> envelope)
        {
            List<VoiceTranscript.Said> words = new List<VoiceTranscript.Said>();
            List<VoiceSpeakers.Known> known = new List<VoiceSpeakers.Known>();
            VoiceEcho.Filter echo = new VoiceEcho.Filter();
            List<VoiceTurn> whole = job.Splits ? WholeTrack(job) : null;
            long from = 0;
            while (from < job.Frames)
            {
                int count = (int)Math.Min((long)(VoiceSpeakers.BlockSeconds * Rate), job.Frames - from);
                float[] pcm = VoiceLevel.Raise(VoiceWav.Read(job.Path, from, count), job.Gain);
                count = pcm.Length;
                if (count == 0) break;
                List<VoiceSpan> speech = _e.FindSpeech(pcm, 0, count, ChunkSeconds);
                if (from + count < job.Frames)
                {
                    double cut = VoiceSpeakers.CutPoint(count / (double)Rate, speech, VoiceSpeakers.CutWindow);
                    // Кратно 10 мс: огибающая колонок копится по блокам, и дробный остаток сдвигал бы её.
                    count = Math.Max(Rate, (int)(cut * Rate) / VoiceEcho.Step * VoiceEcho.Step);
                    speech = Until(speech, count / (double)Rate);
                }
                if (envelope != null) envelope.AddRange(VoiceEcho.Envelope(pcm, 0, count));
                if (job.SystemEnvelope != null) speech = WithoutEcho(echo, speech, pcm, count, job.SystemEnvelope, from);
                Block(job, pcm, count, from / (double)Rate, speech, whole, known, words);
                from += count;
            }
            return words;
        }

        // Голоса всей дорожки сразу. null — движок так не умеет, тогда они делятся блоками и сводятся по отпечаткам.
        private List<VoiceTurn> WholeTrack(TrackJob job)
        {
            IVoiceTracker t = _e.Tracker();
            if (t == null) return null;
            for (long at = 0; at < job.Frames; )
            {
                float[] pcm = VoiceLevel.Raise(VoiceWav.Read(job.Path, at, 60 * Rate), job.Gain);
                if (pcm.Length == 0) break;
                t.Accept(pcm, 0, pcm.Length);
                at += pcm.Length;
                Report("voices", at / (double)Rate * DiarizeWeight);
            }
            _done += job.Frames / (double)Rate * DiarizeWeight;
            return VoiceSpeakers.Longest(t.Finish(), job.Speakers);
        }

        // Реплики рядом с блоком: слово сверяется с десятками отрезков, а не со всем разговором.
        private static List<VoiceTurn> Near(List<VoiceTurn> whole, double from, double to)
        {
            List<VoiceTurn> r = whole.FindAll(delegate(VoiceTurn t) { return t.End > from - 10 && t.Start < to + 10; });
            return r.Count > 0 ? r : whole;
        }

        private static List<VoiceSpan> Until(List<VoiceSpan> speech, double end)
        {
            List<VoiceSpan> r = new List<VoiceSpan>();
            foreach (VoiceSpan s in speech)
                if (s.Start < end) r.Add(new VoiceSpan(s.Start, Math.Min(s.End, end)));
            return r;
        }

        private static List<VoiceSpan> WithoutEcho(VoiceEcho.Filter echo, List<VoiceSpan> speech, float[] pcm, int count, float[] system, long from)
        {
            float[] mic = VoiceEcho.Envelope(pcm, 0, count);
            int shift = (int)(from / VoiceEcho.Step);
            float[] sys = new float[mic.Length];
            for (int i = 0; i < sys.Length && shift + i < system.Length; i++) sys[i] = system[shift + i];
            return echo.Own(speech, mic, sys);
        }

        private void Block(TrackJob job, float[] pcm, int count, double at, List<VoiceSpan> speech, List<VoiceTurn> whole, List<VoiceSpeakers.Known> known, List<VoiceTranscript.Said> words)
        {
            double seconds = count / (double)Rate;
            List<VoiceTurn> turns = null;
            Dictionary<int, int> map = null;
            if (job.Splits && whole == null)
            {
                if (speech.Count > 0)
                {
                    turns = _e.Diarize(pcm, 0, count, job.Speakers, delegate(double f) { Report("voices", f * seconds * DiarizeWeight); });
                    map = VoiceSpeakers.Link(Voices(pcm, turns), known, _linkThreshold, job.Speakers);
                }
                _done += seconds * DiarizeWeight;
            }
            List<VoiceSpan> chunks = Chunks(speech, seconds);
            for (int i = 0; i < chunks.Count; i++)
            {
                VoiceSpan c = chunks[i];
                List<VoiceTurn> near = whole == null ? null : Near(whole, at + c.Start, at + c.End);
                int a = (int)(c.Start * Rate), n = Math.Min(count, (int)(c.End * Rate)) - a;
                List<VoiceTranscript.Said> chunk = new List<VoiceTranscript.Said>();
                foreach (VoiceWord w in _e.Recognize(pcm, a, n))
                {
                    w.Start += c.Start; w.End += c.Start;
                    string voice = job.Single;
                    if (turns != null && turns.Count > 0) voice = job.Prefix + map[VoiceSpeakers.SpeakerOf(w, turns)].ToString();
                    else if (job.Splits) voice = job.Prefix + "1";
                    w.Start += at; w.End += at;
                    if (near != null && near.Count > 0) voice = job.Prefix + (VoiceSpeakers.SpeakerOf(w, near) + 1).ToString();
                    chunk.Add(new VoiceTranscript.Said(w, voice));
                }
                SmoothIslands(chunk);
                words.AddRange(chunk);
                Report("text", (i + 1.0) / chunks.Count * seconds * RecognizeWeight);
            }
            _done += seconds * RecognizeWeight;
        }

        private List<VoiceSpeakers.BlockVoice> Voices(float[] pcm, List<VoiceTurn> turns)
        {
            List<VoiceSpeakers.BlockVoice> r = new List<VoiceSpeakers.BlockVoice>();
            Dictionary<int, VoiceSpeakers.BlockVoice> by = new Dictionary<int, VoiceSpeakers.BlockVoice>();
            foreach (VoiceTurn t in turns)
            {
                VoiceSpeakers.BlockVoice v;
                if (!by.TryGetValue(t.Speaker, out v))
                {
                    v = new VoiceSpeakers.BlockVoice();
                    v.Local = t.Speaker;
                    by[t.Speaker] = v;
                    r.Add(v);
                }
                v.Seconds += t.Length;
            }
            foreach (VoiceSpeakers.BlockVoice v in r)
            {
                List<VoiceSpan> parts = VoiceSpeakers.CleanParts(turns, v.Local, 30);
                double sum = 0;
                foreach (VoiceSpan p in parts) sum += p.Length;
                v.Print = sum >= 1.0 ? _e.Embed(pcm, parts) : null;     // на обрывке короче секунды отпечаток случаен
            }
            return r;
        }

        // Соседние отрезки речи склеиваются до 20 с: модели нужен контекст, одиночные слова она узнаёт хуже.
        internal static List<VoiceSpan> Chunks(IList<VoiceSpan> speech, double seconds)
        {
            List<VoiceSpan> r = new List<VoiceSpan>();
            for (int i = 0; i < speech.Count; i++)
            {
                double start = speech[i].Start, end = speech[i].End;
                while (i + 1 < speech.Count && speech[i + 1].Start - end <= ChunkGap && speech[i + 1].End - start <= ChunkSeconds) end = speech[++i].End;
                // Запас по краям не заходит дальше середины паузы: иначе слово на стыке распозналось бы дважды.
                double left = r.Count > 0 ? Math.Max(start - Pad, (r[r.Count - 1].End + start) / 2) : start - Pad;
                double right = i + 1 < speech.Count ? Math.Min(end + Pad, (end + speech[i + 1].Start) / 2) : end + Pad;
                r.Add(new VoiceSpan(Math.Max(0, Math.Min(left, start)), Math.Min(seconds, Math.Max(right, end))));
            }
            return r;
        }

        // Одно короткое слово другого голоса вплотную между словами одного человека — дрожание границы, а не реплика.
        internal static void SmoothIslands(List<VoiceTranscript.Said> w)
        {
            for (int i = 1; i + 1 < w.Count; i++)
                if (w[i].Voice != w[i - 1].Voice && w[i - 1].Voice == w[i + 1].Voice && w[i].Word.End - w[i].Word.Start < 0.35
                    && w[i].Word.Start - w[i - 1].Word.End < 0.15 && w[i + 1].Word.Start - w[i].Word.End < 0.15)
                    w[i].Voice = w[i - 1].Voice;
        }
    }
}
