// SysDeck — тесты окна «Запись разговора»: настоящее окно в своём STA-потоке, прозрачное и вне панели задач.
// Сборка: tests\run-tests.bat voice

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using SysDeck.Voice;

namespace SysDeck.Tests
{
    internal static class VoiceFormTests
    {
        public static void Run(string tmp)
        {
            Order();
            Exception fell = null;
            List<string> errors = new List<string>();
            Thread t = new Thread(delegate()
            {
                // Без обработчика исключение в окне показало бы диалог, и прогон бы встал.
                ThreadExceptionEventHandler seen = delegate(object o, ThreadExceptionEventArgs e) { errors.Add(e.Exception.ToString()); };
                Application.ThreadException += seen;
                try { Main(); Window(tmp); }
                catch (Exception ex) { fell = ex; }
                finally { Application.ThreadException -= seen; }
            });
            t.SetApartmentState(ApartmentState.STA);
            t.IsBackground = true;
            t.Start();
            T.Check("voice window: the scenario finishes", t.Join(60000));
            T.Check("voice window: the scenario does not fall", fell == null, fell == null ? "" : fell.ToString());
            T.Check("voice window: no exceptions inside the window", errors.Count == 0, errors.Count == 0 ? "" : errors[0]);
        }

        private static void Order()
        {
            List<VoicePhrase> r = new List<VoicePhrase>();
            foreach (double at in new double[] { 11, 4, 20, 4, 15 })
            {
                VoicePhrase p = new VoicePhrase();
                p.Start = at;
                p.Text = r.Count.ToString();
                VoiceHost.InOrder(r, p);
            }
            T.Eq("voice live: phrases of both tracks stand in time order", "4/1 4/3 11/0 15/4 20/2",
                string.Join(" ", r.ConvertAll<string>(delegate(VoicePhrase p) { return p.Start + "/" + p.Text; }).ToArray()));
        }

        private static TC Get<TC>(object o, string field)
        {
            return (TC)o.GetType().GetField(field, BindingFlags.NonPublic | BindingFlags.Instance).GetValue(o);
        }

        private static void Pump(int ms)
        {
            Stopwatch w = Stopwatch.StartNew();
            while (w.ElapsedMilliseconds < ms) { Application.DoEvents(); Thread.Sleep(10); }
        }

        private static bool PumpUntil(Func<bool> done)
        {
            Stopwatch w = Stopwatch.StartNew();
            while (!done()) { if (w.ElapsedMilliseconds > 10000) return false; Application.DoEvents(); Thread.Sleep(10); }
            return true;
        }

        private static VoiceForm Open(VoiceHost h)
        {
            VoiceForm f = new VoiceForm(h, Theme.DarkTheme());
            T.Check("voice window: is not created before its contents", !f.IsHandleCreated);
            f.Opacity = 0;
            f.ShowInTaskbar = false;
            f.Show();
            Pump(300);
            return f;
        }

        private static List<Control> Shown(Control root)
        {
            List<Control> r = new List<Control>();
            foreach (Control c in root.Controls) { if (c.Visible) r.Add(c); r.AddRange(Shown(c)); }
            return r;
        }

