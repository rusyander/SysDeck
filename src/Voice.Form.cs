// SysDeck — «Запись разговора»: окно. Сверху — запись, ниже — установка моделей (пока их нет) и источники звука,
// слева — прежние записи, справа — текст выбранной. Всё состояние — в VoiceHost: окно можно закрыть и открыть заново.
// Сборка: build.bat (csc.exe из .NET Framework 4.x компилирует все src\*.cs).

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using SysDeck.Capture;
using SysDeck.TvStream;

namespace SysDeck.Voice
{
    internal sealed partial class VoiceForm : Form
    {
        private const double SilentWarnSeconds = 20;

        private readonly VoiceHost _host;
        private Theme _t;
        private readonly float _scale;

        private TvDot _dot;
        private Label _lblStatus, _lblClock, _lblSetup, _lblSetupState, _lblSetupError, _lblWarn, _lblTitle, _lblSub, _lblEmpty;
        private RoundButton _btnRecord, _btnPause, _btnSetup, _btnText, _btnStopText, _btnOpen, _btnCopy, _btnNames, _btnFolder, _btnDelete;
        private Panel _setupHost, _optionsHost;
        private const int SetupHeight = 126, OptionsHeight = 130, WarnHeight = 30;
        private VoiceBar _barSetup, _barMic, _barSys, _barText;
        private CheckBox _chkMic, _chkSys, _chkRoom, _chkLive;
        private RoundComboBox _cbMic, _cbSys, _cbPeople;
        private LinkLabel _lnkPrivacy, _lnkRemove;
        private TvList _lv;
        private RichTextBox _text;
        private readonly System.Windows.Forms.Timer _tick = new System.Windows.Forms.Timer();

        private List<AudioDeviceInfo> _mics = new List<AudioDeviceInfo>(), _outs = new List<AudioDeviceInfo>();
        private bool _loading, _justInstalled;
        private int _pending;
        private string _sel = "", _listSig = "", _textSig = "", _lastRecording = "";
        private List<VoicePhrase> _shown;

        public VoiceForm(VoiceHost host, Theme theme)
        {
            _host = host;
            _t = theme;
            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) _scale = g.DpiX / 96f;      // CreateGraphics создал бы окно до его содержимого
            Text = Tr.S("Запись разговора — SysDeck", "Conversation recorder — SysDeck");
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Segoe UI", 9.5F);
            ClientSize = new Size(1060, 760);
            MinimumSize = new Size(900, 680);
            BuildUi();
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;      // после построения: иначе размеры масштабируются дважды
            ApplyTheme(theme);
            LoadOptions();

