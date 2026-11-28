using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LumiaRecPro.Models;
using Windows.ApplicationModel.ExtendedExecution;
using Windows.Storage;
using Windows.System.Display;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace LumiaRecPro.Services
{
    public sealed class RecordingSessionManager
    {
        public const string SessionFolderName = "CaptureSession";
        private const int MaxCaptureFrames = 5000;

        public static readonly RecordingSessionManager Instance = new RecordingSessionManager();

        private readonly TelnetBridgeClient _telnet = new TelnetBridgeClient();
        private readonly AudioCueService _cueService = new AudioCueService();
        private readonly AudioRecorderService _audioRecorder = new AudioRecorderService();
        private readonly VideoEncoderService _encoder = new VideoEncoderService();
        private readonly VideoLibraryService _library = new VideoLibraryService();

        private CoreDispatcher _dispatcher;
        private DispatcherTimer _telemetryTimer;
        private ExtendedExecutionSession _extSession;
        private DisplayRequest _displayRequest;
        private CancellationTokenSource _countdownCts;
        private CancellationTokenSource _encodingCts;
        private PersistentTelnetSession _captureTelnetSession;

        private RecorderState _state = RecorderState.Idle;
        private RecorderSettings _activeSettings;
        private StorageFolder _sessionFolder;
        private DateTime _recordStartUtc;
        private bool _autoStopTriggered;
        private bool _isStopping;
        private readonly HashSet<string> _countedFrameNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private ulong _cachedFrameBytes;
        private int _telemetryTickCount;

        public event EventHandler<CaptureTelemetry> TelemetryUpdated;
        public event EventHandler<StorageFile> RecordingCompleted;
        public event EventHandler<string> ErrorOccurred;

        public RecorderState State
        {
            get { return _state; }
        }

        public TelnetBridgeClient Telnet
        {
            get { return _telnet; }
        }

        public VideoEncoderService Encoder
        {
            get { return _encoder; }
        }

        public VideoLibraryService Library
        {
            get { return _library; }
        }

        private RecordingSessionManager()
        {
        }

        public void Initialize(MediaElement cuePlayer, CoreDispatcher dispatcher)
        {
            _dispatcher = dispatcher;
            _cueService.AttachPlayer(cuePlayer, dispatcher);

            if (_telemetryTimer == null && dispatcher != null)
            {
                _telemetryTimer = new DispatcherTimer();
                _telemetryTimer.Interval = TimeSpan.FromMilliseconds(500);
                _telemetryTimer.Tick += TelemetryTimer_Tick;
            }
        }

        public async Task<int> GetPendingRecoveryFrameCountAsync()
        {
            if (_state != RecorderState.Idle)
            {
                return 0;
            }

            try
            {
                IStorageItem item = await ApplicationData.Current.LocalFolder.TryGetItemAsync(SessionFolderName);
                var folder = item as StorageFolder;
                if (folder == null)
                {
                    return 0;
                }

                IReadOnlyList<StorageFile> files = await folder.GetFilesAsync();
                int count = 0;
                for (int i = 0; i < files.Count; i++)
                {
                    string ext = Path.GetExtension(files[i].Name);
                    if (string.Equals(ext, ".jpg", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(ext, ".jpeg", StringComparison.OrdinalIgnoreCase))
                    {
                        count++;
                    }
                }
                return count;
            }
            catch
            {
                return 0;
            }
        }

        public async Task DiscardPendingSessionAsync()
        {
            try
            {
                IStorageItem item = await ApplicationData.Current.LocalFolder.TryGetItemAsync(SessionFolderName);
                var folder = item as StorageFolder;
                if (folder != null)
                {
                    await folder.DeleteAsync(StorageDeleteOption.PermanentDelete);
                    AppLogger.Info("Временный буфер кадров очищен.");
                }
            }
            catch (Exception ex)
            {
                AppLogger.Error("Ошибка при очистке буфера кадров", ex);
            }
        }

        public async Task<StorageFile> RecoverPendingSessionAsync(RecorderSettings settings)
        {
            if (_state != RecorderState.Idle)
            {
                return null;
            }

            IStorageItem item = await ApplicationData.Current.LocalFolder.TryGetItemAsync(SessionFolderName);
            var folder = item as StorageFolder;
            if (folder == null)
            {
                return null;
            }

            _activeSettings = settings != null ? settings.Clone() : RecorderSettings.Load();
            _sessionFolder = folder;

            StorageFile audioFile = null;
            IStorageItem audioItem = await folder.TryGetItemAsync("mic_audio.m4a");
            if (audioItem is StorageFile)
            {
                audioFile = (StorageFile)audioItem;
            }

            return await EncodeCurrentSessionAsync(audioFile, TimeSpan.Zero);
        }

        public void CancelCountdown()
        {
            if (_countdownCts != null && !_countdownCts.IsCancellationRequested)
            {
                _countdownCts.Cancel();
            }
        }

        public void CancelEncoding()
        {
            if (_encodingCts != null && !_encodingCts.IsCancellationRequested)
            {
                _encodingCts.Cancel();
                AppLogger.Warn("Пользователь отменил кодирование MP4.");
            }
        }

        public void ForceTelemetryRefresh()
        {
            if (_state != RecorderState.Recording)
            {
                return;
            }
            var ignored = DispatchAsync(() => TelemetryTimer_Tick(null, null));
        }

        public async Task<bool> StartRecordingAsync(RecorderSettings settings)
        {
            if (_state != RecorderState.Idle && _state != RecorderState.Error)
            {
                return false;
            }

            _activeSettings = settings != null ? settings.Clone() : RecorderSettings.Load();
            _autoStopTriggered = false;
            _isStopping = false;
            _countedFrameNames.Clear();
            _cachedFrameBytes = 0;
            _telemetryTickCount = 0;

            // Step 1: Verify CMD Injector & ScreenCapture.exe before starting countdown.
            DiagnosticResult diag = await _telnet.TestAndDiagnoseAsync(
                _activeSettings.TelnetHost,
                _activeSettings.TelnetPort,
                _activeSettings.ScreenCapturePath);

            if (!diag.TelnetConnected)
            {
                string err = !string.IsNullOrEmpty(diag.ErrorMessage)
                    ? diag.ErrorMessage
                    : "Нет ответа от CMD Injector (127.0.0.1:" + _activeSettings.TelnetPort + "). Проверь CMD Injector и CheckNetIsolation.";
                EmitError(err);
                return false;
            }

            if (!diag.ScreenCaptureFound)
            {
                EmitError("Не найден " + _activeSettings.ScreenCapturePath + ". Убедись, что CMD Injector полностью установлен и телефон перезагружен.");
                return false;
            }

            if (!string.IsNullOrEmpty(diag.ResolvedHost))
            {
                _activeSettings.TelnetHost = diag.ResolvedHost;
            }
            if (diag.ResolvedPort > 0)
            {
                _activeSettings.TelnetPort = diag.ResolvedPort;
            }
            if (!string.IsNullOrEmpty(diag.ResolvedScreenCapturePath))
            {
                _activeSettings.ScreenCapturePath = diag.ResolvedScreenCapturePath;
            }

            // Step 2: Optional countdown with audio ticks.
            if (_activeSettings.CountdownSeconds > 0)
            {
                _state = RecorderState.Countdown;
                _countdownCts = new CancellationTokenSource();
                try
                {
                    for (int sec = _activeSettings.CountdownSeconds; sec > 0; sec--)
                    {
                        _countdownCts.Token.ThrowIfCancellationRequested();
                        EmitTelemetry(new CaptureTelemetry
                        {
                            State = RecorderState.Countdown,
                            CountdownRemaining = sec,
                            StatusMessage = string.Format(CultureInfo.InvariantCulture, "Старт через {0}...", sec)
                        });
                        await _cueService.PlayCueAsync(AudioCueKind.CountdownTick, _activeSettings.EnableSoundCues);
                        await Task.Delay(1000, _countdownCts.Token);
                    }
                }
                catch (OperationCanceledException)
                {
                    _state = RecorderState.Idle;
                    EmitTelemetry(new CaptureTelemetry { State = RecorderState.Idle, StatusMessage = "Отсчёт отменён" });
                    return false;
                }
                finally
                {
                    _countdownCts.Dispose();
                    _countdownCts = null;
                }
            }

            // Step 3: Prepare clean CaptureSession folder, ExtendedExecution, DisplayRequest, and batch script.
            try
            {
                _sessionFolder = await ApplicationData.Current.LocalFolder.CreateFolderAsync(
                    SessionFolderName,
                    CreationCollisionOption.ReplaceExisting);

                await AcquireBackgroundResourcesAsync();

                StorageFile batchFile = await WriteCaptureBatchAsync(_sessionFolder, _activeSettings);

                bool audioOk = false;
                if (_activeSettings.RecordMicrophone)
                {
                    audioOk = await _audioRecorder.StartAsync(_sessionFolder, _activeSettings.AudioQuality);
                }

                await _cueService.PlayCueAsync(AudioCueKind.RecordStart, _activeSettings.EnableSoundCues);

                await CloseCaptureTelnetSessionAsync();
                _captureTelnetSession = await _telnet.OpenPersistentSessionAsync(_activeSettings.TelnetHost, _activeSettings.TelnetPort);

                string launchCmd = string.Format(CultureInfo.InvariantCulture, "call \"{0}\"", batchFile.Path);
                AppLogger.Info("Запуск цикла захвата в постоянной сессии CMD Injector...");
                await _captureTelnetSession.SendLineAsync(launchCmd);

                // Briefly verify capture_loop.bat started inside CMD Injector.
                bool batchStarted = false;
                DateTime startWaitDeadline = DateTime.UtcNow.AddMilliseconds(3500);
                while (DateTime.UtcNow < startWaitDeadline)
                {
                    IStorageItem startedFlag = await _sessionFolder.TryGetItemAsync("started.flag");
                    if (startedFlag != null)
                    {
                        batchStarted = true;
                        break;
                    }
                    await Task.Delay(150);
                }
                if (!batchStarted)
                {
                    AppLogger.Warn("started.flag пока не создан (продолжаем, медленный отклик cmd.exe).");
                }

                _recordStartUtc = DateTime.UtcNow;
                _state = RecorderState.Recording;

                if (_activeSettings.ShowNotifications)
                {
                    ToastNotificationHelper.ShowRecordingToast(_activeSettings.GetSummaryText());
                }

                if (_telemetryTimer != null)
                {
                    _telemetryTimer.Start();
                }

                EmitTelemetry(new CaptureTelemetry
                {
                    State = RecorderState.Recording,
                    Elapsed = TimeSpan.Zero,
                    FrameCount = 0,
                    EffectiveFps = 0,
                    BufferMegabytes = 0,
                    IsAudioRecording = audioOk,
                    IsBackgroundActive = _extSession != null,
                    StatusMessage = "Идёт запись экрана..."
                });

                return true;
            }
            catch (Exception ex)
            {
                AppLogger.Error("Сбой запуска записи", ex);
                await CleanupFailedStartAsync();
                EmitError("Не удалось запустить запись: " + ex.Message);
                return false;
            }
        }

        public async Task StopRecordingAsync()
        {
            if (_state == RecorderState.Countdown)
            {
                CancelCountdown();
                return;
            }

            if (_state != RecorderState.Recording || _isStopping)
            {
                return;
            }

            _isStopping = true;
            _state = RecorderState.Stopping;

            if (_telemetryTimer != null)
            {
                _telemetryTimer.Stop();
            }

            TimeSpan recordedDuration = DateTime.UtcNow - _recordStartUtc;

            EmitTelemetry(new CaptureTelemetry
            {
                State = RecorderState.Stopping,
                Elapsed = recordedDuration,
                StatusMessage = "Завершение захвата кадров..."
            });

            ToastNotificationHelper.ClearRecordingToast();

            if (_activeSettings != null)
            {
                await _cueService.PlayCueAsync(AudioCueKind.RecordStop, _activeSettings.EnableSoundCues);
            }

            StorageFile audioFile = await _audioRecorder.StopAsync();

            if (_sessionFolder != null)
            {
                try
                {
                    await _sessionFolder.CreateFileAsync("stop.flag", CreationCollisionOption.OpenIfExists);
                    DateTime waitEnd = DateTime.UtcNow.AddSeconds(6);
                    while (DateTime.UtcNow < waitEnd)
                    {
                        IStorageItem doneItem = await _sessionFolder.TryGetItemAsync("done.flag");
                        if (doneItem != null)
                        {
                            break;
                        }
                        await Task.Delay(250);
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("Ошибка ожидания остановки батника: " + ex.Message);
                }
            }

            await CloseCaptureTelnetSessionAsync();
            await EncodeCurrentSessionAsync(audioFile, recordedDuration);
        }

        public async Task<int> TakeScreenshotsAsync(RecorderSettings settings, int count, int delaySeconds)
        {
            if (_state != RecorderState.Idle && _state != RecorderState.Error)
            {
                EmitError("Дождись окончания текущей записи перед созданием скриншота.");
                return 0;
            }

            RecorderSettings cfg = settings != null ? settings.Clone() : RecorderSettings.Load();
            DiagnosticResult diag = await _telnet.TestAndDiagnoseAsync(cfg.TelnetHost, cfg.TelnetPort, cfg.ScreenCapturePath);
            if (!diag.TelnetConnected || !diag.ScreenCaptureFound)
            {
                EmitError(!string.IsNullOrEmpty(diag.ErrorMessage)
                    ? diag.ErrorMessage
                    : "CMD Injector или ScreenCapture.exe недоступны.");
                return 0;
            }

            if (!string.IsNullOrEmpty(diag.ResolvedHost))
            {
                cfg.TelnetHost = diag.ResolvedHost;
            }
            if (diag.ResolvedPort > 0)
            {
                cfg.TelnetPort = diag.ResolvedPort;
            }
            if (!string.IsNullOrEmpty(diag.ResolvedScreenCapturePath))
            {
                cfg.ScreenCapturePath = diag.ResolvedScreenCapturePath;
            }

            StorageFolder picsFolder = await _library.GetOrCreatePicturesFolderAsync();
            int captured = 0;

            if (delaySeconds > 0)
            {
                _state = RecorderState.Countdown;
                _countdownCts = new CancellationTokenSource();
                try
                {
                    for (int s = delaySeconds; s > 0; s--)
                    {
                        _countdownCts.Token.ThrowIfCancellationRequested();
                        EmitTelemetry(new CaptureTelemetry
                        {
                            State = RecorderState.Countdown,
                            CountdownRemaining = s,
                            StatusMessage = string.Format(CultureInfo.InvariantCulture, "Скриншот через {0}...", s)
                        });
                        await _cueService.PlayCueAsync(AudioCueKind.CountdownTick, cfg.EnableSoundCues);
                        await Task.Delay(1000, _countdownCts.Token);
                    }
                }
                catch (OperationCanceledException)
                {
                    _state = RecorderState.Idle;
                    EmitTelemetry(new CaptureTelemetry { State = RecorderState.Idle, StatusMessage = "Отменено" });
                    return 0;
                }
                finally
                {
                    _countdownCts.Dispose();
                    _countdownCts = null;
                }
            }

            _state = RecorderState.Recording;
            PersistentTelnetSession shotSession = null;
            try
            {
                shotSession = await _telnet.OpenPersistentSessionAsync(cfg.TelnetHost, cfg.TelnetPort);

                for (int i = 0; i < count; i++)
                {
                    string fileName = count == 1
                        ? string.Format(CultureInfo.InvariantCulture, "LumiaShot_{0:yyyyMMdd_HHmmss}.jpg", DateTime.Now)
                        : string.Format(CultureInfo.InvariantCulture, "LumiaShot_{0:yyyyMMdd_HHmmss}_{1}.jpg", DateTime.Now, i + 1);

                    string fullPath = Path.Combine(picsFolder.Path, fileName);
                    string cmd = string.Format(CultureInfo.InvariantCulture, "\"{0}\" \"{1}\"", cfg.ScreenCapturePath, fullPath);
                    await _telnet.ExecuteWithFlagAsync(shotSession, cmd, "lr_shot_done.flag", 3500);
                    await _cueService.PlayCueAsync(AudioCueKind.ShutterClick, cfg.EnableSoundCues);
                    captured++;

                    if (i + 1 < count)
                    {
                        await Task.Delay(650);
                    }
                }

                if (cfg.ShowNotifications && captured > 0)
                {
                    string msg = captured == 1 ? "Сохранён в Изображения\\LumiaRec Pro" : string.Format(CultureInfo.InvariantCulture, "Серия из {0} кадров сохранена", captured);
                    ToastNotificationHelper.ShowScreenshotToast("Скриншот готов", msg);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Error("Ошибка захвата скриншота", ex);
                EmitError("Ошибка скриншота: " + ex.Message);
            }
            finally
            {
                if (shotSession != null)
                {
                    try
                    {
                        await shotSession.CloseGracefullyAsync();
                    }
                    catch
                    {
                        shotSession.Dispose();
                    }
                }
                _state = RecorderState.Idle;
                EmitTelemetry(new CaptureTelemetry { State = RecorderState.Idle, StatusMessage = "Готов к записи" });
            }

            return captured;
        }

        private async Task<StorageFile> EncodeCurrentSessionAsync(StorageFile audioFile, TimeSpan recordedDuration)
        {
            _state = RecorderState.Encoding;
            _encodingCts = new CancellationTokenSource();
            StorageFile resultFile = null;

            try
            {
                StorageFolder videosFolder = await _library.GetOrCreateVideosFolderAsync();
                var progress = new Progress<double>(pct =>
                {
                    EmitTelemetry(new CaptureTelemetry
                    {
                        State = RecorderState.Encoding,
                        Elapsed = recordedDuration,
                        EncodingProgress = pct,
                        StatusMessage = string.Format(CultureInfo.InvariantCulture, "Сборка MP4... {0:0}%", pct)
                    });
                });

                resultFile = await _encoder.RenderSessionToMp4Async(
                    _sessionFolder,
                    audioFile,
                    videosFolder,
                    _activeSettings ?? RecorderSettings.Load(),
                    recordedDuration,
                    progress,
                    _encodingCts.Token);

                if (_activeSettings == null || _activeSettings.AutoCleanupTempFrames)
                {
                    await DiscardPendingSessionAsync();
                }

                BasicPropertiesInfo(resultFile, recordedDuration);

                var completedHandler = RecordingCompleted;
                if (completedHandler != null)
                {
                    await DispatchAsync(() => completedHandler(this, resultFile));
                }
            }
            catch (OperationCanceledException)
            {
                AppLogger.Warn("Кодирование видео отменено.");
            }
            catch (Exception ex)
            {
                AppLogger.Error("Ошибка сборки MP4", ex);
                EmitError(ex.Message);
            }
            finally
            {
                if (_encodingCts != null)
                {
                    _encodingCts.Dispose();
                    _encodingCts = null;
                }
                ReleaseBackgroundResources();
                _isStopping = false;
                _state = RecorderState.Idle;
                EmitTelemetry(new CaptureTelemetry { State = RecorderState.Idle, StatusMessage = "Готов к записи" });
            }

            return resultFile;
        }

        private async void BasicPropertiesInfo(StorageFile file, TimeSpan fallbackDuration)
        {
            if (file == null)
            {
                return;
            }
            try
            {
                var basic = await file.GetBasicPropertiesAsync();
                var vid = await file.Properties.GetVideoPropertiesAsync();
                TimeSpan dur = vid.Duration > TimeSpan.Zero ? vid.Duration : fallbackDuration;
                string durText = VideoLibraryService.FormatDuration(dur);
                string sizeText = VideoLibraryService.FormatSize(basic.Size);

                if (_activeSettings != null && _activeSettings.ShowNotifications)
                {
                    ToastNotificationHelper.ShowCompletedToast(file.Name, durText, sizeText);
                }
            }
            catch
            {
                // Ignore toast enrichment error.
            }
        }

        private async void TelemetryTimer_Tick(object sender, object e)
        {
            if (_state != RecorderState.Recording || _sessionFolder == null)
            {
                return;
            }

            TimeSpan elapsed = DateTime.UtcNow - _recordStartUtc;
            _telemetryTickCount++;

            if (_telemetryTickCount == 1 || _telemetryTickCount % 2 == 0)
            {
                try
                {
                    IReadOnlyList<StorageFile> files = await _sessionFolder.GetFilesAsync();
                    for (int i = 0; i < files.Count; i++)
                    {
                        StorageFile file = files[i];
                        string ext = Path.GetExtension(file.Name);
                        if (string.Equals(ext, ".jpg", StringComparison.OrdinalIgnoreCase) &&
                            !_countedFrameNames.Contains(file.Name))
                        {
                            var props = await file.GetBasicPropertiesAsync();
                            if (props.Size > 0)
                            {
                                _countedFrameNames.Add(file.Name);
                                _cachedFrameBytes += props.Size;
                            }
                        }
                    }
                }
                catch
                {
                    // Ignore concurrent file access during capture.
                }
            }

            if (_state != RecorderState.Recording)
            {
                return;
            }

            int frames = _countedFrameNames.Count;
            double effFps = elapsed.TotalSeconds > 0.25 ? (frames / elapsed.TotalSeconds) : 0.0;
            double mb = _cachedFrameBytes / (1024.0 * 1024.0);

            EmitTelemetry(new CaptureTelemetry
            {
                State = RecorderState.Recording,
                Elapsed = elapsed,
                FrameCount = frames,
                EffectiveFps = effFps,
                BufferMegabytes = mb,
                IsAudioRecording = _audioRecorder.IsRecording,
                IsBackgroundActive = _extSession != null,
                StatusMessage = _extSession != null ? "Запись в фоне активна" : "Запись экрана (держите приложение или сверните)"
            });

            if (_activeSettings != null &&
                _activeSettings.MaxDurationSeconds > 0 &&
                elapsed.TotalSeconds >= _activeSettings.MaxDurationSeconds &&
                !_autoStopTriggered)
            {
                _autoStopTriggered = true;
                AppLogger.Info("Достигнут лимит длительности записи, остановка...");
                await StopRecordingAsync();
            }
        }

        private static async Task<StorageFile> WriteCaptureBatchAsync(StorageFolder sessionFolder, RecorderSettings settings)
        {
            string batPath = "capture_loop.bat";
            StorageFile batFile = await sessionFolder.CreateFileAsync(batPath, CreationCollisionOption.ReplaceExisting);

            string framesDir = sessionFolder.Path;
            string startedFlag = Path.Combine(framesDir, "started.flag");
            string stopFlag = Path.Combine(framesDir, "stop.flag");
            string doneFlag = Path.Combine(framesDir, "done.flag");
            string logFile = Path.Combine(framesDir, "frames.log");
            string screenCap = settings.ScreenCapturePath;

            var sb = new StringBuilder();
            sb.AppendLine("@echo off");
            sb.AppendLine("setlocal enabledelayedexpansion");
            sb.AppendLine("set \"FramesDir=" + framesDir + "\"");
            sb.AppendLine("set \"StartedFlag=" + startedFlag + "\"");
            sb.AppendLine("set \"StopFlag=" + stopFlag + "\"");
            sb.AppendLine("set \"DoneFlag=" + doneFlag + "\"");
            sb.AppendLine("set \"LogFile=" + logFile + "\"");
            sb.AppendLine("set \"ScreenCap=" + screenCap + "\"");
            sb.AppendLine("if exist \"%StopFlag%\" del /q \"%StopFlag%\"");
            sb.AppendLine("if exist \"%DoneFlag%\" del /q \"%DoneFlag%\"");
            sb.AppendLine("if exist \"%LogFile%\" del /q \"%LogFile%\"");
            sb.AppendLine(">\"%StartedFlag%\" echo ok");
            sb.AppendLine("set /a Num=0");
            sb.AppendLine(":Loop");
            sb.AppendLine("if exist \"%StopFlag%\" goto Done");
            sb.AppendLine("set /a Num+=1");
            sb.AppendLine("set \"Padded=00000!Num!\"");
            sb.AppendLine("set \"Padded=!Padded:~-5!\"");
            sb.AppendLine(">>\"%LogFile%\" echo !Padded! !TIME!");

            if (settings.CaptureMode == CaptureEngineMode.TurboParallel)
            {
                sb.AppendLine("start \"\" /b \"%ScreenCap%\" \"%FramesDir%\\f_!Padded!.jpg\"");
                if (settings.FrameDelaySeconds > 0)
                {
                    sb.AppendLine("if exist \"%SystemRoot%\\System32\\sleep.exe\" sleep.exe " + settings.FrameDelaySeconds);
                }
            }
            else
            {
                sb.AppendLine("\"%ScreenCap%\" \"%FramesDir%\\f_!Padded!.jpg\"");
                if (settings.FrameDelaySeconds > 0)
                {
                    sb.AppendLine("if exist \"%SystemRoot%\\System32\\sleep.exe\" sleep.exe " + settings.FrameDelaySeconds);
                }
            }

            sb.AppendLine("if exist \"%StopFlag%\" goto Done");
            sb.AppendLine("if !Num! GEQ " + MaxCaptureFrames + " goto Done");
            sb.AppendLine("goto Loop");
            sb.AppendLine(":Done");
            if (settings.CaptureMode == CaptureEngineMode.TurboParallel)
            {
                sb.AppendLine("if exist \"%SystemRoot%\\System32\\sleep.exe\" sleep.exe 1");
            }
            sb.AppendLine(">\"%DoneFlag%\" echo done");
            sb.AppendLine("goto :EOF");

            await FileIO.WriteBytesAsync(batFile, new UTF8Encoding(false).GetBytes(sb.ToString()));
            return batFile;
        }

        private async Task AcquireBackgroundResourcesAsync()
        {
            ReleaseBackgroundResources();

            await DispatchAsync(() =>
            {
                try
                {
                    _displayRequest = new DisplayRequest();
                    _displayRequest.RequestActive();
                }
                catch
                {
                    _displayRequest = null;
                }
            });

            try
            {
                var session = new ExtendedExecutionSession
                {
                    Reason = ExtendedExecutionReason.Unspecified,
                    Description = "LumiaRec Pro Background Screen Recording"
                };
                session.Revoked += ExtSession_Revoked;

                ExtendedExecutionResult result = await session.RequestExtensionAsync();
                if (result == ExtendedExecutionResult.Allowed)
                {
                    _extSession = session;
                    AppLogger.Info("Фоновая сессия ExtendedExecution разрешена.");
                }
                else
                {
                    session.Revoked -= ExtSession_Revoked;
                    session.Dispose();
                    AppLogger.Warn("ExtendedExecution отклонён системой (" + result + "). Запись работает через внешний cmd.exe.");
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("ExtendedExecution недоступен: " + ex.Message);
            }
        }

        private void ExtSession_Revoked(object sender, ExtendedExecutionRevokedEventArgs args)
        {
            AppLogger.Warn("Система приостановила ExtendedExecution: " + (args != null ? args.Reason.ToString() : "unknown"));
        }

        private void ReleaseBackgroundResources()
        {
            if (_extSession != null)
            {
                try
                {
                    _extSession.Revoked -= ExtSession_Revoked;
                    _extSession.Dispose();
                }
                catch
                {
                    // Ignore dispose errors.
                }
                _extSession = null;
            }

            if (_displayRequest != null)
            {
                var req = _displayRequest;
                _displayRequest = null;
                var ignored = DispatchAsync(() =>
                {
                    try
                    {
                        req.RequestRelease();
                    }
                    catch
                    {
                        // Ignore release errors.
                    }
                });
            }
        }

        private async Task CleanupFailedStartAsync()
        {
            if (_telemetryTimer != null)
            {
                _telemetryTimer.Stop();
            }
            await CloseCaptureTelnetSessionAsync();
            await _audioRecorder.StopAsync();
            ReleaseBackgroundResources();
            ToastNotificationHelper.ClearRecordingToast();
            _state = RecorderState.Idle;
        }

        private async Task CloseCaptureTelnetSessionAsync()
        {
            if (_captureTelnetSession != null)
            {
                PersistentTelnetSession sess = _captureTelnetSession;
                _captureTelnetSession = null;
                try
                {
                    await sess.CloseGracefullyAsync();
                }
                catch
                {
                    try { sess.Dispose(); } catch { }
                }
            }
        }

        private async void EmitTelemetry(CaptureTelemetry telemetry)
        {
            var handler = TelemetryUpdated;
            if (handler != null)
            {
                await DispatchAsync(() => handler(this, telemetry));
            }
        }

        private async void EmitError(string message)
        {
            _state = RecorderState.Idle;
            var handler = ErrorOccurred;
            if (handler != null)
            {
                await DispatchAsync(() => handler(this, message));
            }
            EmitTelemetry(new CaptureTelemetry { State = RecorderState.Idle, StatusMessage = message });
        }

        private async Task DispatchAsync(Action action)
        {
            if (_dispatcher == null)
            {
                action();
                return;
            }

            if (_dispatcher.HasThreadAccess)
            {
                action();
                return;
            }

            await _dispatcher.RunAsync(CoreDispatcherPriority.Normal, () => action());
        }
    }
}
