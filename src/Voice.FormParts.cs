// SysDeck — «Запись разговора»: части окна — полоса громкости, полоса хода, текст разговора с цветами голосов, имена.
// Сборка: build.bat (csc.exe из .NET Framework 4.x компилирует все src\*.cs).

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Text;
using System.Windows.Forms;
using SysDeck.TvStream;

namespace SysDeck.Voice
{
    // Скруглённая полоса: громкость дорожки или ход работы. Value 0…1.
    internal sealed class VoiceBar : Control
    {
        private float _value;
        public Color Fill = Color.Green, Track = Color.LightGray;

        public VoiceBar()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            TabStop = false;
        }

        public float Value
        {
            get { return _value; }
            set
            {
                float v = Math.Max(0, Math.Min(1, value));
                if (Math.Abs(v - _value) < 0.001f) return;
                _value = v;
                Invalidate();
            }
        }

        // Пик 0…1 → доля шкалы −54…0 дБ: на линейной шкале обычная речь едва видна.
        // range — на сколько децибел тише полной громкости шкала доходит до нуля.
        internal static float Loudness(float peak, float range)
        {
            if (peak <= 0) return 0;
            return Math.Max(0, Math.Min(1, 1 + 20 * (float)Math.Log10(peak) / range));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            using (SolidBrush b = new SolidBrush(TvUi.Opaque(Parent))) e.Graphics.FillRectangle(b, ClientRectangle);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Pill(e.Graphics, Track, Width);
            if (_value > 0) Pill(e.Graphics, Fill, Math.Max(Height, (int)(Width * _value)));
        }