            _host.Changed += OnHostChanged;
            _host.Finished += OnFinished;
            _tick.Interval = 100;
            _tick.Tick += delegate { Tick(); };
            ActiveControl = _btnRecord;
            Shown += delegate { _host.Look(); _host.Reload(); LoadDevices(); RefreshAll(); _tick.Start(); };
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _host.Changed -= OnHostChanged;
                _host.Finished -= OnFinished;
                _tick.Dispose();
            }
            base.Dispose(disposing);
        }

        private int Px(int v) { return (int)Math.Round(v * _scale); }

        // Ход работы приходит чаще, чем окно успевает рисовать: в очереди потока окна — не больше одного обновления.
        private void OnHostChanged()
        {
            if (Interlocked.Exchange(ref _pending, 1) == 1) return;
            Post(delegate { Interlocked.Exchange(ref _pending, 0); RefreshAll(); });
        }

        private void OnFinished(VoiceSession s) { if (s == null) Post(delegate { _justInstalled = true; RefreshAll(); }); }

        private void Post(MethodInvoker a)
        {
            if (IsDisposed || !IsHandleCreated) { Interlocked.Exchange(ref _pending, 0); return; }
            try { BeginInvoke((MethodInvoker)delegate { if (!IsDisposed) a(); }); }
            catch (InvalidOperationException) { Interlocked.Exchange(ref _pending, 0); }
        }

        // ================= построение =================
        private void BuildUi()
        {
            Panel body = new Panel();
            body.Dock = DockStyle.Fill;
            body.Padding = new Padding(20, 0, 20, 4);
            body.Controls.Add(BuildTextCard());
            Panel gap = new Panel();
            gap.Dock = DockStyle.Left;
            gap.Width = 14;
            body.Controls.Add(gap);
            body.Controls.Add(BuildListCard());
            for (int i = 0; i < body.Controls.Count; i++) body.Controls[i].TabIndex = body.Controls.Count - i;

            // Dock = Top: последний добавленный — сверху.
            Controls.Add(body);
            _optionsHost = (Panel)BuildOptionsCard();
            Controls.Add(_optionsHost);
            _setupHost = (Panel)BuildSetupCard();
            Controls.Add(_setupHost);
            Control head = BuildHeader();
            Controls.Add(head);
            Controls.Add(BuildFooter());
            // Клавиша Tab идёт сверху вниз, а не в порядке добавления.
            head.TabIndex = 0;
            _setupHost.TabIndex = 1;
            _optionsHost.TabIndex = 2;
            body.TabIndex = 3;
        }

        private static Label Fixed(string text, float size, FontStyle style, string role, int height)
        {
            Label l = TvUi.Label(text, size, style, role);
            l.AutoSize = false;
            l.AutoEllipsis = true;
            l.Dock = DockStyle.Top;
            l.Height = height;
            return l;
        }

        private static TvCard Card(DockStyle dock, int size)
        {
            TvCard c = new TvCard();
            c.Dock = dock;
            if (dock == DockStyle.Left) c.Width = size; else c.Height = size;
            c.Padding = new Padding(18, 14, 18, 14);
            c.Tag = "card";
            return c;
        }

        // Карточка во всю ширину с полями по бокам и просветом снизу.
        private static Panel Framed(TvCard card, int height)
        {
            Panel p = new Panel();
            p.Dock = DockStyle.Top;
            p.Height = height + 14;
            p.Padding = new Padding(20, 0, 20, 14);
            card.Dock = DockStyle.Fill;
            p.Controls.Add(card);
            return p;
        }

        private Control BuildHeader()
        {
            Panel head = new Panel();
            head.Dock = DockStyle.Top;
            head.Height = 92;
            Label title = TvUi.Label(Tr.S("Запись разговора", "Conversation recorder"), 17F, FontStyle.Bold, "");
            title.Location = new Point(20, 12);
            _dot = new TvDot();
            _dot.SetBounds(23, 58, 14, 14);
            _lblStatus = TvUi.Label("", 10F, FontStyle.Regular, "subtle");
            _lblStatus.Location = new Point(42, 55);

            FlowLayoutPanel right = new FlowLayoutPanel();
            right.FlowDirection = FlowDirection.RightToLeft;
            right.WrapContents = false;
            right.Dock = DockStyle.Right;
            right.Width = 560;
            right.Padding = new Padding(0, 20, 10, 0);
            _btnRecord = TvUi.Button("", true, 210);
            _btnRecord.Height = 44;
            _btnRecord.Font = new Font("Segoe UI", 10.5F, FontStyle.Bold);
            _btnRecord.Click += delegate { ToggleRecord(); };
            _btnPause = TvUi.Button(Tr.S("Пауза", "Pause"), false, 130);
            _btnPause.Height = 44;
            _btnPause.Click += delegate { _host.TogglePause(); };
            _lblClock = TvUi.Label("00:00:00", 20F, FontStyle.Bold, "");
            _lblClock.Font = new Font("Consolas", 20F, FontStyle.Bold);
            _lblClock.Margin = new Padding(0, 9, 14, 0);
            right.Controls.Add(_btnRecord);
            right.Controls.Add(_btnPause);
            right.Controls.Add(_lblClock);

            head.Controls.Add(title);
            head.Controls.Add(_dot);
            head.Controls.Add(_lblStatus);
            head.Controls.Add(right);
            return head;
        }

        private Control BuildSetupCard()
        {
            TvCard card = Card(DockStyle.Top, SetupHeight);
            Label h = TvUi.Label(Tr.S("Чтобы запись превращалась в текст, один раз установите модели речи", "To turn recordings into text, install the speech models once"), 12F, FontStyle.Bold, "");
            h.Location = new Point(18, 14);
            _lblSetup = TvUi.Label("", 9.5F, FontStyle.Regular, "subtle");
            _lblSetup.Location = new Point(18, 44);
            _btnSetup = TvUi.Button("", true, 230);
            _btnSetup.Height = 38;
            _btnSetup.Location = new Point(18, 74);
            _btnSetup.Click += delegate { SetupClick(); };
            _barSetup = new VoiceBar();
            _barSetup.SetBounds(266, 80, 560, 8);
            _barSetup.Anchor = AnchorStyles.Left | AnchorStyles.Top | AnchorStyles.Right;
            _lblSetupState = TvUi.Label("", 9.5F, FontStyle.Regular, "");
            _lblSetupState.Location = new Point(264, 92);
            _lblSetupError = TvUi.Label("", 9.5F, FontStyle.Regular, "error");
            _lblSetupError.AutoSize = false;
            _lblSetupError.SetBounds(264, 70, 560, 46);
            _lblSetupError.TextAlign = ContentAlignment.MiddleLeft;
            _lblSetupError.Anchor = AnchorStyles.Left | AnchorStyles.Top | AnchorStyles.Right;
            card.Controls.AddRange(new Control[] { h, _lblSetup, _btnSetup, _barSetup, _lblSetupState, _lblSetupError });
            Panel p = Framed(card, SetupHeight);
            // Якорь считается от размеров при добавлении, а карточка растянется позже.
            card.Resize += delegate { _barSetup.Width = _lblSetupError.Width = Math.Max(Px(100), card.ClientSize.Width - _barSetup.Left - Px(20)); };
            _barSetup.Anchor = _lblSetupError.Anchor = AnchorStyles.Left | AnchorStyles.Top;
            return p;
        }

        private Control BuildOptionsCard()
        {
            TvCard card = Card(DockStyle.Top, OptionsHeight);
            _chkMic = Check(Tr.S("Мой микрофон", "My microphone"), 18, 16);
            _chkSys = Check(Tr.S("Звук в колонках", "Speaker sound"), 18, 52);
            _cbMic = Combo(190, 14, 360);
            _cbSys = Combo(190, 50, 360);
            _barMic = Meter(card, 21);
            _barSys = Meter(card, 57);
            Label people = TvUi.Label(Tr.S("Собеседников в колонках", "People in the speakers"), 9.5F, FontStyle.Regular, "");
            people.Location = new Point(18, 93);
            _cbPeople = Combo(190, 88, 170);
            _cbPeople.Items.Add(Tr.S("определить самим", "detect"));
            for (int i = 1; i <= 8; i++) _cbPeople.Items.Add(i.ToString());
            _chkRoom = Check(Tr.S("У микрофона несколько человек", "Several people at the microphone"), 384, 90);
            _chkLive = Check(Tr.S("Показывать текст по ходу", "Show text as we speak"), 640, 90);
            _lblWarn = TvUi.Label("", 9.5F, FontStyle.Regular, "warn");
            _lblWarn.Location = new Point(18, 128);
            _lnkPrivacy = Link(Tr.S("Открыть настройки микрофона", "Open microphone settings"));
            _lnkPrivacy.LinkClicked += delegate { Launch("ms-settings:privacy-microphone"); };
            card.Controls.AddRange(new Control[] { _chkMic, _chkSys, _cbMic, _cbSys, _barMic, _barSys, people, _cbPeople, _chkRoom, _chkLive, _lblWarn, _lnkPrivacy });
            card.SizeChanged += delegate { if (_optionsHost != null) FitWarning(); };

            _chkMic.CheckedChanged += delegate { SaveOptions(_chkSys); };
            _chkSys.CheckedChanged += delegate { SaveOptions(_chkMic); };
            _chkRoom.CheckedChanged += delegate { SaveOptions(null); };
            _chkLive.CheckedChanged += delegate { SaveOptions(null); };
            _cbMic.SelectedIndexChanged += delegate { SaveOptions(null); };
            _cbSys.SelectedIndexChanged += delegate { SaveOptions(null); };
            _cbPeople.SelectedIndexChanged += delegate { SaveOptions(null); };
            _cbMic.DropDown += delegate { LoadDevices(); };
            _cbSys.DropDown += delegate { LoadDevices(); };
            return Framed(card, OptionsHeight);
        }

        private VoiceBar Meter(TvCard card, int y)
        {
            VoiceBar b = new VoiceBar();
            b.SetBounds(570, y, 400, 12);
            card.Resize += delegate { b.Width = Math.Max(Px(60), card.ClientSize.Width - b.Left - Px(20)); };
            return b;
        }

        private static CheckBox Check(string text, int x, int y)
        {
            CheckBox c = new CheckBox();
            c.Text = text;
            c.AutoSize = true;
            c.Location = new Point(x, y);
            c.BackColor = Color.Transparent;
            c.Tag = "";
            return c;
        }

        private static RoundComboBox Combo(int x, int y, int w)
        {
            RoundComboBox c = new RoundComboBox();
            c.DropDownStyle = ComboBoxStyle.DropDownList;
            c.SetBounds(x, y, w, 28);
            return c;
        }

        private static LinkLabel Link(string text)
        {
            LinkLabel l = new LinkLabel();
            l.Text = text;
            l.AutoSize = true;
            l.BackColor = Color.Transparent;
            l.LinkBehavior = LinkBehavior.HoverUnderline;
            l.Visible = false;
            return l;
        }

        private Control BuildListCard()
        {
            TvCard card = Card(DockStyle.Left, 330);
            _lv = new TvList();
            _lv.Dock = DockStyle.Fill;
            _lv.MultiSelect = false;
            _lv.Columns.Add(Tr.S("Когда", "When"), 122);
            _lv.Columns.Add(Tr.S("Длина", "Length"), 76);
            _lv.Columns.Add(Tr.S("Текст", "Text"), 96);
            WireList();
            _lv.SelectedIndexChanged += delegate { if (!_loading && _lv.SelectedItems.Count > 0) { _sel = (string)_lv.SelectedItems[0].Tag; RefreshText(); } };
            _lv.ItemActivate += delegate { OpenText(); };
            _lblEmpty = TvUi.Label(Tr.S("Здесь появятся записи разговоров.", "Recorded conversations will appear here."), 9.5F, FontStyle.Regular, "subtle");
            _lblEmpty.AutoSize = false;
            _lblEmpty.Dock = DockStyle.Fill;
            _lblEmpty.TextAlign = ContentAlignment.MiddleCenter;
            FlowLayoutPanel row = TvUi.Row();
            row.Dock = DockStyle.Bottom;
            row.Height = 44;
            row.Padding = new Padding(0, 4, 0, 0);
            RoundButton open = TvUi.Button(Tr.S("Открыть папку", "Open folder"), false, 140), change = TvUi.Button(Tr.S("Сменить…", "Change…"), false, 120);
            open.Click += delegate { OpenFolder(); };
            change.Click += delegate { ChangeFolder(); };
            row.Controls.Add(open);
            row.Controls.Add(change);
            card.Controls.Add(_lv);
            card.Controls.Add(_lblEmpty);
            card.Controls.Add(row);
            card.Controls.Add(Fixed(Tr.S("Записи", "Recordings"), 12F, FontStyle.Bold, "", 32));
            return card;
        }

        private Control BuildTextCard()
        {
            TvCard card = Card(DockStyle.Fill, 0);
            _text = new RichTextBox();
            _text.Dock = DockStyle.Fill;
            _text.ReadOnly = true;
            _text.BorderStyle = BorderStyle.None;
            _text.DetectUrls = false;
            _text.HideSelection = false;
            _text.ScrollBars = RichTextBoxScrollBars.Vertical;
            _text.AccessibleName = Tr.S("Текст разговора", "Conversation text");
            _barText = new VoiceBar();
            _barText.Dock = DockStyle.Top;
            _barText.Height = 6;
            Panel under = new Panel();
            under.Dock = DockStyle.Top;
            under.Height = 8;

            FlowLayoutPanel row = TvUi.Row();
            row.Dock = DockStyle.Top;
            row.Height = 46;
            row.WrapContents = true;
            row.AutoSize = true;
            _btnText = TvUi.Button(Tr.S("Расшифровать", "Transcribe"), true, 140);
            _btnText.Click += delegate { VoiceSession s = Selected(); if (s != null) _host.Transcribe(s); };
            _btnStopText = TvUi.Button(Tr.S("Отменить", "Cancel"), false, 110);
            _btnStopText.Click += delegate { _host.CancelTranscribe(); };
            _btnOpen = TvUi.Button(Tr.S("Открыть документ", "Open document"), true, 150);
            _btnOpen.Click += delegate { OpenText(); };
            _btnCopy = TvUi.Button(Tr.S("Копировать", "Copy"), false, 104);
            _btnCopy.Click += delegate { CopyText(); };
            _btnNames = TvUi.Button(Tr.S("Имена…", "Names…"), false, 80);
            _btnNames.Click += delegate { EditNames(); };
            _btnFolder = TvUi.Button(Tr.S("В папке", "In folder"), false, 80);
            _btnFolder.Click += delegate { Reveal(); };
            _btnDelete = TvUi.Button(Tr.S("Удалить", "Delete"), false, 80);
            _btnDelete.Click += delegate { DeleteSelected(); };
            row.Controls.AddRange(new Control[] { _btnOpen, _btnCopy, _btnNames, _btnText, _btnStopText, _btnFolder, _btnDelete });
            foreach (Control c in row.Controls) c.Margin = new Padding(0, 4, 6, 4);

            _lblTitle = Fixed("", 12F, FontStyle.Bold, "", 28);
            _lblSub = Fixed("", 9.5F, FontStyle.Regular, "subtle", 24);
            card.Controls.Add(_text);
            card.Controls.Add(under);
            card.Controls.Add(_barText);
            card.Controls.Add(row);
            card.Controls.Add(_lblSub);
            card.Controls.Add(_lblTitle);
            return card;
        }

        private Control BuildFooter()
        {
            Panel p = new Panel();
            p.Dock = DockStyle.Bottom;
            p.Height = 34;
            p.Padding = new Padding(20, 0, 20, 0);
            Label note = TvUi.Label(Tr.S("Запись и текст остаются на этом компьютере; интернет нужен только для установки. Предупредите собеседников о записи.",
                                         "Recordings and text stay on this computer; the internet is only needed for installation. Tell the others they are being recorded."), 9F, FontStyle.Regular, "subtle");
            note.AutoSize = false;
            note.AutoEllipsis = true;
            note.Dock = DockStyle.Fill;
            note.TextAlign = ContentAlignment.MiddleLeft;
            _lnkRemove = Link(Tr.S("Удалить модели", "Remove the models"));
            _lnkRemove.AutoSize = false;
            _lnkRemove.Width = 140;
            _lnkRemove.Dock = DockStyle.Right;
            _lnkRemove.TextAlign = ContentAlignment.MiddleRight;
            _lnkRemove.LinkClicked += delegate { RemoveModels(); };
            p.Controls.Add(note);
            p.Controls.Add(_lnkRemove);
            return p;
        }

        private void WireList()
        {
            _lv.DrawColumnHeader += delegate(object s, DrawListViewColumnHeaderEventArgs e)
            {
                using (SolidBrush b = new SolidBrush(_t.Header)) e.Graphics.FillRectangle(b, e.Bounds);
                Rectangle r = e.Bounds;
                r.Inflate(-6, 0);
                TextRenderer.DrawText(e.Graphics, e.Header.Text, _lv.Font, r, _t.Subtle, TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.Left);
            };
            _lv.DrawItem += delegate { };
            // Windows в тёмной теме пишет выделенную строку тёмным по тёмному.
            _lv.DrawSubItem += delegate(object s, DrawListViewSubItemEventArgs e)
            {
                using (SolidBrush b = new SolidBrush(e.Item.Selected ? TvUi.Mix(_t.Surface, _t.Accent, 0.25f) : _t.Surface)) e.Graphics.FillRectangle(b, e.Bounds);
                Rectangle r = e.Bounds;
                r.Inflate(-6, 0);
                TextRenderer.DrawText(e.Graphics, e.SubItem.Text, _lv.Font, r, _t.Text, TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.Left);
            };
            _lv.Resize += delegate
            {
                int rest = _lv.ClientSize.Width - _lv.Columns[0].Width - _lv.Columns[1].Width;
                if (rest > Px(60) && _lv.Columns[2].Width != rest) _lv.Columns[2].Width = rest;
            };
        }

        // ================= тема =================
        public void ApplyTheme(Theme t)
        {
            _t = t;
            BackColor = t.Bg;
            ForeColor = t.Text;
            TvUi.Recolor(this, t);
            foreach (RoundComboBox c in new RoundComboBox[] { _cbMic, _cbSys, _cbPeople })
            {
                c.BackColor = c.Surface = t.Surface;
                c.ForeColor = c.TextColor = t.Text;
                c.Radius = Px(8);
                c.DpiScale = _scale;
                c.Border = t.Border;
                c.FocusBorder = t.Accent;
                c.Arrow = t.Subtle;
                c.Highlight = t.Dark ? ControlPaint.Light(t.Accent, 0.15f) : ControlPaint.Light(t.Accent, 0.72f);
                c.HighlightText = t.Text;
                c.DarkList = t.Dark;
                c.ApplyRowHeight();
                c.ApplyListTheme();
            }
            foreach (VoiceBar b in new VoiceBar[] { _barMic, _barSys }) { b.Track = t.Header; b.Fill = TvUi.Ok(t); }
            foreach (VoiceBar b in new VoiceBar[] { _barSetup, _barText }) { b.Track = t.Header; b.Fill = t.Accent; }
            foreach (LinkLabel l in new LinkLabel[] { _lnkPrivacy, _lnkRemove }) { l.LinkColor = l.ActiveLinkColor = l.VisitedLinkColor = t.Accent; }
            _text.BackColor = t.Surface;
            _text.ForeColor = t.Text;
            _textSig = "";
            if (IsHandleCreated) { ThemeNative(); RefreshAll(); }
            Invalidate(true);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            ThemeNative();
        }

        // Заголовок окна и полосы прокрутки рисует Windows. На старых сборках тёмных вариантов нет — останутся светлыми.
        private void ThemeNative()
        {
            int on = _t.Dark ? 1 : 0;
            if (Native.DwmSetWindowAttribute(Handle, Native.DWMWA_USE_IMMERSIVE_DARK_MODE, ref on, 4) != 0)
                Native.DwmSetWindowAttribute(Handle, Native.DWMWA_USE_IMMERSIVE_DARK_MODE_OLD, ref on, 4);
            foreach (Control c in new Control[] { _lv, _text }) Native.SetWindowTheme(c.Handle, _t.Dark ? "DarkMode_Explorer" : "Explorer", null);
        }

        // ================= действия =================
        private void Launch(string what)
        {
            try { Process.Start(what); }
            catch (Win32Exception ex) { Say(ex.Message, MessageBoxIcon.Warning); }
        }

        private void Say(string text, MessageBoxIcon icon) { MessageBox.Show(this, text, Text, MessageBoxButtons.OK, icon); }

        private void ToggleRecord()
        {
            if (_host.Recorder == null) { _justInstalled = false; _host.StartRecording(); }
            else _host.StopRecording();
        }

        private void SetupClick()
        {
            if (_host.Installing) _host.CancelInstall();
            else if (_host.Installed) { _justInstalled = false; RefreshAll(); }
            else _host.Install();
        }

        private void RemoveModels()
        {
            string q = Tr.S("Удалить модели речи? Освободится около {0} МБ. Записи и тексты останутся, для новых расшифровок модели придётся скачать снова.",
                            "Remove the speech models? This frees about {0} MB. Recordings and texts stay; new transcripts will need the models again.");
            if (MessageBox.Show(this, string.Format(q, _host.PackageBytes >> 20), Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes) _host.RemoveModels();
        }

        private VoiceSession Selected()
        {
            if (_host.Recording != null && _host.Recording.Dir == _sel) return _host.Recording;
            return _host.Sessions.Find(delegate(VoiceSession s) { return s.Dir == _sel; });
        }

        private void OpenText()
        {
            VoiceSession s = Selected();
            string f = s != null ? s.ExistingText() : null;
            if (f != null) ToastHost.OpenFile(f);
        }

        private void Reveal()
        {
            VoiceSession s = Selected();
            if (s == null) return;
            string f = s.ExistingText();
            if (f == null) f = File.Exists(s.SystemPath) ? s.SystemPath : s.MicPath;
            ToastHost.ShowInFolder(f);
        }

        private void CopyText()
        {
            VoiceSession s = Selected();
            if (s == null || _shown == null) return;
            try { Clipboard.SetText(VoiceTranscript.Render(s, _shown)); }
            catch (System.Runtime.InteropServices.ExternalException) { Say(Tr.S("Буфер обмена занят другой программой — попробуйте ещё раз.", "The clipboard is used by another app — try again."), MessageBoxIcon.Warning); return; }
            _btnCopy.Text = Tr.S("Скопировано", "Copied");
            System.Windows.Forms.Timer back = new System.Windows.Forms.Timer();
            back.Interval = 1500;
            back.Tick += delegate { back.Dispose(); if (!IsDisposed) _btnCopy.Text = Tr.S("Копировать", "Copy"); };
            back.Start();
        }

        private void EditNames()
        {
            VoiceSession s = Selected();
            if (s == null || _shown == null || _shown.Count == 0) return;
            using (VoiceNamesForm f = new VoiceNamesForm(s, _shown, _t))
            {
                if (f.ShowDialog(this) != DialogResult.OK) return;
                string error = _host.Rename(s, f.Names);
                if (error != null) Say(error, MessageBoxIcon.Warning);
            }
            RefreshText();
        }

        private void DeleteSelected()
        {
            VoiceSession s = Selected();
            if (s == null || _host.InUse(s.Dir)) return;
            bool bin = Engine.RecycleBinAvailable(s.Dir);
            string q = bin ? Tr.S("Переместить запись «{0}» вместе с текстом в Корзину?", "Move the recording “{0}” with its text to the Recycle Bin?")
                           : Tr.S("Удалить запись «{0}» вместе с текстом НАВСЕГДА? На этом диске нет Корзины.", "Delete the recording “{0}” with its text FOR GOOD? This drive has no Recycle Bin.");
            if (MessageBox.Show(this, string.Format(q, When(s)), Text, MessageBoxButtons.YesNo, bin ? MessageBoxIcon.Question : MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            string message;
            if (Engine.RecycleToBin(new string[] { s.Dir }, out message) == 0) Say(Tr.S("Не удалось удалить: ", "Could not delete: ") + message, MessageBoxIcon.Warning);
            _host.Reload();
        }

        private void OpenFolder()
        {
            string dir = _host.Settings.Folder;
            try { Directory.CreateDirectory(dir); }
            catch (IOException ex) { Say(ex.Message, MessageBoxIcon.Warning); return; }
            catch (UnauthorizedAccessException ex) { Say(ex.Message, MessageBoxIcon.Warning); return; }
            Launch(dir);
        }

        private void ChangeFolder()
        {
            using (FolderBrowserDialog d = new FolderBrowserDialog())
            {
                VoiceSettings s = _host.Settings;
                d.Description = Tr.S("Куда складывать записи разговоров (прежние останутся на старом месте):", "Where to keep recordings (existing ones stay where they are):");
                if (Directory.Exists(s.Folder)) d.SelectedPath = s.Folder;
                if (d.ShowDialog(this) != DialogResult.OK) return;
                s.Folder = d.SelectedPath;
                _host.Apply(s);
                _host.Reload();
            }
        }
    }
}
