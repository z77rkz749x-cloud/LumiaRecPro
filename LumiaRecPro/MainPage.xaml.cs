using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using LumiaRecPro.Models;
using LumiaRecPro.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation.Metadata;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Navigation;

namespace LumiaRecPro
{
    public sealed partial class MainPage : Page
    {
        private RecorderSettings _settings;
        private readonly RecordingSessionManager _session = RecordingSessionManager.Instance;
        private readonly ObservableCollection<RecordingItem> _recordings = new ObservableCollection<RecordingItem>();

        private RecordingItem _selectedRecording;
        private IRandomAccessStream _previewStream;
        private CancellationTokenSource _trimCts;
        private DispatcherTimer _saveDebounceTimer;
        private bool _isUiSyncing = true;
        private bool _isDiagnosticsRunning;
        private bool _isTrimming;
        private bool _isPulseActive;
        private bool _isCmdReady;
        private bool _isStatusBarRecShown;

        public MainPage()
        {
            _isUiSyncing = true;
            _settings = RecorderSettings.Load();
            this.InitializeComponent();

            try
            {
                _saveDebounceTimer = new DispatcherTimer();
                _saveDebounceTimer.Interval = TimeSpan.FromMilliseconds(220);
                _saveDebounceTimer.Tick += SaveDebounceTimer_Tick;

                _session.Initialize(CuePlayerElement, Dispatcher);

                _session.TelemetryUpdated += Session_TelemetryUpdated;
                _session.RecordingCompleted += Session_RecordingCompleted;
                _session.ErrorOccurred += Session_ErrorOccurred;
                AppLogger.LogUpdated += AppLogger_LogUpdated;

                RecordingsListView.ItemsSource = _recordings;
                LoopbackCommandBox.Text = _session.Telnet.GetLoopbackExemptionCommand();

                try
                {
                    DataTransferManager.GetForCurrentView().DataRequested += MainPage_DataRequested;
                }
                catch
                {
                    // Ignore if DataTransferManager is unavailable in host context.
                }

                SyncAllControlsFromSettings();
                RefreshLogView();
            }
            catch (Exception ex)
            {
                _isUiSyncing = false;
                AppLogger.Error("Ошибка инициализации MainPage", ex);
            }
        }

        protected override async void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);

            try
            {
                Window.Current.Activated += CurrentWindow_Activated;

#if HAS_WINDOWS_MOBILE
                if (ApiInformation.IsTypePresent("Windows.Phone.UI.Input.HardwareButtons"))
                {
                    Windows.Phone.UI.Input.HardwareButtons.BackPressed += HardwareButtons_BackPressed;
                }
#endif

                bool reattached = await _session.TryReattachActiveSessionAsync();
                if (!reattached)
                {
                    await CheckPendingRecoveryAsync();
                }
                await RefreshLibraryAsync();
                var unused = RunDiagnosticsAsync(true);

                string arg = !string.IsNullOrEmpty(App.PendingToastArgument)
                    ? App.PendingToastArgument
                    : (e != null ? e.Parameter as string : null);

                if (!string.IsNullOrEmpty(arg))
                {
                    App.PendingToastArgument = null;
                    HandleToastAction(arg);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Error("Ошибка при открытии MainPage", ex);
            }
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            base.OnNavigatedFrom(e);

            Window.Current.Activated -= CurrentWindow_Activated;

#if HAS_WINDOWS_MOBILE
            if (ApiInformation.IsTypePresent("Windows.Phone.UI.Input.HardwareButtons"))
            {
                Windows.Phone.UI.Input.HardwareButtons.BackPressed -= HardwareButtons_BackPressed;
            }
#endif
        }

        private void CurrentWindow_Activated(object sender, WindowActivatedEventArgs e)
        {
            if (e.WindowActivationState == CoreWindowActivationState.Deactivated)
            {
                return;
            }

            if (!_isCmdReady)
            {
                var unused = RunDiagnosticsAsync(true);
            }

            if (_session.State == RecorderState.Recording)
            {
                _session.ForceTelemetryRefresh();
            }
            else
            {
                var unusedReattach = _session.TryReattachActiveSessionAsync();
            }
        }

#if HAS_WINDOWS_MOBILE
        private void HardwareButtons_BackPressed(object sender, Windows.Phone.UI.Input.BackPressedEventArgs e)
        {
            if (CountdownOverlayGrid.Visibility == Visibility.Visible)
            {
                _session.CancelCountdown();
                e.Handled = true;
                return;
            }

            if (PlayerOverlayGrid.Visibility == Visibility.Visible)
            {
                ClosePlayerOverlay();
                e.Handled = true;
            }
        }
#endif

