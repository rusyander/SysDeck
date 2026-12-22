// SysDeck — «Запись разговора»: без наушников микрофон слышит колонки, и каждая чужая фраза пришла бы второй раз
// от «Я». Повтор отбрасывается по двум признакам: огибающая громкости повторяет колонки с задержкой звука
// в комнате, либо те же слова прозвучали в колонках в то же время.
// Сборка: build.bat (csc.exe из .NET Framework 4.x компилирует все src\*.cs).

using System;
using System.Collections.Generic;
using System.Text;

namespace SysDeck.Voice
{
    internal static class VoiceEcho
    {
        internal const int Step = 160;                  // 10 мс при 16 кГц
        internal const double FrameSeconds = 0.01, Alike = 0.75, AlikeShort = 0.85;
        private const int MinLag = -5, MaxLag = 40;     // эхо приходит позже колонок; минус — погрешность часов устройств

        // Громкость по 10 мс, сглаженная на 50 мс: реверберация комнаты размывает только мелкие детали.
        internal static float[] Envelope(float[] pcm, int offset, int count)
        {
            int n = count / Step;
            float[] raw = new float[n];
            for (int i = 0; i < n; i++)
            {
                double s = 0;
                for (int k = 0; k < Step; k++) { float v = pcm[offset + i * Step + k]; s += v * v; }
                raw[i] = (float)Math.Sqrt(s / Step);
            }
            float[] r = new float[n];
            for (int i = 0; i < n; i++)
            {
                double s = 0;
                int c = 0;
                for (int k = Math.Max(0, i - 2); k <= Math.Min(n - 1, i + 2); k++) { s += raw[k]; c++; }
                r[i] = (float)(s / c);
            }
            return r;
        }

        // Наибольшее сходство огибающих на отрезке [from, to) по всем задержкам, −1…1.
        internal static double Likeness(float[] mic, float[] system, int from, int to)
        {
            int lag;
            return Likeness(mic, system, from, to, MinLag, MaxLag, out lag);
        }

        internal static double Likeness(float[] mic, float[] system, int from, int to, int minLag, int maxLag, out int at)
        {
            at = 0;
            from = Math.Max(0, from);
            to = Math.Min(to, mic.Length);
            if (to - from < 20) return 0;               // на 0,2 с сходство случайно
            double best = 0;
            for (int lag = minLag; lag <= maxLag; lag++)
            {
                double sm = 0, ss = 0;
                int n = 0;
                for (int i = from; i < to; i++)
                {
                    int j = i - lag;
                    if (j < 0 || j >= system.Length) continue;
                    sm += mic[i]; ss += system[j]; n++;
                }
                if (n < 20) continue;
                double mm = sm / n, ms = ss / n, a = 0, b = 0, c = 0;
                if (ms < 0.0005) continue;              // колонки молчали — эху взяться неоткуда
                for (int i = from; i < to; i++)
                {
                    int j = i - lag;
                    if (j < 0 || j >= system.Length) continue;
                    double x = mic[i] - mm, y = system[j] - ms;
                    a += x * y; b += x * x; c += y * y;
                }
                if (b < 1e-12 || c < 1e-12) continue;
                double like = a / Math.Sqrt(b * c);
                if (like > best) { best = like; at = lag; }
            }
            return best;
        }

        // Отбирает из речи микрофона то, что не пришло из колонок. На реальной речи длинный отрезок ошибочно похож на чужой
        // в 0–2 случаях из ста, а «да» в 0,4 с при свободном выборе задержки — в сорока (на известной — в четырёх). Но путь колонки → микрофон за разговор
        // не меняется: задержку узнаём по длинным отрезкам, короткие сверяем только на ней. Длинное эхо ни разу
        // не встретилось (наушники) — короткое не выбрасываем вовсе: лишняя строка лучше пропавшего ответа.
        internal sealed class Filter
        {
            private const int Long = 150, Drift = 2;
            private int _lag;
            private bool _known;

            internal List<VoiceSpan> Own(List<VoiceSpan> speech, float[] mic, float[] system)
            {
                HashSet<VoiceSpan> echo = new HashSet<VoiceSpan>();
                foreach (VoiceSpan s in speech)
                {
                    int from = (int)(s.Start / FrameSeconds), to = (int)(s.End / FrameSeconds), lag;
                    if (to - from < Long || Likeness(mic, system, from, to, MinLag, MaxLag, out lag) < Alike) continue;
                    echo.Add(s);
                    _lag = lag;
                    _known = true;
                }
                return speech.FindAll(delegate(VoiceSpan s)
                {
                    int from = (int)(s.Start / FrameSeconds), to = (int)(s.End / FrameSeconds), lag;
                    if (to - from >= Long) return !echo.Contains(s);
                    return !_known || Likeness(mic, system, from, to, _lag - Drift, _lag + Drift, out lag) < AlikeShort;
                });
            }
        }

        internal static string Plain(string word)
        {
            StringBuilder sb = new StringBuilder(word.Length);
            foreach (char ch in word.ToLowerInvariant()) if (char.IsLetterOrDigit(ch)) sb.Append(ch == 'ё' ? 'е' : ch);
            return sb.ToString();
        }

        // Эхо распознаётся хуже оригинала: в длинном слове одна ошибка из четырёх букв — ещё то же слово.
        internal static bool Same(string a, string b)
        {
            if (a.Length == 0 || b.Length == 0) return false;
            if (a == b) return true;
            int longer = Math.Max(a.Length, b.Length);
            if (longer < 4) return false;
            int[] prev = new int[b.Length + 1], cur = new int[b.Length + 1];
            for (int j = 0; j <= b.Length; j++) prev[j] = j;
            for (int i = 1; i <= a.Length; i++)
            {
                cur[0] = i;
                for (int j = 1; j <= b.Length; j++)
                    cur[j] = Math.Min(Math.Min(prev[j] + 1, cur[j - 1] + 1), prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
                int[] t = prev; prev = cur; cur = t;
            }
            return prev[b.Length] <= longer / 4;
        }

        // Убирает из слов микрофона серии от трёх совпавших с колонками подряд (одно несовпавшее внутри серии — ошибка
        // распознавания). Одиночное «да» в ответ на чужое «да» остаётся: это скорее ответ, чем эхо.
        internal static List<VoiceWord> DropRepeats(List<VoiceWord> mic, List<VoiceWord> system)
        {
            const double early = 0.3, late = 1.0;
            string[] sys = new string[system.Count];
            for (int i = 0; i < sys.Length; i++) sys[i] = Plain(system[i].Text);
            bool[] hit = new bool[mic.Count];
            int lo = 0;
            for (int i = 0; i < mic.Count; i++)
            {
                string w = Plain(mic[i].Text);
                while (lo < system.Count && system[lo].Start < mic[i].Start - late) lo++;
                for (int j = lo; j < system.Count && system[j].Start <= mic[i].Start + early; j++)
                    if (Same(w, sys[j])) { hit[i] = true; break; }
            }
            bool[] drop = new bool[mic.Count];
            for (int i = 0; i < mic.Count; i++)
            {
                if (!hit[i]) continue;
                int end = i, count = 1;
                for (int k = i + 1; k < mic.Count && k - end <= 2 && mic[k].Start - mic[k - 1].End < 1.5; k++)
                    if (hit[k]) { end = k; count++; }
                if (count >= 3) for (int k = i; k <= end; k++) drop[k] = true;
                i = end;
            }
            List<VoiceWord> r = new List<VoiceWord>();
            for (int i = 0; i < mic.Count; i++) if (!drop[i]) r.Add(mic[i]);
            return r;
        }
    }
}