        // Кнопка на «Главной» строится раньше почти всего остального: программа однажды падала на ней при запуске.
        private static void Main()
        {
            Engine e = new Engine();
            e.Config.MonitorEnabled = false;
            using (MainForm f = new MainForm(e))
            {
                using (NotifyIcon tray = (NotifyIcon)typeof(MainForm).GetField("_tray", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(f)) tray.Visible = false;
                Button b = (Button)typeof(MainForm).GetField("_btnHomeVoice", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(f);
                T.Check("voice window: the main window opens with the button on Home", b != null && b.Text.Length > 0 && b.Parent != null);
            }
        }

        private static void Window(string tmp)
        {
            string folder = Path.Combine(tmp, "разговоры");
            VoiceHost h = new VoiceHost(Path.Combine(tmp, "voice"), Assembly.GetExecutingAssembly().Location, VoicePackage.Parts());
            VoiceSettings o = h.Settings;
            o.Folder = folder;
            o.LiveText = false;
            h.Apply(o);
            float[] mic, sys;
            VoiceTests.Dialog(out mic, out sys);
            h.StartRecorder = delegate(VoiceRecordOptions r, string dir)
            {
                VoiceTests.FakeSource a = VoiceTests.FakeSource.From16(mic), b = VoiceTests.FakeSource.From16(sys);
                return new VoiceRecorder(dir, a, b, delegate { a.Stop(); b.Stop(); }, delegate { }, delegate { }, null);
            };
            try
            {
                using (VoiceForm f = Open(h))
                {
                    T.Check("voice window: fresh — offers to install", Get<Panel>(f, "_setupHost").Visible && Get<Button>(f, "_btnSetup").Visible);
                    T.Check("voice window: opens on the record button", f.ActiveControl == Get<Button>(f, "_btnRecord"), f.ActiveControl == null ? "null" : f.ActiveControl.GetType().Name);
                    f.Size = f.MinimumSize;
                    Pump(50);
                    int text = Get<RichTextBox>(f, "_text").Height, line = f.Font.Height;
                    T.Check("voice window: smallest size with the install card leaves room for the text", text >= line * 4, text + " px, line " + line);
                }

                VoiceSession s = VoiceTests.Session(VoiceSession.NewDir(folder, new DateTime(2026, 1, 2, 3, 4, 5)), mic, sys);
                s.State = VoiceSession.Done;
                s.Save();
                VoicePhrase p = new VoicePhrase();
                p.Voice = "s1"; p.Start = 1; p.End = 2; p.Text = "Добрый день";
                VoiceTranscript.Save(s.TranscriptPath, new List<VoicePhrase>(new VoicePhrase[] { p }));
                h.GetType().GetField("_installed", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(h, true);
                using (VoiceForm f = Open(h))
                {
                    RichTextBox text = Get<RichTextBox>(f, "_text");
                    T.Check("voice window: the ready text is shown at once", PumpUntil(delegate { return text.Text.Contains("Добрый день"); }), text.Text);
                    T.Check("voice window: installed — no install card", !Get<Panel>(f, "_setupHost").Visible);
                    Control row = Get<Button>(f, "_btnOpen").Parent;
                    List<Control> buttons = Shown(row);
                    T.Eq("voice window: ready — six buttons", 6, buttons.Count);
                    T.Check("voice window: they fit in one line", buttons.TrueForAll(delegate(Control c) { return c.Top == buttons[0].Top; }));
                    T.Eq("voice window: one main button above the text", 1, buttons.FindAll(delegate(Control c) { return (string)c.Tag == "primary"; }).Count);
                    ListView lv = Get<ListView>(f, "_lv");
                    int columns = 0;
                    foreach (ColumnHeader c in lv.Columns) columns += c.Width;
                    T.Eq("voice window: the columns fill the list", lv.ClientSize.Width, columns);
                    for (int i = 0; i < 2; i++)
                    {
                        int need = TextRenderer.MeasureText(i == 0 ? "22.12.2026 12:54" : "00:30:40", lv.Font).Width + 12;
                        T.Check("voice window: column " + (i + 1) + " is not cut", need <= lv.Columns[i].Width, need + " > " + lv.Columns[i].Width);
                    }

                    int before = Get<Panel>(f, "_optionsHost").Height;
                    h.StartRecording();
                    T.Check("voice window: the button becomes «stop»", PumpUntil(delegate { return h.Recorder != null && Get<Button>(f, "_btnRecord").Text.StartsWith("■"); }), h.RecordError);
                    T.Check("voice window: the warning line gets its place", Get<Panel>(f, "_optionsHost").Height > before);
                    Label warn = Get<Label>(f, "_lblWarn");
                    warn.Text = string.Join(" ", new string[] { new string('ш', 60), new string('ш', 60), new string('ш', 60) });
                    f.GetType().GetMethod("FitWarning", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(f, null);
                    T.Eq("voice window: two warnings read as two sentences", "Молчит — верно? В колонках тихо. Нет", VoiceForm.Sentences(new string[] { "молчит — верно?", "", "в колонках тихо", "нет" }));
                    T.Check("voice window: a long warning wraps inside its card", warn.Right <= warn.Parent.ClientSize.Width && warn.Bottom <= warn.Parent.ClientSize.Height && warn.Height > 2 * warn.Font.Height,
                        warn.Bounds + " in " + warn.Parent.ClientSize);
                    T.Check("voice window: the clock goes", PumpUntil(delegate { return Get<Label>(f, "_lblClock").Text != "00:00:00"; }));
                }
            }
            finally { h.Shutdown(); }
        }
    }
}