        public async void HandleToastAction(string argument)
        {
            if (string.IsNullOrEmpty(argument))
            {
                return;
            }

            if (argument.IndexOf("stop_recording", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                MainPivot.SelectedIndex = 0;
                await _session.StopRecordingAsync();
            }
            else if (argument.IndexOf("open_library", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                MainPivot.SelectedIndex = 1;
                await RefreshLibraryAsync();
            }
        }

        private async Task CheckPendingRecoveryAsync()
        {
            int count = await _session.GetPendingRecoveryFrameCountAsync();
            if (count > 0)
            {
                bool isNativeVideo = await _session.HasPendingNativeVideoAsync();
                RecoveryText.Text = isNativeVideo
                    ? "Найдено несохранённое MP4-видео от прошлой сессии. Сохранить в Галерею?"
                    : string.Format(
                        CultureInfo.InvariantCulture,
                        "Найдено {0} несохранённых кадров от прошлой сессии. Собрать из них MP4?",
                        count);
                RecoveryBanner.Visibility = Visibility.Visible;
            }
            else
            {
                RecoveryBanner.Visibility = Visibility.Collapsed;
            }
        }

        private void SyncAllControlsFromSettings()
        {
            _isUiSyncing = true;
            try
            {
                ProfileSummaryText.Text = _settings.GetSummaryText();
                UpdateIdleTelemetryAudioCell();

                QuickMicToggle.IsOn = _settings.RecordMicrophone;
                QuickToastToggle.IsOn = _settings.ShowNotifications;
                SelectComboByTag(QuickResolutionCombo, ((int)_settings.Resolution).ToString(CultureInfo.InvariantCulture));
                SelectComboByTag(QuickFpsCombo, _settings.TargetFps.ToString(CultureInfo.InvariantCulture), false);
                SelectComboByTag(QuickCountdownCombo, _settings.CountdownSeconds.ToString(CultureInfo.InvariantCulture));
                SelectComboByTag(QuickEngineCombo, ((int)_settings.CaptureMode).ToString(CultureInfo.InvariantCulture));

                SelectComboByTag(SetResolutionCombo, ((int)_settings.Resolution).ToString(CultureInfo.InvariantCulture));
                SelectComboByTag(SetTimingCombo, ((int)_settings.TimingMode).ToString(CultureInfo.InvariantCulture));
                SetFpsSlider.Value = _settings.TargetFps;
                SetFpsValueText.Text = string.Format(CultureInfo.InvariantCulture, "{0} FPS", _settings.TargetFps);

                SetBitrateSlider.Value = _settings.BitrateMbps;
                SetBitrateValueText.Text = string.Format(CultureInfo.InvariantCulture, "{0} Мбит/с", _settings.BitrateMbps);

                SelectComboByTag(SetSpeedCombo, _settings.SpeedMultiplier.ToString("0.0", CultureInfo.InvariantCulture));

                SetMicToggle.IsOn = _settings.RecordMicrophone;
                SelectComboByTag(SetAudioQualityCombo, ((int)_settings.AudioQuality).ToString(CultureInfo.InvariantCulture));
                SetVolumeSlider.Value = _settings.AudioVolumePercent;
                SetVolumeValueText.Text = string.Format(CultureInfo.InvariantCulture, "{0}%", _settings.AudioVolumePercent);

                SetFrameDelaySlider.Value = _settings.FrameDelaySeconds;
                SetFrameDelayText.Text = string.Format(CultureInfo.InvariantCulture, "{0} сек", _settings.FrameDelaySeconds);
                SelectComboByTag(SetMaxDurCombo, _settings.MaxDurationSeconds.ToString(CultureInfo.InvariantCulture));

                SetSoundCuesToggle.IsOn = _settings.EnableSoundCues;
                SetCleanupToggle.IsOn = _settings.AutoCleanupTempFrames;

                EndpointHostBox.Text = _settings.TelnetHost;
                EndpointPortBox.Text = _settings.TelnetPort.ToString(CultureInfo.InvariantCulture);
                EndpointPathBox.Text = _settings.ScreenCapturePath;
            }
            finally
            {
                _isUiSyncing = false;
            }
        }

        private static void SelectComboByTag(ComboBox combo, string tagValue, bool allowFallback = true)
        {
            if (combo == null || combo.Items == null)
            {
                return;
            }

            for (int i = 0; i < combo.Items.Count; i++)
            {
                var item = combo.Items[i] as ComboBoxItem;
                if (item != null && item.Tag != null && string.Equals(item.Tag.ToString(), tagValue, StringComparison.OrdinalIgnoreCase))
                {
                    combo.SelectedIndex = i;
                    return;
                }
            }

            if (allowFallback)
            {
                if (combo.Items.Count > 0 && combo.SelectedIndex < 0)
                {
                    combo.SelectedIndex = 0;
                }
            }
            else
            {
                combo.SelectedIndex = -1;
            }
        }

        private static string GetComboTag(ComboBox combo, string fallback)
        {
            if (combo == null)
            {
                return fallback;
            }
            var item = combo.SelectedItem as ComboBoxItem;
            if (item != null && item.Tag != null)
            {
                return item.Tag.ToString();
            }
            return fallback;
        }

        private void UpdateIdleTelemetryAudioCell()
        {
            if (TelemetryCell4Label != null)
            {
                TelemetryCell4Label.Text = "МИКРОФОН";
            }
            if (TelemetryAudioText != null && _settings != null)
            {
                TelemetryAudioText.Text = _settings.RecordMicrophone ? "Вкл" : "Выкл";
                TelemetryAudioText.Foreground = new SolidColorBrush(
                    _settings.RecordMicrophone
                        ? Color.FromArgb(255, 0, 230, 118)
                        : Color.FromArgb(255, 142, 155, 181));
            }
        }

        private void ApplySettingsAndSave()
        {
            if (_saveDebounceTimer != null)
            {
                _saveDebounceTimer.Stop();
            }
            _settings.Save();
            if (ProfileSummaryText != null)
            {
                ProfileSummaryText.Text = _settings.GetSummaryText();
            }
            if (_session.State != RecorderState.Recording)
            {
                UpdateIdleTelemetryAudioCell();
            }
        }

        private void ApplySettingsDebounced()
        {
            if (ProfileSummaryText != null)
            {
                ProfileSummaryText.Text = _settings.GetSummaryText();
            }
            if (_saveDebounceTimer != null)
            {
                _saveDebounceTimer.Stop();
                _saveDebounceTimer.Start();
            }
            else
            {
                _settings.Save();
            }
        }

        private void SaveDebounceTimer_Tick(object sender, object e)
        {
            if (_saveDebounceTimer != null)
            {
                _saveDebounceTimer.Stop();
            }
            if (_settings != null)
            {
                _settings.Save();
            }
        }

        // --- Session Events ---

        private void Session_TelemetryUpdated(object sender, CaptureTelemetry t)
        {
            if (t == null)
            {
                return;
            }

            if (t.State == RecorderState.Countdown)
            {
                CountdownTitleText.Text = !string.IsNullOrEmpty(t.StatusMessage) ? t.StatusMessage.ToUpperInvariant() : "ПОДГОТОВКА";
                CountdownBigNumberText.Text = t.CountdownRemaining.ToString(CultureInfo.InvariantCulture);
                CountdownOverlayGrid.Visibility = Visibility.Visible;
            }
            else
            {
                CountdownOverlayGrid.Visibility = Visibility.Collapsed;
            }

            if (t.State == RecorderState.Recording)
            {
                SetPulseActive(true);
                ShutterRecLabel.Visibility = Visibility.Collapsed;
                ShutterStopSquare.Visibility = Visibility.Visible;
                ShutterButton.IsEnabled = true;
                QuickShotButton.IsEnabled = false;
                QuickBurstButton.IsEnabled = false;
                StateBadgeText.Text = "ЗАПИСЬ";
                StateBadgeText.Foreground = new SolidColorBrush(Color.FromArgb(255, 229, 57, 53));

                string compactTimer = FormatCompactTimer(t.Elapsed);
                UpdateTopBarRecordingIndicator(true, compactTimer, t.EffectiveFps);

                TimerText.Text = FormatTimer(t.Elapsed);
                TelemetryFramesText.Text = t.FrameCount.ToString(CultureInfo.InvariantCulture);
                TelemetryFpsText.Text = string.Format(CultureInfo.InvariantCulture, "{0:0.0}", t.EffectiveFps);
                TelemetryBufferText.Text = string.Format(CultureInfo.InvariantCulture, "{0:0.0} МБ", t.BufferMegabytes);

                if (!string.IsNullOrEmpty(t.ActiveResolutionText))
                {
                    TelemetryCell4Label.Text = t.IsAudioRecording ? "ПОТОК + МИК" : "ПОТОК";
                    TelemetryAudioText.Text = string.IsNullOrEmpty(t.EngineTierText)
                        ? t.ActiveResolutionText
                        : string.Format(CultureInfo.InvariantCulture, "{0} {1}", t.ActiveResolutionText, t.EngineTierText);
                    TelemetryAudioText.Foreground = new SolidColorBrush(Color.FromArgb(255, 0, 230, 118));
                }
                else
                {
                    TelemetryCell4Label.Text = "МИКРОФОН";
                    TelemetryAudioText.Text = t.IsAudioRecording ? "Запись" : (_settings.RecordMicrophone ? "Недост." : "Выкл");
                }

                RecorderHintText.Text = t.StatusMessage ?? "Идёт запись экрана...";
                EncodingProgressCard.Visibility = Visibility.Collapsed;
            }
            else if (t.State == RecorderState.Stopping)
            {
                SetPulseActive(false);
                UpdateTopBarRecordingIndicator(false, "00:00", 0.0);
                ShutterButton.IsEnabled = false;
                StateBadgeText.Text = "СТОП";
                StateBadgeText.Foreground = new SolidColorBrush(Color.FromArgb(255, 255, 179, 0));
                RecorderHintText.Text = t.StatusMessage ?? "Завершение...";
            }
            else if (t.State == RecorderState.Encoding)
            {
                SetPulseActive(false);
                UpdateTopBarRecordingIndicator(false, "00:00", 0.0);
                ShutterButton.IsEnabled = false;
                QuickShotButton.IsEnabled = false;
                QuickBurstButton.IsEnabled = false;
                StateBadgeText.Text = "MP4";
                StateBadgeText.Foreground = new SolidColorBrush(Color.FromArgb(255, 0, 200, 255));
                EncodingProgressCard.Visibility = Visibility.Visible;
                EncodingProgressBar.Value = t.EncodingProgress;
                EncodingPercentText.Text = string.Format(CultureInfo.InvariantCulture, "{0:0}%", t.EncodingProgress);
                EncodingStageText.Text = !string.IsNullOrEmpty(t.StatusMessage)
                    ? t.StatusMessage
                    : (t.EncodingProgress < 35.0 ? "Подготовка кадров..." : "Рендеринг H.264 MP4...");
                RecorderHintText.Text = t.StatusMessage ?? "Идёт сборка видео...";
            }
            else
            {
                SetPulseActive(false);
                UpdateTopBarRecordingIndicator(false, "00:00", 0.0);
                ShutterRecLabel.Visibility = Visibility.Visible;
                ShutterStopSquare.Visibility = Visibility.Collapsed;
                ShutterButton.IsEnabled = true;
                QuickShotButton.IsEnabled = true;
                QuickBurstButton.IsEnabled = true;
                EncodingProgressCard.Visibility = Visibility.Collapsed;
                StateBadgeText.Text = "ГОТОВ";
                StateBadgeText.Foreground = new SolidColorBrush(Color.FromArgb(255, 0, 230, 118));
                UpdateIdleTelemetryAudioCell();
                if (!string.IsNullOrEmpty(t.StatusMessage))
                {
                    RecorderHintText.Text = t.StatusMessage;
                }
            }
        }

        private async void UpdateTopBarRecordingIndicator(bool isRecording, string compactTimer, double fps)
        {
            if (HeaderRecPill != null)
            {
                HeaderRecPill.Visibility = isRecording ? Visibility.Visible : Visibility.Collapsed;
            }
            if (HeaderRecTimeText != null && isRecording)
            {
                HeaderRecTimeText.Text = "REC " + (compactTimer ?? "00:00");
            }

#if HAS_WINDOWS_MOBILE
            if (ApiInformation.IsTypePresent("Windows.UI.ViewManagement.StatusBar"))
            {
                try
                {
                    var statusBar = StatusBar.GetForCurrentView();
                    if (statusBar == null)
                    {
                        return;
                    }

                    if (isRecording)
                    {
                        statusBar.BackgroundColor = Color.FromArgb(255, 165, 22, 26);
                        statusBar.BackgroundOpacity = 1.0;
                        statusBar.ForegroundColor = Colors.White;
                        statusBar.ProgressIndicator.ProgressValue = 0;
                        statusBar.ProgressIndicator.Text = string.Format(
                            CultureInfo.InvariantCulture,
                            "● REC {0} • {1:0} FPS",
                            compactTimer ?? "00:00",
                            fps);

                        if (!_isStatusBarRecShown)
                        {
                            _isStatusBarRecShown = true;
                            await statusBar.ProgressIndicator.ShowAsync();
                        }
                    }
                    else if (_isStatusBarRecShown)
                    {
                        _isStatusBarRecShown = false;
                        statusBar.BackgroundColor = Color.FromArgb(255, 9, 11, 16);
                        statusBar.BackgroundOpacity = 1.0;
                        statusBar.ForegroundColor = Color.FromArgb(255, 220, 230, 245);
                        await statusBar.ProgressIndicator.HideAsync();
                    }
                }
                catch
                {
                    // Ignore StatusBar update errors.
                }
            }
#endif
        }

        private static string FormatCompactTimer(TimeSpan elapsed)
        {
            if (elapsed < TimeSpan.Zero)
            {
                elapsed = TimeSpan.Zero;
            }
            if (elapsed.TotalHours >= 1.0)
            {
                return elapsed.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);
            }
            return string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}", (int)elapsed.TotalMinutes, elapsed.Seconds);
        }

