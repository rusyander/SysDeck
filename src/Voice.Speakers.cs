// SysDeck — «Запись разговора»: чьи слова. Разделение голосов идёт блоками: кластеризация sherpa держит в памяти
// матрицу попарных расстояний, и трёхчасовая запись одним куском потребовала бы гигабайты. Голоса соседних блоков
// связываются по отпечаткам. Здесь только вычисления, без файлов и потоков.
// Сборка: build.bat (csc.exe из .NET Framework 4.x компилирует все src\*.cs).

using System;
using System.Collections.Generic;

namespace SysDeck.Voice
{
    internal static class VoiceSpeakers
    {
        // Самая длинная тишина в последней минуте блока — место, где его безопаснее всего разрезать.
        internal const double BlockSeconds = 900, CutWindow = 60;

        internal static float[] Normalize(float[] v)
        {
            double sum = 0;
            foreach (float x in v) sum += (double)x * x;
            double k = Math.Sqrt(sum);
            if (k < 1e-9) return v;
            for (int i = 0; i < v.Length; i++) v[i] = (float)(v[i] / k);
            return v;
        }

        internal static double Cosine(float[] a, float[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return -1;
            double dot = 0, na = 0, nb = 0;
            for (int i = 0; i < a.Length; i++) { dot += (double)a[i] * b[i]; na += (double)a[i] * a[i]; nb += (double)b[i] * b[i]; }
            return na < 1e-12 || nb < 1e-12 ? -1 : dot / Math.Sqrt(na * nb);
        }

        // Где закончить блок: середина самой длинной тишины в последние window секунд. Тишины нет — на границе.
        internal static double CutPoint(double seconds, IList<VoiceSpan> speech, double window)
        {
            double lo = Math.Max(0, seconds - window), best = seconds, bestLen = 0, prev = 0;
            for (int i = 0; i <= speech.Count; i++)
            {
                double a = Math.Max(prev, lo), b = i < speech.Count ? speech[i].Start : seconds;
                if (b - a > bestLen) { bestLen = b - a; best = (a + b) / 2; }
                if (i < speech.Count) prev = Math.Max(prev, speech[i].End);
            }
            return best;
        }

        // Самые длинные куски голоса, где не говорит никто другой, — на них отпечаток чище всего.
        internal static List<VoiceSpan> CleanParts(IList<VoiceTurn> turns, int speaker, double enough)
        {
            List<VoiceSpan> own = new List<VoiceSpan>();
            foreach (VoiceTurn t in turns)
            {
                if (t.Speaker != speaker) continue;
                List<VoiceSpan> left = new List<VoiceSpan>();
                left.Add(new VoiceSpan(t.Start, t.End));
                foreach (VoiceTurn o in turns)
                {
                    if (o.Speaker == speaker) continue;
                    List<VoiceSpan> next = new List<VoiceSpan>();
                    foreach (VoiceSpan s in left)
                    {
                        if (o.End <= s.Start || o.Start >= s.End) { next.Add(s); continue; }
                        if (o.Start > s.Start) next.Add(new VoiceSpan(s.Start, o.Start));
                        if (o.End < s.End) next.Add(new VoiceSpan(o.End, s.End));
                    }
                    left = next;
                }
                foreach (VoiceSpan s in left) if (s.Length >= 0.3) own.Add(s);
            }
            own.Sort(delegate(VoiceSpan a, VoiceSpan b) { return b.Length.CompareTo(a.Length); });
            List<VoiceSpan> result = new List<VoiceSpan>();
            double sum = 0;
            foreach (VoiceSpan s in own)
            {
                if (sum >= enough) break;
                result.Add(s);
                sum += s.Length;
            }
            return result;
        }

        // Голос, известный по прошлым блокам: сумма отпечатков, взвешенная длительностью речи.
        internal sealed class Known
        {
            public readonly int Id;
            public float[] Print;
            public double Seconds;
            public Known(int id) { Id = id; }

            public void Add(float[] print, double seconds)
            {
                if (print == null) return;
                if (Print == null) Print = new float[print.Length];
                float w = (float)Math.Min(seconds, 60);
                for (int i = 0; i < Print.Length; i++) Print[i] += print[i] * w;
                Seconds += seconds;
            }
        }

        internal sealed class BlockVoice
        {
            public int Local;           // номер в блоке
            public float[] Print;       // null — слишком мало чистой речи
            public double Seconds;
        }

        // Связывает голоса блока с известными: берётся самая похожая пара, затем следующая из оставшихся.
        // Два голоса одного блока одним человеком не становятся: внутри блока их уже различила кластеризация.
        // limit > 0 — человек сказал, сколько собеседников: сверх этого новых голосов не заводим.
        internal static Dictionary<int, int> Link(IList<BlockVoice> block, List<Known> known, double threshold, int limit)
        {
            Dictionary<int, int> map = new Dictionary<int, int>();
            HashSet<int> used = new HashSet<int>();
            while (true)
            {
                double best = double.MinValue;
                BlockVoice bv = null;
                Known kv = null;
                foreach (BlockVoice v in block)
                {
                    if (map.ContainsKey(v.Local) || v.Print == null) continue;
                    foreach (Known k in known)
                    {
                        if (used.Contains(k.Id) || k.Print == null) continue;
                        double c = Cosine(v.Print, k.Print);
                        if (c > best) { best = c; bv = v; kv = k; }
                    }
                }
                bool full = limit > 0 && known.Count >= limit;
                if (bv == null || (best < threshold && !full)) break;
                map[bv.Local] = kv.Id;
                used.Add(kv.Id);
                kv.Add(bv.Print, bv.Seconds);
            }
            List<BlockVoice> rest = new List<BlockVoice>();
            foreach (BlockVoice v in block) if (!map.ContainsKey(v.Local)) rest.Add(v);
            rest.Sort(delegate(BlockVoice a, BlockVoice b) { return b.Seconds.CompareTo(a.Seconds); });
            foreach (BlockVoice v in rest)
            {
                // Обрывок без отпечатка новым собеседником не считается, если есть к кому его отнести.
                Known near = null;
                if (known.Count > 0 && (v.Print == null || (limit > 0 && known.Count >= limit))) near = Nearest(v, known);
                if (near == null)
                {
                    near = new Known(known.Count + 1);
                    known.Add(near);
                    near.Add(v.Print, v.Seconds);
                }
                map[v.Local] = near.Id;
            }
            return map;
        }

        private static Known Nearest(BlockVoice v, List<Known> known)
        {
            Known best = null;
            double bestScore = double.MinValue;
            foreach (Known k in known)
            {
                double c = v.Print != null && k.Print != null ? Cosine(v.Print, k.Print) : -2 + k.Seconds * 1e-9;
                if (c > bestScore) { bestScore = c; best = k; }
            }
            return best;
        }

        // Голос слова: отрезок, который накрывает его больше всего; мимо всех — ближайший по времени.
        // Людей указано меньше, чем нашлось голосов: остаются те, кто говорил дольше, чужие слова отойдут ближайшему из них.
        internal static List<VoiceTurn> Longest(List<VoiceTurn> turns, int people)
        {
            Dictionary<int, double> said = new Dictionary<int, double>();
            foreach (VoiceTurn t in turns)
            {
                double s;
                said.TryGetValue(t.Speaker, out s);
                said[t.Speaker] = s + t.Length;
            }
            if (people <= 0 || said.Count <= people) return turns;
            List<int> order = new List<int>(said.Keys);
            order.Sort(delegate(int a, int b) { int c = said[b].CompareTo(said[a]); return c != 0 ? c : a.CompareTo(b); });
            order.RemoveRange(people, order.Count - people);
            return turns.FindAll(delegate(VoiceTurn t) { return order.Contains(t.Speaker); });
        }

        internal static int SpeakerOf(VoiceWord w, IList<VoiceTurn> turns)
        {
            int best = 0;
            double bestOver = 0, bestLen = double.MaxValue, near = double.MaxValue;
            int nearest = 0;
            foreach (VoiceTurn t in turns)
            {
                double over = Math.Min(w.End, t.End) - Math.Max(w.Start, t.Start);
                if (over > bestOver + 1e-6 || (over > 0 && Math.Abs(over - bestOver) <= 1e-6 && t.Length < bestLen))
                {
                    // При равном накрытии прав более короткий отрезок: он лёг поверх чужой длинной реплики.
                    bestOver = over; bestLen = t.Length; best = t.Speaker;
                }
                double mid = (w.Start + w.End) / 2, d = mid < t.Start ? t.Start - mid : mid > t.End ? mid - t.End : 0;
                if (d < near) { near = d; nearest = t.Speaker; }
            }
            return bestOver > 0 ? best : nearest;
        }
    }
}
