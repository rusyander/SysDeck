// SysDeck — «Запись разговора»: кнопка на «Главной», пункт трея, секция «Инструментов» и связь окна записи с программой.
// Сама запись живёт в VoiceHost: закрытое окно её не прерывает, а выход из SysDeck спрашивает разрешения.
// Сборка: build.bat (csc.exe из .NET Framework 4.x компилирует все src\*.cs).

using System;
using System.Drawing;
using System.Windows.Forms;
using SysDeck.Voice;

namespace SysDeck
{
    public partial class MainForm
    {
        private VoiceHost _voice;
        private VoiceForm _voiceForm;
        private MenuItem _miVoice;
        private Button _btnHomeVoice;
        private Icon _iconVoice;
        private bool _voiceInTray;

        private void VoiceInit()
        {
            _voice = new VoiceHost(VoicePackage.DefaultDir, Application.ExecutablePath, VoicePackage.Parts(), VoicePackage.GpuParts(), VoiceGpu.Probe);
            _voice.Busy = delegate(string op, bool on) { if (on) BeginWrite(VoiceOpName(op)); else EndWrite(VoiceOpName(op)); };
            _voice.Changed += delegate { UiPost(VoiceRefresh); };
            _voice.Finished += delegate(VoiceSession s) { UiPost(delegate { VoiceTell(s); }); };
            _voice.Trouble += delegate(string what) { UiPost(delegate { VoiceWarn(what); }); };
        }

        private static string VoiceOpName(string op)
        {
            return op == VoiceHost.OpRecord ? Tr.S("запись разговора", "conversation recording")
                 : op == VoiceHost.OpInstall ? Tr.S("установка моделей речи", "speech model installation") : Tr.S("расшифровка разговора", "conversation transcription");
        }

        // До Application.Exit и при завершении сеанса Windows: дорожки дописываются, процесс распознавания гасится.
        private void VoiceShutdown()
        {
            if (_voiceForm != null && !_voiceForm.IsDisposed) _voiceForm.Dispose();
            _voiceForm = null;
            if (_voice != null) _voice.Shutdown();
        }

        private void VoiceOpen()
        {
            if (_voiceForm == null || _voiceForm.IsDisposed)
            {
                _voiceForm = new VoiceForm(_voice, _theme);
                _voiceForm.Icon = Icon;
                _voiceForm.FormClosed += delegate(object s, FormClosedEventArgs e)
                {
                    if (_voice.Recording != null && !_closing)
                        _tray.ShowBalloonTip(3000, "SysDeck", Tr.S("Запись разговора продолжается. Остановить её можно в этом же окне — «Запись разговора» на «Главной» или в меню значка.",
                                                                   "The conversation is still being recorded. Stop it in the same window: “Record a conversation” on Home or in the tray menu."), ToolTipIcon.Info);
                };
            }
            _voiceForm.Show();
            if (_voiceForm.WindowState == FormWindowState.Minimized) _voiceForm.WindowState = FormWindowState.Normal;
            _voiceForm.Activate();
        }

        private void VoiceRetheme()
        {
            if (_voiceForm != null && !_voiceForm.IsDisposed) _voiceForm.ApplyTheme(_theme);
        }

        private void VoiceTell(VoiceSession s)
        {
            if (_voiceForm != null && !_voiceForm.IsDisposed && _voiceForm.ContainsFocus) return;      // и так видно в окне
            _tray.ShowBalloonTip(4000, "SysDeck", s == null
                ? Tr.S("Всё готово: модели речи установлены и проверены. Можно записывать разговоры.", "All set: the speech models are installed and checked. You can record conversations.")
                : Tr.S("Текст разговора готов: ", "The conversation text is ready: ") + s.Started.ToString("dd.MM.yyyy HH:mm"), ToolTipIcon.Info);
        }

        private void VoiceWarn(string what)
        {
            if (_voiceForm != null && !_voiceForm.IsDisposed && _voiceForm.ContainsFocus) return;
            _tray.ShowBalloonTip(6000, "SysDeck", what, ToolTipIcon.Warning);
        }

        private string VoiceCaption()
        {
            return _voice != null && _voice.Recording != null ? Tr.S("● Идёт запись разговора", "● Recording a conversation") : Tr.S("Записать разговор", "Record a conversation");
        }

        private void VoiceRefresh()
        {
            string text = VoiceCaption();
            if (_miVoice != null && _miVoice.Text != text) _miVoice.Text = text;
            if (_btnHomeVoice != null && _btnHomeVoice.Text != text) _btnHomeVoice.Text = text;
            bool on = _voice.Recording != null;
            if (on != _voiceInTray) { _voiceInTray = on; UpdateTrayState(); }
        }

        private MenuItem VoiceTrayMenu()
        {
            _miVoice = new MenuItem(VoiceCaption(), delegate { VoiceOpen(); });
            return _miVoice;
        }

        private Button VoiceHomeButton()
        {
            _btnHomeVoice = MkFlowButton(VoiceCaption(), 210, false);
            _btnHomeVoice.Click += delegate { VoiceOpen(); };
            _toolTips.SetToolTip(_btnHomeVoice, VoiceHint());
            return _btnHomeVoice;
        }

        private static string VoiceHint()
        {
            return Tr.S("Записывает микрофон и звук в колонках и превращает разговор в текст: кто, когда и что сказал. Всё — на этом компьютере.",
                        "Records the microphone and the speaker sound and turns the conversation into text: who said what and when. All on this computer.");
        }
    }
}