        private void SetPulseActive(bool active)
        {
            if (active == _isPulseActive)
            {
                return;
            }

            _isPulseActive = active;
            if (active)
            {
                RecordingPulseStoryboard.Begin();
            }
            else
            {
                RecordingPulseStoryboard.Stop();
                PulseRingEllipse.Opacity = 0;
            }
        }

        private async void Session_RecordingCompleted(object sender, StorageFile file)
        {
            RecoveryBanner.Visibility = Visibility.Collapsed;
            await RefreshLibraryAsync();
            if (file != null)
            {
                RecorderHintText.Text = "Сохранено: " + file.Name;
            }
        }

        private async void Session_ErrorOccurred(object sender, string message)
        {
            await ShowAlertAsync("Внимание", message);
        }

        private async void AppLogger_LogUpdated(object sender, EventArgs e)
        {
            await Dispatcher.RunAsync(CoreDispatcherPriority.Low, RefreshLogView);
        }

        private void RefreshLogView()
        {
            if (DiagLogBox != null)
            {
                DiagLogBox.Text = AppLogger.GetAllText();
            }
        }

        private static string FormatTimer(TimeSpan elapsed)
        {
            if (elapsed.TotalHours >= 1.0)
            {
                return elapsed.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);
            }
            int tenths = elapsed.Milliseconds / 100;
            return string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}.{2}", (int)elapsed.TotalMinutes, elapsed.Seconds, tenths);
        }

        // --- Recorder Tab Handlers ---

        private async void ShutterButton_Click(object sender, RoutedEventArgs e)
        {
            if (_session.State == RecorderState.Recording)
            {
                await _session.StopRecordingAsync();
            }
            else if (_session.State == RecorderState.Idle || _session.State == RecorderState.Error)
            {
                TimerText.Text = "00:00.0";
                TelemetryFramesText.Text = "0";
                TelemetryFpsText.Text = "0.0";
                TelemetryBufferText.Text = "0.0 МБ";
                await _session.StartRecordingAsync(_settings);
            }
        }

        private void CancelCountdownButton_Click(object sender, RoutedEventArgs e)
        {
            _session.CancelCountdown();
        }

        private void CancelEncodingButton_Click(object sender, RoutedEventArgs e)
        {
            _session.CancelEncoding();
        }

        private void PresetButton_Click(object sender, RoutedEventArgs e)
        {
            if (_session.State != RecorderState.Idle && _session.State != RecorderState.Error)
            {
                return;
            }

            var btn = sender as Button;
            string tag = btn != null && btn.Tag != null ? btn.Tag.ToString() : null;
            if (string.IsNullOrEmpty(tag))
            {
                return;
            }

            _settings.ApplyPreset(tag);
            _settings.Save();
            SyncAllControlsFromSettings();
            RecorderHintText.Text = "Применён пресет: " + _settings.GetSummaryText();
        }

        private void QuickMicToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (_isUiSyncing || _settings == null || QuickMicToggle == null || SetMicToggle == null) return;
            _settings.RecordMicrophone = QuickMicToggle.IsOn;
            _isUiSyncing = true;
            SetMicToggle.IsOn = _settings.RecordMicrophone;
            _isUiSyncing = false;
            ApplySettingsAndSave();
        }

        private void QuickToastToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (_isUiSyncing || _settings == null || QuickToastToggle == null) return;
            _settings.ShowNotifications = QuickToastToggle.IsOn;
            ApplySettingsAndSave();
        }

        private void QuickResolutionCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isUiSyncing || _settings == null || QuickResolutionCombo == null) return;
            int val;
            if (int.TryParse(GetComboTag(QuickResolutionCombo, "2"), NumberStyles.Integer, CultureInfo.InvariantCulture, out val))
            {
                _settings.Resolution = (ResolutionPreset)val;
                _isUiSyncing = true;
                SelectComboByTag(SetResolutionCombo, val.ToString(CultureInfo.InvariantCulture));
                _isUiSyncing = false;
                ApplySettingsAndSave();
            }
        }

        private void QuickFpsCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isUiSyncing || _settings == null || QuickFpsCombo == null) return;
            int val;
            if (int.TryParse(GetComboTag(QuickFpsCombo, "60"), NumberStyles.Integer, CultureInfo.InvariantCulture, out val))
            {
                _settings.TargetFps = val;
                _isUiSyncing = true;
                if (SetFpsSlider != null) SetFpsSlider.Value = val;
                if (SetFpsValueText != null) SetFpsValueText.Text = string.Format(CultureInfo.InvariantCulture, "{0} FPS", val);
                _isUiSyncing = false;
                ApplySettingsAndSave();
            }
        }

        private void QuickCountdownCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isUiSyncing || _settings == null || QuickCountdownCombo == null) return;
            int val;
            if (int.TryParse(GetComboTag(QuickCountdownCombo, "3"), NumberStyles.Integer, CultureInfo.InvariantCulture, out val))
            {
                _settings.CountdownSeconds = val;
                ApplySettingsAndSave();
            }
        }

        private void QuickEngineCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isUiSyncing || _settings == null || QuickEngineCombo == null) return;
            int val;
            if (int.TryParse(GetComboTag(QuickEngineCombo, "0"), NumberStyles.Integer, CultureInfo.InvariantCulture, out val))
            {
                _settings.CaptureMode = (CaptureEngineMode)val;
                ApplySettingsAndSave();
                var unused = RunDiagnosticsAsync(true);
            }
        }

        private async void QuickShotButton_Click(object sender, RoutedEventArgs e)
        {
            await _session.TakeScreenshotsAsync(_settings, 1, _settings.ScreenshotDelaySeconds);
        }

        private async void QuickBurstButton_Click(object sender, RoutedEventArgs e)
        {
            await _session.TakeScreenshotsAsync(_settings, 5, _settings.ScreenshotDelaySeconds);
        }

        private async void RecoverSessionButton_Click(object sender, RoutedEventArgs e)
        {
            RecoveryBanner.Visibility = Visibility.Collapsed;
            await _session.RecoverPendingSessionAsync(_settings);
        }

        private async void DiscardSessionButton_Click(object sender, RoutedEventArgs e)
        {
            RecoveryBanner.Visibility = Visibility.Collapsed;
            await _session.DiscardPendingSessionAsync();
        }

        // --- Settings Tab Handlers ---

        private void SettingsControl_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_isUiSyncing || _settings == null) return;

            int resVal;
            if (SetResolutionCombo != null && int.TryParse(GetComboTag(SetResolutionCombo, "2"), NumberStyles.Integer, CultureInfo.InvariantCulture, out resVal))
            {
                _settings.Resolution = (ResolutionPreset)resVal;
                _isUiSyncing = true;
                SelectComboByTag(QuickResolutionCombo, resVal.ToString(CultureInfo.InvariantCulture));
                _isUiSyncing = false;
            }

            int timingVal;
            if (SetTimingCombo != null && int.TryParse(GetComboTag(SetTimingCombo, "0"), NumberStyles.Integer, CultureInfo.InvariantCulture, out timingVal))
            {
                _settings.TimingMode = (TimingMode)timingVal;
            }

            double speedVal;
            if (SetSpeedCombo != null && double.TryParse(GetComboTag(SetSpeedCombo, "1.0"), NumberStyles.Float, CultureInfo.InvariantCulture, out speedVal))
            {
                _settings.SpeedMultiplier = speedVal;
            }

            int audioVal;
            if (SetAudioQualityCombo != null && int.TryParse(GetComboTag(SetAudioQualityCombo, "0"), NumberStyles.Integer, CultureInfo.InvariantCulture, out audioVal))
            {
                _settings.AudioQuality = (AudioQualityPreset)audioVal;
            }

            int maxDurVal;
            if (SetMaxDurCombo != null && int.TryParse(GetComboTag(SetMaxDurCombo, "0"), NumberStyles.Integer, CultureInfo.InvariantCulture, out maxDurVal))
            {
                _settings.MaxDurationSeconds = maxDurVal;
            }

            ApplySettingsAndSave();
        }

        private void SettingsSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            if (_isUiSyncing || _settings == null ||
                SetFpsSlider == null || SetBitrateSlider == null || SetVolumeSlider == null || SetFrameDelaySlider == null ||
                SetFpsValueText == null || SetBitrateValueText == null || SetVolumeValueText == null || SetFrameDelayText == null)
            {
                return;
            }

            _settings.TargetFps = (int)Math.Round(SetFpsSlider.Value);
            SetFpsValueText.Text = string.Format(CultureInfo.InvariantCulture, "{0} FPS", _settings.TargetFps);

            _isUiSyncing = true;
            SelectComboByTag(QuickFpsCombo, _settings.TargetFps.ToString(CultureInfo.InvariantCulture), false);
            _isUiSyncing = false;

            _settings.BitrateMbps = (int)Math.Round(SetBitrateSlider.Value);
            SetBitrateValueText.Text = string.Format(CultureInfo.InvariantCulture, "{0} Мбит/с", _settings.BitrateMbps);

            _settings.AudioVolumePercent = (int)Math.Round(SetVolumeSlider.Value);
            SetVolumeValueText.Text = string.Format(CultureInfo.InvariantCulture, "{0}%", _settings.AudioVolumePercent);

            _settings.FrameDelaySeconds = (int)Math.Round(SetFrameDelaySlider.Value);
            SetFrameDelayText.Text = string.Format(CultureInfo.InvariantCulture, "{0} сек", _settings.FrameDelaySeconds);

            ApplySettingsDebounced();
        }

        private void SettingsToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (_isUiSyncing || _settings == null || SetMicToggle == null || QuickMicToggle == null || SetSoundCuesToggle == null || SetCleanupToggle == null) return;

            _settings.RecordMicrophone = SetMicToggle.IsOn;
            _isUiSyncing = true;
            QuickMicToggle.IsOn = _settings.RecordMicrophone;
            _isUiSyncing = false;

            _settings.EnableSoundCues = SetSoundCuesToggle.IsOn;
            _settings.AutoCleanupTempFrames = SetCleanupToggle.IsOn;

            ApplySettingsAndSave();
        }

        private async void ClearTempFramesButton_Click(object sender, RoutedEventArgs e)
        {
            if (_session.State != RecorderState.Idle)
            {
                await ShowAlertAsync("Занято", "Останови активную запись или кодирование перед очисткой буфера.");
                return;
            }

            await _session.DiscardPendingSessionAsync();
            RecoveryBanner.Visibility = Visibility.Collapsed;
            await ShowAlertAsync("Готово", "Временный буфер кадров очищен.");
        }

        private async void ResetDefaultsButton_Click(object sender, RoutedEventArgs e)
        {
            _settings.ResetToDefaults();
            _settings.Save();
            SyncAllControlsFromSettings();
            await ShowAlertAsync("Сброшено", "Восстановлены стандартные студийные настройки.");
        }

        // --- Gallery & Studio Trimmer ---

        private async void MainPivot_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isUiSyncing || MainPivot == null) return;
            if (MainPivot.SelectedIndex == 1)
            {
                await RefreshLibraryAsync();
            }
        }

        private async void RefreshLibraryButton_Click(object sender, RoutedEventArgs e)
        {
            await RefreshLibraryAsync();
        }

        private async Task RefreshLibraryAsync()
        {
            try
            {
                List<RecordingItem> list = await _session.Library.LoadRecordingsAsync(Dispatcher);
                _recordings.Clear();
                ulong totalBytes = 0;

                for (int i = 0; i < list.Count; i++)
                {
                    _recordings.Add(list[i]);
                    totalBytes += list[i].SizeBytes;
                }

                EmptyLibraryCard.Visibility = _recordings.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                LibrarySummaryText.Text = _recordings.Count == 0
                    ? "Нет файлов"
                    : string.Format(
                        CultureInfo.InvariantCulture,
                        "Записей: {0} • Общий размер: {1}",
                        _recordings.Count,
                        VideoLibraryService.FormatSize(totalBytes));
            }
            catch (Exception ex)
            {
                AppLogger.Error("Не удалось загрузить галерею", ex);
                LibrarySummaryText.Text = "Ошибка чтения библиотеки Видео";
            }
        }

        private async void RecordingsListView_ItemClick(object sender, ItemClickEventArgs e)
        {
            var item = e.ClickedItem as RecordingItem;
            if (item == null)
            {
                return;
            }
            await OpenPlayerOverlayAsync(item);
        }

        private async Task OpenPlayerOverlayAsync(RecordingItem item)
        {
            ClosePreviewStream();
            _selectedRecording = item;

            PlayerTitleText.Text = item.DisplayName;
            PlayerMetaText.Text = item.MetaLine;
            TrimProgressBar.Visibility = Visibility.Collapsed;
            SaveTrimButton.IsEnabled = true;

            double totalSec = Math.Max(1.0, item.Duration.TotalSeconds);
            _isUiSyncing = true;
            try
            {
                TrimStartSlider.Minimum = 0;
                TrimStartSlider.Maximum = totalSec;
                TrimStartSlider.Value = 0;

                TrimEndSlider.Minimum = 0;
                TrimEndSlider.Maximum = totalSec;
                TrimEndSlider.Value = totalSec;

                TrimStartLabel.Text = "00:00";
                TrimEndLabel.Text = VideoLibraryService.FormatDuration(TimeSpan.FromSeconds(totalSec));
            }
            finally
            {
                _isUiSyncing = false;
            }

            try
            {
                _previewStream = await item.File.OpenReadAsync();
                PreviewMediaElement.SetSource(_previewStream, item.File.ContentType);
            }
            catch (Exception ex)
            {
                AppLogger.Error("Ошибка открытия видео в плеере", ex);
            }

            PlayerOverlayGrid.Visibility = Visibility.Visible;
        }

        private void ClosePlayerButton_Click(object sender, RoutedEventArgs e)
        {
            ClosePlayerOverlay();
        }

        private void ClosePlayerOverlay()
        {
            if (_trimCts != null && !_trimCts.IsCancellationRequested)
            {
                _trimCts.Cancel();
            }
            PreviewMediaElement.Stop();
            ClosePreviewStream();
            PlayerOverlayGrid.Visibility = Visibility.Collapsed;
            _selectedRecording = null;
        }

        private void ClosePreviewStream()
        {
            if (_previewStream != null)
            {
                try
                {
                    _previewStream.Dispose();
                }
                catch
                {
                    // Ignore dispose race.
                }
                _previewStream = null;
            }
        }

        private void TrimSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            if (_isUiSyncing || TrimStartSlider == null || TrimEndSlider == null || TrimStartLabel == null || TrimEndLabel == null)
            {
                return;
            }

            _isUiSyncing = true;
            try
            {
                double maxSec = TrimEndSlider.Maximum;
                double minGap = Math.Min(0.5, maxSec * 0.25);

                if (sender == TrimStartSlider && TrimStartSlider.Value > TrimEndSlider.Value - minGap)
                {
                    TrimStartSlider.Value = Math.Max(0.0, TrimEndSlider.Value - minGap);
                }
                else if (sender == TrimEndSlider && TrimEndSlider.Value < TrimStartSlider.Value + minGap)
                {
                    TrimEndSlider.Value = Math.Min(maxSec, TrimStartSlider.Value + minGap);
                }

                TrimStartLabel.Text = VideoLibraryService.FormatDuration(TimeSpan.FromSeconds(TrimStartSlider.Value));
                TrimEndLabel.Text = VideoLibraryService.FormatDuration(TimeSpan.FromSeconds(TrimEndSlider.Value));
            }
            finally
            {
                _isUiSyncing = false;
            }
        }

        private async void SaveTrimButton_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedRecording == null || _isTrimming)
            {
                return;
            }

            _isTrimming = true;
            SaveTrimButton.IsEnabled = false;
            TrimProgressBar.Value = 0;
            TrimProgressBar.Visibility = Visibility.Visible;
            _trimCts = new CancellationTokenSource();

            try
            {
                double totalSec = Math.Max(1.0, _selectedRecording.Duration.TotalSeconds);
                TimeSpan start = TimeSpan.FromSeconds(TrimStartSlider.Value);
                TimeSpan endTrim = TimeSpan.FromSeconds(Math.Max(0.0, totalSec - TrimEndSlider.Value));

                StorageFolder folder = await _session.Library.GetOrCreateVideosFolderAsync();
                var progress = new Progress<double>(pct =>
                {
                    TrimProgressBar.Value = pct;
                });

                StorageFile trimmed = await _session.Encoder.TrimVideoAsync(
                    _selectedRecording.File,
                    folder,
                    start,
                    endTrim,
                    progress,
                    _trimCts.Token);

                await RefreshLibraryAsync();
                await ShowAlertAsync("Обрезка готова", "Сохранена копия: " + trimmed.Name);
            }
            catch (OperationCanceledException)
            {
                AppLogger.Warn("Обрезка видео отменена.");
            }
            catch (Exception ex)
            {
                AppLogger.Error("Ошибка обрезки видео", ex);
                await ShowAlertAsync("Ошибка", ex.Message);
            }
            finally
            {
                if (_trimCts != null)
                {
                    _trimCts.Dispose();
                    _trimCts = null;
                }
                TrimProgressBar.Visibility = Visibility.Collapsed;
                SaveTrimButton.IsEnabled = true;
                _isTrimming = false;
            }
        }

        private async void RenameVideoButton_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedRecording == null)
            {
                return;
            }

            var inputBox = new TextBox
            {
                Text = _selectedRecording.DisplayName,
                Margin = new Thickness(0, 8, 0, 0)
            };

            var dialog = new ContentDialog
            {
                Title = "Переименовать запись",
                Content = inputBox,
                PrimaryButtonText = "Сохранить",
                SecondaryButtonText = "Отмена"
            };

            ContentDialogResult result = await dialog.ShowAsync();
            if (result == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(inputBox.Text))
            {
                try
                {
                    PreviewMediaElement.Stop();
                    ClosePreviewStream();
                    await _session.Library.RenameAsync(_selectedRecording, inputBox.Text);
                    PlayerTitleText.Text = _selectedRecording.DisplayName;
                    _previewStream = await _selectedRecording.File.OpenReadAsync();
                    PreviewMediaElement.SetSource(_previewStream, _selectedRecording.File.ContentType);
                }
                catch (Exception ex)
                {
                    await ShowAlertAsync("Ошибка переименования", ex.Message);
                }
            }
        }

        private void ShareVideoButton_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedRecording == null)
            {
                return;
            }

            try
            {
                DataTransferManager.ShowShareUI();
            }
            catch (Exception ex)
            {
                AppLogger.Error("Не удалось открыть меню Поделиться", ex);
            }
        }

        private void MainPage_DataRequested(DataTransferManager sender, DataRequestedEventArgs args)
        {
            if (_selectedRecording == null || _selectedRecording.File == null)
            {
                return;
            }

            DataPackage requestData = args.Request.Data;
            requestData.Properties.Title = _selectedRecording.DisplayName;
            requestData.Properties.Description = "Запись экрана из LumiaRec Pro";
            requestData.SetStorageItems(new IStorageItem[] { _selectedRecording.File });
        }

        private async void OpenExternalVideoButton_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedRecording == null)
            {
                return;
            }

            PreviewMediaElement.Stop();
            await _session.Library.OpenExternallyAsync(_selectedRecording);
        }

        private async void DeleteVideoButton_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedRecording == null)
            {
                return;
            }

            var dialog = new ContentDialog
            {
                Title = "Удалить запись?",
                Content = string.Format(CultureInfo.InvariantCulture, "Файл «{0}» будет удалён с устройства.", _selectedRecording.FileName),
                PrimaryButtonText = "Удалить",
                SecondaryButtonText = "Отмена"
            };

            ContentDialogResult result = await dialog.ShowAsync();
            if (result == ContentDialogResult.Primary)
            {
                RecordingItem target = _selectedRecording;
                ClosePlayerOverlay();
                try
                {
                    await _session.Library.DeleteAsync(target);
                    await RefreshLibraryAsync();
                }
                catch (Exception ex)
                {
                    await ShowAlertAsync("Ошибка удаления", ex.Message);
                }
            }
        }

        // --- CMD / Diagnostics Handlers ---

        private void HeaderStatusButton_Click(object sender, RoutedEventArgs e)
        {
            MainPivot.SelectedIndex = 3;
        }

        private async void RunDiagnosticsButton_Click(object sender, RoutedEventArgs e)
        {
            await RunDiagnosticsAsync(false);
        }

        private async Task RunDiagnosticsAsync(bool silent)
        {
            if (_isDiagnosticsRunning)
            {
                return;
            }

            CaptureEngineMode effectiveMode = _session.ResolveEffectiveEngineMode(_settings);
            if (silent &&
                (effectiveMode == CaptureEngineMode.WindowsGraphicsCapture ||
                 effectiveMode == CaptureEngineMode.MixedRealityCamera))
            {
                LoopbackCommandBox.Text = _session.Telnet.GetLoopbackExemptionCommand();
                CmdSetupBanner.Visibility = Visibility.Collapsed;
                _isCmdReady = true;

                string devName = PlatformHelper.GetFriendlyDeviceName();
                string archName = PlatformHelper.GetProcessorArchitectureName();
                string statusPill = PlatformHelper.IsHolographic
                    ? "HoloLens MRC"
                    : (PlatformHelper.IsXbox
                        ? "Xbox готов"
                        : (effectiveMode == CaptureEngineMode.MixedRealityCamera ? "Камера / VR" : "ПК 60 FPS готов"));

                HeaderStatusText.Text = statusPill;
                HeaderStatusDot.Fill = new SolidColorBrush(Color.FromArgb(255, 0, 230, 118));

                DiagTelnetText.Text = "Не требуется (" + devName + ")";
                DiagTelnetText.Foreground = new SolidColorBrush(Color.FromArgb(255, 0, 230, 118));
                DiagScreenCapText.Text = PlatformHelper.IsWindowsGraphicsCaptureSupported() ? "WGC 60 FPS" : "MediaCapture";
                DiagScreenCapText.Foreground = new SolidColorBrush(Color.FromArgb(255, 0, 230, 118));
                if (DiagEngineText != null)
                {
                    DiagEngineText.Text = "Активен (" + archName + ")";
                    DiagEngineText.Foreground = new SolidColorBrush(Color.FromArgb(255, 0, 230, 118));
                }
                DiagDetailsText.Text = string.Format(
                    CultureInfo.InvariantCulture,
                    "Платформа: {0} ({1}) • Взлом/CMD не нужен. Мост CMD Injector нужен только на Windows 10 Mobile.",
                    devName,
                    archName);
                return;
            }

            _isDiagnosticsRunning = true;
            RunDiagnosticsButton.IsEnabled = false;
            HeaderStatusText.Text = "Проверка CMD...";
            HeaderStatusDot.Fill = new SolidColorBrush(Color.FromArgb(255, 255, 179, 0));

            try
            {
                DiagnosticResult res = await _session.Telnet.TestAndDiagnoseAsync(
                    _settings.TelnetHost,
                    _settings.TelnetPort,
                    _settings.ScreenCapturePath);

                if (res.ResolvedPort > 0 && res.ResolvedPort != _settings.TelnetPort)
                {
                    _settings.TelnetPort = res.ResolvedPort;
                    _settings.Save();
                    SyncAllControlsFromSettings();
                }

                if (!string.IsNullOrEmpty(res.ResolvedScreenCapturePath) &&
                    !string.Equals(res.ResolvedScreenCapturePath, _settings.ScreenCapturePath, StringComparison.OrdinalIgnoreCase))
                {
                    _settings.ScreenCapturePath = res.ResolvedScreenCapturePath;
                    _settings.Save();
                    SyncAllControlsFromSettings();
                }

                LoopbackCommandBox.Text = res.LoopbackCommand;

                string activeHost = !string.IsNullOrEmpty(res.ResolvedHost) ? res.ResolvedHost : _settings.TelnetHost;
                int activePort = res.ResolvedPort > 0 ? res.ResolvedPort : _settings.TelnetPort;
                DiagTelnetHostText.Text = string.Format(CultureInfo.InvariantCulture, "Telnet-мост ({0}:{1})", activeHost, activePort);

                DiagTelnetText.Text = res.TelnetConnected ? "Подключено" : "Нет ответа";
                DiagTelnetText.Foreground = new SolidColorBrush(
                    res.TelnetConnected
                        ? Color.FromArgb(255, 0, 230, 118)
                        : Color.FromArgb(255, 229, 57, 53));

                DiagScreenCapText.Text = res.ScreenCaptureFound ? "Найден" : "Не найден";
                DiagScreenCapText.Foreground = new SolidColorBrush(
                    res.ScreenCaptureFound
                        ? Color.FromArgb(255, 0, 230, 118)
                        : Color.FromArgb(255, 255, 179, 0));

                if (DiagEngineText != null)
                {
                    DiagEngineText.Text = res.NativeEngineBundled ? "Встроен" : "Отсутствует";
                    DiagEngineText.Foreground = new SolidColorBrush(
                        res.NativeEngineBundled
                            ? Color.FromArgb(255, 0, 230, 118)
                            : Color.FromArgb(255, 229, 57, 53));
                }

                DiagDetailsText.Text = res.Details;
                _isCmdReady = res.TelnetConnected && (res.NativeEngineBundled || res.ScreenCaptureFound);
                CmdSetupBanner.Visibility = _isCmdReady ? Visibility.Collapsed : Visibility.Visible;

                if (_isCmdReady)
                {
                    HeaderStatusText.Text = "CMD готов";
                    HeaderStatusDot.Fill = new SolidColorBrush(Color.FromArgb(255, 0, 230, 118));
                }
                else
                {
                    if (res.TelnetConnected && !res.NativeEngineBundled && !res.ScreenCaptureFound)
                    {
                        CmdBannerTitleText.Text = "ДВИЖОК ЗАХВАТА НЕ НАЙДЕН";
                        CmdBannerBodyText.Text = "Telnet подключился к CMD Injector, но не найдены ни LumiaCaptureEngine.exe, ни ScreenCapture.exe.";
                    }
                    else
                    {
                        CmdBannerTitleText.Text = "ТРЕБУЕТСЯ РАЗРЕШЕНИЕ CMD INJECTOR";
                        CmdBannerBodyText.Text = "Нажми кнопку ниже — команда Loopback скопируется сама и откроется CMD Injector (выполни её в Terminal один раз). Если уже выдало «OK.», полностью закрой и снова открой LumiaRec Pro.";
                    }

                    string reason = !string.IsNullOrEmpty(res.ErrorMessage) ? res.ErrorMessage : res.Details;
                    CmdBannerReasonText.Text = reason ?? string.Empty;
                    CmdBannerReasonText.Visibility = string.IsNullOrEmpty(reason) ? Visibility.Collapsed : Visibility.Visible;

                    HeaderStatusText.Text = "Нужен CMD";
                    HeaderStatusDot.Fill = new SolidColorBrush(Color.FromArgb(255, 229, 57, 53));
                    if (!silent && !string.IsNullOrEmpty(res.ErrorMessage))
                    {
                        await ShowAlertAsync("Диагностика CMD", res.ErrorMessage);
                    }
                }
            }
            finally
            {
                RunDiagnosticsButton.IsEnabled = true;
                _isDiagnosticsRunning = false;
            }
        }

        private void CopyLoopbackCommandButton_Click(object sender, RoutedEventArgs e)
        {
            CopyTextToClipboard(LoopbackCommandBox.Text);
            DiagDetailsText.Text = "Команда CheckNetIsolation скопирована в буфер обмена. Выполни её в терминале CMD Injector!";
        }

        private async void OneTapSetupButton_Click(object sender, RoutedEventArgs e)
        {
            string cmd = string.IsNullOrWhiteSpace(LoopbackCommandBox.Text)
                ? _session.Telnet.GetLoopbackExemptionCommand()
                : LoopbackCommandBox.Text;
            CopyTextToClipboard(cmd);
            string msg = "Команда скопирована! Вставь её в CMD Injector → Terminal. После ответа «OK.» полностью закрой LumiaRec Pro (удерживай «Назад» → закрой) и открой заново.";
            DiagDetailsText.Text = msg;
            CmdBannerReasonText.Text = msg;
            CmdBannerReasonText.Visibility = Visibility.Visible;

            bool launched = false;
            try
            {
                launched = await Windows.System.Launcher.LaunchUriAsync(new Uri("cmdinjector:"));
            }
            catch
            {
                launched = false;
            }

            if (!launched)
            {
                await ShowAlertAsync(
                    "Команда скопирована",
                    "Команда CheckNetIsolation скопирована в буфер обмена.\nОткрой CMD Injector -> Terminal, вставь её и нажми Enter. После возврата в LumiaRec Pro подключение обновится автоматически.");
            }
        }

        private async void SaveEndpointButton_Click(object sender, RoutedEventArgs e)
        {
            _settings.TelnetHost = string.IsNullOrWhiteSpace(EndpointHostBox.Text) ? "127.0.0.1" : EndpointHostBox.Text.Trim();

            int port;
            if (int.TryParse(EndpointPortBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out port) && port > 0 && port <= 65535)
            {
                _settings.TelnetPort = port;
            }
            else
            {
                _settings.TelnetPort = 9999;
                EndpointPortBox.Text = "9999";
            }

            _settings.ScreenCapturePath = string.IsNullOrWhiteSpace(EndpointPathBox.Text)
                ? @"C:\Windows\System32\ScreenCapture.exe"
                : EndpointPathBox.Text.Trim();

            _settings.Save();
            await RunDiagnosticsAsync(false);
        }

        private void CopyLogButton_Click(object sender, RoutedEventArgs e)
        {
            CopyTextToClipboard(AppLogger.GetAllText());
            DiagDetailsText.Text = "Журнал событий скопирован в буфер обмена.";
        }

        private void ClearLogButton_Click(object sender, RoutedEventArgs e)
        {
            AppLogger.Clear();
        }

        private static void CopyTextToClipboard(string text)
        {
            try
            {
                var pkg = new DataPackage();
                pkg.SetText(text ?? string.Empty);
                Clipboard.SetContent(pkg);
            }
            catch
            {
                // Ignore clipboard errors.
            }
        }

        private async Task ShowAlertAsync(string title, string message)
        {
            try
            {
                var dialog = new ContentDialog
                {
                    Title = title ?? "Информация",
                    Content = new TextBlock
                    {
                        Text = message ?? string.Empty,
                        TextWrapping = TextWrapping.Wrap
                    },
                    PrimaryButtonText = "ОК"
                };
                await dialog.ShowAsync();
            }
            catch
            {
                // Avoid throwing if a ContentDialog is already open.
            }
        }
    }
}