        private void Pill(Graphics g, Color c, int w)
        {
            int d = Height - 1;
            if (d < 2 || w < d + 1) return;
            using (GraphicsPath p = new GraphicsPath())
            using (SolidBrush b = new SolidBrush(c))
            {
                p.AddArc(0, 0, d, d, 90, 180);
                p.AddArc(w - 1 - d, 0, d, d, 270, 180);
                p.CloseFigure();
                g.FillPath(b, p);
            }
        }
    }

    // Текст разговора: время серым, имя — цветом голоса. Собирается одним RTF: построчная покраска тысяч реплик заметно медленнее.
    internal static class VoiceText
    {
        private static readonly Color[] DarkSet = { Color.FromArgb(134, 239, 172), Color.FromArgb(253, 186, 116), Color.FromArgb(216, 180, 254), Color.FromArgb(103, 232, 249), Color.FromArgb(249, 168, 212), Color.FromArgb(253, 224, 71) };
        private static readonly Color[] LightSet = { Color.FromArgb(21, 128, 61), Color.FromArgb(194, 65, 12), Color.FromArgb(126, 34, 206), Color.FromArgb(14, 116, 144), Color.FromArgb(190, 24, 93), Color.FromArgb(133, 100, 0) };

        internal static Color ColorOf(string voice, Theme t)
        {
            if (voice == VoiceTranscript.Me) return t.Accent;
            int n = 0;
            if (voice.Length > 1) int.TryParse(voice.Substring(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out n);
            Color[] set = t.Dark ? DarkSet : LightSet;
            return set[(Math.Max(1, n) - 1 + (voice[0] == 'm' ? 3 : 0)) % set.Length];
        }

        internal static void Escape(StringBuilder sb, string text)
        {
            foreach (char c in text)
            {
                if (c == '\\' || c == '{' || c == '}') sb.Append('\\').Append(c);
                else if (c == '\n') sb.Append("\\line ");
                else if (c < ' ') sb.Append(' ');
                else if (c < 128) sb.Append(c);
                else sb.Append("\\u").Append((int)(short)c).Append('?');
            }
        }

        // name(голос) — подпись; пустая подпись не выводится.
        internal static string Rtf(IList<VoicePhrase> phrases, Func<string, string> name, Theme t)
        {
            List<Color> colors = new List<Color>();
            colors.Add(t.Text);
            colors.Add(t.Subtle);
            Dictionary<string, int> of = new Dictionary<string, int>();
            StringBuilder body = new StringBuilder();
            foreach (VoicePhrase p in phrases)
            {
                int c;
                if (!of.TryGetValue(p.Voice, out c))
                {
                    colors.Add(ColorOf(p.Voice, t));
                    of[p.Voice] = c = colors.Count;
                }
                body.Append("\\cf2 ").Append(VoiceTranscript.Time(p.Start)).Append("  \\cf").Append(c).Append("\\b ");
                Escape(body, name(p.Voice));
                body.Append("\\b0\\cf1   ");
                Escape(body, p.Text);
                body.Append("\\par\n");
            }
            StringBuilder sb = new StringBuilder("{\\rtf1\\ansi\\uc1{\\fonttbl{\\f0 Segoe UI;}}{\\colortbl ;");
            foreach (Color c in colors) sb.Append("\\red").Append(c.R).Append("\\green").Append(c.G).Append("\\blue").Append(c.B).Append(';');
            return sb.Append("}\\f0\\fs21\\sa90\n").Append(body).Append('}').ToString();
        }
    }

    // Как назвать собеседников. Рядом с каждым — его реплика: по ней видно, кто это.
    internal sealed class VoiceNamesForm : Form
    {
        private readonly Dictionary<string, TextBox> _boxes = new Dictionary<string, TextBox>();

        public Dictionary<string, string> Names { get; private set; }

        public VoiceNamesForm(VoiceSession session, List<VoicePhrase> phrases, Theme t)
        {
            Text = Tr.S("Кто говорит", "Who is speaking");
            Font = new Font("Segoe UI", 9.5F);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MaximizeBox = MinimizeBox = ShowInTaskbar = false;
            Names = new Dictionary<string, string>(session.Names);

            Panel body = new Panel();
            body.Dock = DockStyle.Fill;
            body.AutoScroll = true;
            body.Tag = "surface";
            List<string> voices = Voices(phrases);
            int y = 14;
            foreach (string v in voices)
            {
                Label who = TvUi.Label(VoiceSession.DefaultName(v), 10F, FontStyle.Bold, "voice");
                who.ForeColor = VoiceText.ColorOf(v, t);
                who.Location = new Point(18, y + 4);
                TextBox b = new TextBox();
                b.SetBounds(190, y, 330, 26);
                b.MaxLength = 60;
                string n;
                b.Text = session.Names.TryGetValue(v, out n) ? n : "";
                b.AccessibleName = who.Text;
                Label said = TvUi.Label("«" + Sample(phrases, v) + "»", 9F, FontStyle.Italic, "subtle");
                said.AutoSize = false;
                said.AutoEllipsis = true;
                said.SetBounds(18, y + 32, 502, 20);
                body.Controls.Add(who);
                body.Controls.Add(b);
                body.Controls.Add(said);
                _boxes[v] = b;
                y += 66;
            }

            FlowLayoutPanel row = new FlowLayoutPanel();
            row.Dock = DockStyle.Bottom;
            row.Height = 54;
            row.FlowDirection = FlowDirection.RightToLeft;
            row.Padding = new Padding(0, 6, 8, 0);
            row.Tag = "surface";
            RoundButton ok = TvUi.Button(Tr.S("Сохранить", "Save"), true, 120), cancel = TvUi.Button(Tr.S("Отмена", "Cancel"), false, 110);
            ok.DialogResult = DialogResult.OK;
            ok.Click += delegate { Collect(); };
            cancel.DialogResult = DialogResult.Cancel;
            row.Controls.Add(cancel);
            row.Controls.Add(ok);
            Controls.Add(body);
            Controls.Add(row);
            AcceptButton = ok;
            CancelButton = cancel;
            ClientSize = new Size(540, Math.Min(y + 60, 560));
            BackColor = t.Bg;
            ForeColor = t.Text;
            TvUi.Recolor(this, t);
            foreach (Control c in body.Controls) if ((c.Tag as string) == "voice") c.ForeColor = VoiceText.ColorOf(voices[body.Controls.IndexOf(c) / 3], t);
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
        }

        private void Collect()
        {
            foreach (KeyValuePair<string, TextBox> b in _boxes)
            {
                string n = b.Value.Text.Trim();
                if (n.Length > 0) Names[b.Key] = n; else Names.Remove(b.Key);
            }
        }

        internal static List<string> Voices(List<VoicePhrase> phrases)
        {
            List<string> r = new List<string>();
            foreach (VoicePhrase p in phrases) if (!r.Contains(p.Voice)) r.Add(p.Voice);
            r.Sort(delegate(string a, string b)
            {
                int c = (a == VoiceTranscript.Me ? 0 : 1).CompareTo(b == VoiceTranscript.Me ? 0 : 1);
                if (c == 0) c = a.Length.CompareTo(b.Length);
                return c != 0 ? c : string.CompareOrdinal(a, b);
            });
            return r;
        }

        // Самая длинная из первых реплик: «да» никого не выдаёт.
        internal static string Sample(List<VoicePhrase> phrases, string voice)
        {
            string best = "";
            int seen = 0;
            foreach (VoicePhrase p in phrases)
            {
                if (p.Voice != voice) continue;
                if (p.Text.Length > best.Length) best = p.Text;
                if (++seen == 8 || best.Length > 80) break;
            }
            return best;
        }
    }
}
