// SysDeck — «Запись разговора»: окно, обновление по состоянию VoiceHost и настройки источников.
// Сборка: build.bat (csc.exe из .NET Framework 4.x компилирует все src\*.cs).

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using SysDeck.Capture;
using SysDeck.TvStream;

namespace SysDeck.Voice
{
    internal sealed partial class VoiceForm
    {
        // ================= источники =================
        // Перечень устройств Windows отдаёт до секунды — не в потоке окна.
        private void LoadDevices()
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                List<AudioDeviceInfo> mics = AudioDevices.Microphones(), outs = AudioDevices.Outputs();
                Post(delegate { _mics = mics; _outs = outs; FillDevices(); });
            });
        }

        private void FillDevices()
        {
            VoiceSettings s = _host.Settings;
            _loading = true;
            Fill(_cbMic, _mics, s.MicId, Tr.S("По умолчанию", "Default"));
            Fill(_cbSys, _outs, s.OutputId, Tr.S("По умолчанию", "Default"));
            _loading = false;
        }

        private static void Fill(RoundComboBox cb, List<AudioDeviceInfo> list, string id, string byDefault)
        {
            List<string> names = new List<string>();
            AudioDeviceInfo def = list.Find(delegate(AudioDeviceInfo d) { return d.IsDefault; });
            names.Add(def == null ? byDefault : byDefault + " — " + def.Name);
            int sel = 0;
            for (int i = 0; i < list.Count; i++)
            {
                names.Add(list[i].Name);
                if (list[i].Id == id) sel = i + 1;
            }
            // Выбранное устройство выдернули: выбор не теряется, вернётся вместе с устройством.
            if (id.Length > 0 && sel == 0) { names.Add(Tr.S("(устройство отключено)", "(device is disconnected)")); sel = names.Count - 1; }
            bool same = cb.Items.Count == names.Count;
            for (int i = 0; same && i < names.Count; i++) same = (string)cb.Items[i] == names[i];
            if (!same) { cb.Items.Clear(); cb.Items.AddRange(names.ToArray()); }
            cb.SelectedIndex = sel;
        }

        private void LoadOptions()
        {
            VoiceSettings s = _host.Settings;
            _loading = true;
            _chkMic.Checked = s.Mic;
            _chkSys.Checked = s.System;
            _chkRoom.Checked = s.Room;
            _chkLive.Checked = s.LiveText;
            _cbPeople.SelectedIndex = s.Speakers;
            _loading = false;
            FillDevices();
        }

        // other — второй источник: снять оба нельзя, вместо снятого включается он.
        private void SaveOptions(CheckBox other)
        {
            if (_loading) return;
            if (other != null && !_chkMic.Checked && !_chkSys.Checked) { _loading = true; other.Checked = true; _loading = false; }
            VoiceSettings s = _host.Settings;
            s.Mic = _chkMic.Checked;
            s.System = _chkSys.Checked;
            s.Room = _chkRoom.Checked;
            s.LiveText = _chkLive.Checked;
            s.Speakers = Math.Max(0, _cbPeople.SelectedIndex);
            s.MicId = Picked(_cbMic, _mics, s.MicId);
            s.OutputId = Picked(_cbSys, _outs, s.OutputId);
            _host.Apply(s);
        }

        private static string Picked(RoundComboBox cb, List<AudioDeviceInfo> list, string old)
        {
            int i = cb.SelectedIndex;
            return i == 0 ? "" : i > 0 && i <= list.Count ? list[i - 1].Id : old;
        }

        // ================= состояние =================
        private static string When(VoiceSession s) { return s.Started.ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture); }

        private static string Megabytes(double bytes) { return Math.Round(bytes / 1048576).ToString("0", CultureInfo.InvariantCulture); }

        private void RefreshAll()
        {
            if (IsDisposed) return;
            VoiceRecorder rec = _host.Recorder;
            bool on = rec != null, paused = on && rec.Paused, busy = _host.Starting || _host.Stopping;

            _btnRecord.Text = _host.Starting ? Tr.S("Включаю…", "Starting…") : _host.Stopping ? Tr.S("Сохраняю…", "Saving…")
                            : on ? Tr.S("■  Остановить", "■  Stop") : Tr.S("●  Начать запись", "●  Start recording");
            _btnRecord.Enabled = !busy;
            _btnPause.Visible = _lblClock.Visible = on;
            _btnPause.Enabled = !busy;
            _btnPause.Text = paused ? Tr.S("Продолжить", "Resume") : Tr.S("Пауза", "Pause");
            _dot.Fill = on && !paused ? TvUi.Error(_t) : on ? TvUi.Warn(_t) : _host.Installed ? TvUi.Ok(_t) : _t.Subtle;
            _dot.Invalidate();
            _lblStatus.Text = paused ? Tr.S("Пауза — звук не пишется", "Paused — nothing is being recorded")
                            : on ? Tr.S("Идёт запись", "Recording")
                            : _host.OnGpu ? Tr.S("Готово к записи — текст появится сразу после остановки, распознаёт видеокарта", "Ready — the text appears right after you stop; the graphics card does the work")
                            : _host.Installed ? Tr.S("Готово к записи — текст появится после остановки, распознаёт процессор", "Ready — the text appears after you stop; the processor does the work")
                            : Tr.S("Записывать можно уже сейчас, текст — после установки моделей", "You can record now; the text needs the models");

            RefreshSetup();
            foreach (Control c in new Control[] { _chkMic, _chkSys, _cbMic, _cbSys, _cbPeople, _chkRoom, _chkLive }) c.Enabled = !on && !busy;
            _cbMic.Enabled &= _chkMic.Checked;
            _cbSys.Enabled &= _chkSys.Checked;
            _cbPeople.Enabled &= _chkSys.Checked;
            _chkRoom.Enabled &= _chkMic.Checked;
            _chkLive.Enabled &= _host.Installed;
            if (!on) _barMic.Value = _barSys.Value = 0;
            RefreshWarning();

            // Новая запись сама становится выбранной: её текст и показываем.
            string now = _host.Recording != null ? _host.Recording.Dir : "";
            if (now.Length > 0 && now != _lastRecording) _sel = now;
            _lastRecording = now;
            RefreshList();
            RefreshText();
        }

        private void RefreshSetup()
        {
            bool installing = _host.Installing, installed = _host.Installed;
            bool show = !installed || _justInstalled;
            if (_setupHost.Visible != show) _setupHost.Visible = show;
            _lnkRemove.Visible = _host.CanRemove && !show;
            if (!show) return;
            _lblSetup.Text = string.Format(_host.GpuKit
                ? Tr.S("Русская и английская речь, разделение по голосам, расчёт на видеокарте NVIDIA. {0} МБ скачиваются один раз; дальше всё остаётся на этом компьютере.",
                       "Russian and English speech, split by voice, on the NVIDIA graphics card. {0} MB are downloaded once; after that everything stays on this computer.")
                : Tr.S("Русская и английская речь, разделение по голосам. {0} МБ скачиваются один раз; дальше всё считается на этом компьютере.",
                       "Russian and English speech, split by voice. {0} MB are downloaded once; after that everything runs on this computer."), Megabytes(_host.PackageBytes));
            _btnSetup.Text = installing ? Tr.S("Остановить", "Stop") : installed ? Tr.S("Хорошо", "OK")
                           : _host.InstallError.Length > 0 ? Tr.S("Продолжить установку", "Resume installation") : Tr.S("Установить всё", "Install everything");
            _barSetup.Visible = installing;
            _barSetup.Value = (float)_host.InstallFraction;
            _lblSetupState.Visible = installing || installed;
            _lblSetupState.Tag = installed ? "ok" : "";
            _lblSetupState.ForeColor = installed ? TvUi.Ok(_t) : _t.Text;
            _lblSetupState.Text = installed ? Tr.S("Всё готово: модели установлены и проверены на образце речи. Можно записывать.", "All set: the models are installed and checked on a speech sample. You can record.")
                : string.Format(Tr.S("{0} — {1} из {2} МБ", "{0} — {1} of {2} MB"), _host.InstallTitle, Megabytes(_host.InstallFraction * _host.PackageBytes), Megabytes(_host.PackageBytes));
            bool failed = _host.InstallError.Length > 0;
            _lblSetupError.Text = failed ? _host.InstallError : _host.GpuAdvice;
            _lblSetupError.Visible = !installing && !installed && _lblSetupError.Text.Length > 0;
            _lblSetupError.Tag = failed ? "error" : "subtle";
            _lblSetupError.ForeColor = failed ? TvUi.Error(_t) : _t.Subtle;
        }

        internal static string Sentences(IList<string> parts)
        {
            StringBuilder sb = new StringBuilder();
            foreach (string p in parts)
            {
                if (p.Length == 0) continue;
                if (sb.Length > 0) sb.Append(".!?".IndexOf(sb[sb.Length - 1]) >= 0 ? " " : ". ");
                sb.Append(char.ToUpper(p[0])).Append(p, 1, p.Length - 1);
            }
            return sb.ToString();
        }

        // Два предупреждения в одну строку не помещаются: текст переносится, а карточка растёт.
        private void FitWarning()
        {
            int width = _lblWarn.Parent.ClientSize.Width - 2 * _lblWarn.Left;
            if (width < Px(100)) return;                // окно ещё не разложено
            if (_lblWarn.MaximumSize.Width != width) _lblWarn.MaximumSize = new Size(width, 0);
            int bottom = _lblWarn.Bottom;
            if (_lnkPrivacy.Visible)
            {
                bool beside = _lblWarn.Right + Px(10) + _lnkPrivacy.Width <= _lblWarn.Left + width;
                _lnkPrivacy.Location = beside ? new Point(_lblWarn.Right + Px(10), _lblWarn.Top) : new Point(_lblWarn.Left, _lblWarn.Bottom + Px(4));
                bottom = Math.Max(bottom, _lnkPrivacy.Bottom);
            }
            bool recording = _host.Recorder != null;
            int height = Px(OptionsHeight + 14);
            if (recording || _lblWarn.Text.Length > 0) height += Math.Max(Px(WarnHeight), bottom + Px(10) - Px(OptionsHeight));
            // Пока идёт запись, занятое место держим: предупреждение о тишине приходит и уходит, и окно бы дёргалось.
            if (recording) height = Math.Max(height, _optionsHost.Height);
            if (_optionsHost.Height != height) _optionsHost.Height = height;
        }

        private void RefreshWarning()
        {
            string text = _host.RecordError.Length > 0 ? _host.RecordError : _host.GpuNote;
            bool denied = false;
            VoiceRecorder rec = _host.Recorder;
            if (rec != null)
            {
                List<string> w = new List<string>();
                if (text.Length > 0) w.Add(text);
                if (rec.Unavailable.Count > 0) w.Add(VoiceHost.Problems(rec.Unavailable));
                denied = rec.Unavailable.Contains("mic-access-denied");
                if (!rec.Paused && !denied && _chkMic.Checked && rec.MicSilent >= SilentWarnSeconds)
                    w.Add(Tr.S("микрофон молчит — тот ли выбран и не выключен ли он?", "the microphone is silent — is it the right one and not muted?"));
                if (!rec.Paused && _chkSys.Checked && rec.SystemSilent >= SilentWarnSeconds)
                    w.Add(Tr.S("в колонках тихо — если собеседник говорит, прибавьте громкость Windows или выберите другое устройство", "the speakers are silent — if someone is talking, turn the Windows volume up or pick another device"));
                text = Sentences(w);
            }
            if (_lblWarn.Text != text) _lblWarn.Text = text;
            _lnkPrivacy.Visible = denied;
            FitWarning();
        }

        // Десять раз в секунду, только пока идёт запись: часы, громкость, предупреждение о тишине.
        private void Tick()
        {
            VoiceRecorder rec = _host.Recorder;
            if (rec == null) return;
            string clock = VoiceTranscript.Time(rec.Seconds);
            if (_lblClock.Text != clock) { _lblClock.Text = clock; RefreshWarning(); }
            // Вниз полоса опускается плавно: иначе между слогами она мигает.
            _barMic.Value = Math.Max(VoiceBar.Loudness(rec.MicPeak(), 54), _barMic.Value - 0.12f);
            _barSys.Value = Math.Max(VoiceBar.Loudness(rec.SystemPeak(), 80), _barSys.Value - 0.12f);
        }

        private string StateOf(VoiceSession s)
        {
            if (_host.Recording != null && _host.Recording.Dir == s.Dir) return Tr.S("идёт запись", "recording");
            if (_host.Transcribing != null && _host.Transcribing.Dir == s.Dir) return ((int)(_host.Fraction * 100)).ToString() + " %";
            if (_host.Queued(s.Dir)) return Tr.S("в очереди", "queued");
            if (s.State == VoiceSession.Done) return Tr.S("готов", "ready");
            return s.State == VoiceSession.Failed ? Tr.S("ошибка", "failed") : Tr.S("нет", "none");
        }

        private void RefreshList()
        {
            List<VoiceSession> all = _host.Sessions;
            if (_host.Recording != null && !all.Exists(delegate(VoiceSession x) { return x.Dir == _host.Recording.Dir; })) all.Insert(0, _host.Recording);
            if (_sel.Length == 0 && all.Count > 0) _sel = all[0].Dir;
            StringBuilder sig = new StringBuilder(_sel);
            List<string> states = all.ConvertAll<string>(StateOf);
            for (int i = 0; i < all.Count; i++) sig.Append('|').Append(all[i].Dir).Append(all[i].Seconds).Append(states[i]);
            _lblEmpty.Visible = all.Count == 0;
            _lv.Visible = all.Count > 0;
            if (sig.ToString() == _listSig) return;
            _listSig = sig.ToString();
            _loading = true;
            // Меняется обычно только процент: строки не пересоздаются, список не мигает и не теряет прокрутку.
            bool same = _lv.Items.Count == all.Count;
            for (int i = 0; same && i < all.Count; i++) same = (string)_lv.Items[i].Tag == all[i].Dir;
            _lv.BeginUpdate();
            if (!same) _lv.Items.Clear();
            for (int i = 0; i < all.Count; i++)
            {
                VoiceSession s = all[i];
                string length = _host.Recording != null && s.Dir == _host.Recording.Dir ? "" : VoiceTranscript.Time(s.Seconds);
                if (!same)
                {
                    ListViewItem it = new ListViewItem(new string[] { When(s), length, states[i] });
                    it.Tag = s.Dir;
                    _lv.Items.Add(it);
                }
                else
                {
                    if (_lv.Items[i].SubItems[1].Text != length) _lv.Items[i].SubItems[1].Text = length;
                    if (_lv.Items[i].SubItems[2].Text != states[i]) _lv.Items[i].SubItems[2].Text = states[i];
                }
                if (_lv.Items[i].Selected != (s.Dir == _sel)) _lv.Items[i].Selected = s.Dir == _sel;
            }
            _lv.EndUpdate();
            _loading = false;
        }

        private void RefreshText()
        {
            VoiceSession s = Selected();
            bool recording = s != null && _host.Recording != null && _host.Recording.Dir == s.Dir;
            bool working = s != null && _host.Transcribing != null && _host.Transcribing.Dir == s.Dir;
            bool done = s != null && s.State == VoiceSession.Done && !working;
            _btnText.Visible = s != null && !recording && !working && _host.Installed && !_host.InUse(s.Dir);
            _btnText.Text = done ? Tr.S("Заново", "Again") : s != null && s.State == VoiceSession.Failed ? Tr.S("Повторить", "Retry") : Tr.S("Расшифровать", "Transcribe");
            _btnText.Width = Px(done ? 80 : 140);
            string role = done ? "button" : "primary";      // у готового текста главное действие — открыть его
            if ((string)_btnText.Tag != role) { _btnText.Tag = role; TvUi.Recolor(_btnText.Parent, _t); }
            _btnStopText.Visible = working;
            _btnOpen.Visible = _btnCopy.Visible = done;
            _btnNames.Visible = done && _shown != null && _shown.Count > 0;
            _btnFolder.Visible = s != null;
            _btnDelete.Visible = s != null && !_host.InUse(s.Dir);
            _barText.Visible = working;
            _barText.Value = (float)_host.Fraction;
            _lblTitle.Text = s == null ? Tr.S("Текст разговора", "Conversation text") : Tr.S("Разговор ", "Conversation ") + When(s);
            _lblSub.Text = s == null ? "" : Subtitle(s, recording, working, done);

            List<VoicePhrase> live = recording ? _host.LivePhrases : null;
            string sig = s == null ? "none" : s.Dir + "|" + s.State + "|" + recording + "|" + working + "|" + (live != null ? live.Count : 0) + "|" + _host.Installed;
            if (done) foreach (KeyValuePair<string, string> n in s.Names) sig += "|" + n.Key + "=" + n.Value;
            if (sig == _textSig) return;
            _textSig = sig;
            _shown = done ? VoiceTranscript.Load(s.TranscriptPath) : live;
            _btnNames.Visible = done && _shown != null && _shown.Count > 0;
            if (_shown != null && _shown.Count > 0)
            {
                _text.Rtf = VoiceText.Rtf(_shown, delegate(string v) { return v == "s" ? Tr.S("Собеседники", "Others") : s.NameOf(v); }, _t);
                if (live != null) { _text.SelectionStart = _text.TextLength; _text.ScrollToCaret(); }
                return;
            }
            _text.Clear();
            _text.ForeColor = _t.Subtle;
            _text.Text = Hint(s, recording, working, done);
        }

        private string Subtitle(VoiceSession s, bool recording, bool working, bool done)
        {
            if (recording) return Tr.S("Черновик по ходу разговора; кто из собеседников говорил, станет видно после остановки.", "A live draft; who said what is worked out after you stop.");
            if (working) return (_host.Stage == "voices" ? Tr.S("Различаю голоса", "Telling the voices apart") : Tr.S("Распознаю речь", "Recognising speech")) + " — " + (int)(_host.Fraction * 100) + " %";
            if (s.State == VoiceSession.Failed) return Tr.S("Не расшифровано: ", "Not transcribed: ") + s.Error;
            string t = Tr.S("Длительность ", "Length ") + VoiceTranscript.Time(s.Seconds);
            if (done && s.Error.Length > 0) return s.Error;
            return done ? t : t + Tr.S(" · текста пока нет", " · no text yet");
        }

        private string Hint(VoiceSession s, bool recording, bool working, bool done)
        {
            if (s == null) return Tr.S("Нажмите «Начать запись». Запишутся ваш микрофон и то, что звучит в колонках или наушниках, а после остановки появится текст: кто, когда и что сказал.",
                                       "Press “Start recording”. Your microphone and whatever plays in the speakers or headphones are recorded, and after you stop you get the text: who said what and when.");
            if (recording) return !_host.Installed ? Tr.S("Текст появится после установки моделей — запись их дождётся.", "The text appears once the models are installed — the recording will wait.")
                                : _host.Settings.LiveText ? Tr.S("Слушаю…", "Listening…") : Tr.S("Текст появится после остановки.", "The text appears after you stop.");
            if (working) return "";
            if (done) return _shown == null ? Tr.S("Расшифровка не читается — нажмите «Заново».", "The transcript cannot be read — press “Again”.") : Tr.S("Речи не найдено.", "No speech found.");
            return _host.Installed ? Tr.S("Нажмите «Расшифровать», чтобы получить текст.", "Press “Transcribe” to get the text.") : Tr.S("Установите модели речи — и запись расшифруется.", "Install the speech models and this recording will be transcribed.");
        }
    }
}
