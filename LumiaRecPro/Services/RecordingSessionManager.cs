using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LumiaRecPro.Models;
using Windows.ApplicationModel;
using Windows.ApplicationModel.ExtendedExecution;
using Windows.Devices.Enumeration;
using Windows.Graphics.Capture;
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
        private const string NativeEngineFileName = "LumiaCaptureEngine.exe";
        private const string RawVideoFileName = "raw_video.mp4";
        private const string FinalMuxedFileName = "final_muxed.mp4";
        private const string EngineStatusFileName = "engine_status.txt";
        private const string EngineLogFileName = "engine_log.txt";
        private const string MuxLogFileName = "mux_log.txt";
        private const string MuxDoneFileName = "mux_done.flag";
        private const string SessionMetaFileName = "session_meta.txt";
        private const string EngineConfigFileName = "engine_config.txt";
        private const string DetachStatusFileName = "detach_status.txt";
        private const int MaxCaptureFrames = 5000;
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

        public static readonly RecordingSessionManager Instance = new RecordingSessionManager();

        private enum ActiveSessionBackend
        {
            None = 0,
            WindowsGraphicsCapture = 1,
            MixedRealityCamera = 2,
            CmdNativeEngine = 3,
            CmdLegacyBatch = 4
        }

        private readonly TelnetBridgeClient _telnet = new TelnetBridgeClient();
        private readonly AudioCueService _cueService = new AudioCueService();
        private readonly AudioRecorderService _audioRecorder = new AudioRecorderService();
        private readonly VideoEncoderService _encoder = new VideoEncoderService();
        private readonly VideoLibraryService _library = new VideoLibraryService();
        private readonly MixedRealityCaptureService _mrcService = new MixedRealityCaptureService();
        private WindowsGraphicsCaptureService _wgcService;

        private CoreDispatcher _dispatcher;
        private DispatcherTimer _telemetryTimer;
        private ExtendedExecutionSession _extSession;
        private DisplayRequest _displayRequest;
        private CancellationTokenSource _countdownCts;
        private CancellationTokenSource _encodingCts;
        private PersistentTelnetSession _captureTelnetSession;

        private RecorderState _state = RecorderState.Idle;
        private ActiveSessionBackend _activeBackend = ActiveSessionBackend.None;
        private RecorderSettings _activeSettings;
        private StorageFolder _sessionFolder;
        private DateTime _recordStartUtc;
        private bool _autoStopTriggered;
        private bool _isStopping;
        private bool _isNativeEngineSession;

        // Legacy frame counting cache
        private readonly HashSet<string> _countedFrameNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private ulong _cachedFrameBytes;
        private int _telemetryTickCount;

        // Native GPU engine live telemetry cache
        private int _cachedNativeFrames;
        private double _cachedNativeFps;
        private double _cachedNativeMb;
        private string _cachedNativeResText = string.Empty;
        private string _cachedNativeTierText = string.Empty;
        private int _lastPolledNativeFrames = -1;
        private DateTimeOffset _lastPolledStatusModified = DateTimeOffset.MinValue;
        private int _staleStatusTicks;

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

        public async Task<string> EnsureNativeEngineDeployedAsync()
        {
            try
            {
                IStorageItem assetsItem = await Package.Current.InstalledLocation.TryGetItemAsync("Assets");
                var assetsFolder = assetsItem as StorageFolder;
                if (assetsFolder == null) return null;

                IStorageItem engineDirItem = await assetsFolder.TryGetItemAsync("Engine");
                var engineDir = engineDirItem as StorageFolder;
                if (engineDir == null) return null;

                IStorageItem srcItem = await engineDir.TryGetItemAsync(NativeEngineFileName);
                var srcFile = srcItem as StorageFile;
                if (srcFile == null) return null;

                var srcProps = await srcFile.GetBasicPropertiesAsync();
                StorageFolder localFolder = ApplicationData.Current.LocalFolder;
                IStorageItem existingItem = await localFolder.TryGetItemAsync(NativeEngineFileName);
                var existingFile = existingItem as StorageFile;
                if (existingFile != null)
                {
                    var dstProps = await existingFile.GetBasicPropertiesAsync();
                    if (dstProps.Size == srcProps.Size && dstProps.Size > 0)
                    {
                        return existingFile.Path;
                    }
                }

                StorageFile copied = await srcFile.CopyAsync(localFolder, NativeEngineFileName, NameCollisionOption.ReplaceExisting);
                AppLogger.Info("Движок LumiaCaptureEngine.exe развёрнут (" + srcProps.Size + " Б).");
                return copied.Path;
            }
            catch (Exception ex)
            {
                AppLogger.Error("Ошибка развёртывания LumiaCaptureEngine.exe", ex);
                return null;
            }
        }

        public async Task<bool> HasPendingNativeVideoAsync()
        {
            try
            {
                IStorageItem item = await ApplicationData.Current.LocalFolder.TryGetItemAsync(SessionFolderName);
                var folder = item as StorageFolder;
                if (folder == null) return false;

                IStorageItem vidItem = await folder.TryGetItemAsync(FinalMuxedFileName);
                if (vidItem is StorageFile)
                {
                    var p = await ((StorageFile)vidItem).GetBasicPropertiesAsync();
                    if (p.Size > 4096) return true;
                }

                IStorageItem rawItem = await folder.TryGetItemAsync(RawVideoFileName);
                if (rawItem is StorageFile)
                {
                    var p = await ((StorageFile)rawItem).GetBasicPropertiesAsync();
                    if (p.Size > 4096) return true;
                }
            }
            catch
            {
                // Ignore recovery probe error.
            }
            return false;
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

                if (await HasPendingNativeVideoAsync())
                {
                    return 1;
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
                    AppLogger.Info("Временный буфер сессии очищен.");
                }
            }
            catch (Exception ex)
            {
                AppLogger.Error("Ошибка при очистке буфера сессии", ex);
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

            StorageFile candidateMp4 = await FindValidMp4InFolderAsync(folder, FinalMuxedFileName);
            if (candidateMp4 == null)
            {
                candidateMp4 = await FindValidMp4InFolderAsync(folder, RawVideoFileName);
            }

            if (candidateMp4 != null)
            {
                _state = RecorderState.Encoding;
                try
                {
                    EmitTelemetry(new CaptureTelemetry
                    {
                        State = RecorderState.Encoding,
                        EncodingProgress = 65.0,
                        StatusMessage = "Восстановление видео в Галерею..."
                    });

                    StorageFolder videosFolder = await _library.GetOrCreateVideosFolderAsync();
                    StorageFile saved = await _encoder.SaveReadyMp4Async(candidateMp4, videosFolder);
                    if (_activeSettings == null || _activeSettings.AutoCleanupTempFrames)
                    {
                        await DiscardPendingSessionAsync();
                    }

                    BasicPropertiesInfo(saved, TimeSpan.Zero);
                    var completedHandler = RecordingCompleted;
                    if (completedHandler != null)
                    {
                        await DispatchAsync(() => completedHandler(this, saved));
                    }
                    return saved;
                }
                catch (Exception ex)
                {
                    AppLogger.Error("Ошибка восстановления MP4", ex);
                    EmitError("Не удалось восстановить видео: " + ex.Message);
                    return null;
                }
                finally
                {
                    _state = RecorderState.Idle;
                    EmitTelemetry(new CaptureTelemetry { State = RecorderState.Idle, StatusMessage = "Готов к записи" });
                }
            }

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

        public CaptureEngineMode ResolveEffectiveEngineMode(RecorderSettings settings)
        {
            CaptureEngineMode selected = settings != null ? settings.CaptureMode : CaptureEngineMode.Auto;
            if (selected != CaptureEngineMode.Auto)
            {
                return selected;
            }

            if (PlatformHelper.IsMobile)
            {
                return CaptureEngineMode.NativeGpuH264;
            }
            if (PlatformHelper.IsHolographic)
            {
                return CaptureEngineMode.MixedRealityCamera;
            }
            if (PlatformHelper.IsWindowsGraphicsCaptureSupported())
            {
                return CaptureEngineMode.WindowsGraphicsCapture;
            }
            if (PlatformHelper.IsXbox)
            {
                return CaptureEngineMode.MixedRealityCamera;
            }
            return CaptureEngineMode.NativeGpuH264;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private WindowsGraphicsCaptureService GetOrCreateWgcService()
        {
            if (_wgcService == null)
            {
                _wgcService = new WindowsGraphicsCaptureService();
            }
            return _wgcService;
        }

        private async Task<bool> RunCountdownAsync()
        {
            if (_activeSettings == null || _activeSettings.CountdownSeconds <= 0)
            {
                return true;
            }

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
                return true;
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

        public async Task<bool> StartRecordingAsync(RecorderSettings settings)
        {
            if (_state != RecorderState.Idle && _state != RecorderState.Error)
            {
                return false;
            }

            _activeSettings = settings != null ? settings.Clone() : RecorderSettings.Load();
            _autoStopTriggered = false;
            _isStopping = false;
            _isNativeEngineSession = false;
            _activeBackend = ActiveSessionBackend.None;
            _countedFrameNames.Clear();
            _cachedFrameBytes = 0;
            _telemetryTickCount = 0;
            _cachedNativeFrames = 0;
            _cachedNativeFps = 0;
            _cachedNativeMb = 0;
            _cachedNativeResText = _activeSettings.GetResolutionLabel();
            _cachedNativeTierText = _activeSettings.CaptureMode == CaptureEngineMode.NativeGpuH264 ? "GPU" : "Auto";
            _lastPolledNativeFrames = -1;
            _lastPolledStatusModified = DateTimeOffset.MinValue;
            _staleStatusTicks = 0;

            CaptureEngineMode effectiveMode = ResolveEffectiveEngineMode(_activeSettings);
            if (effectiveMode == CaptureEngineMode.WindowsGraphicsCapture)
            {
                return await StartWgcFlowAsync();
            }
            if (effectiveMode == CaptureEngineMode.MixedRealityCamera)
            {
                return await StartMixedRealityFlowAsync();
            }

            // Step 1: Verify CMD Injector connectivity for Windows 10 Mobile / CMD mode.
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

            bool wantNativeEngine = effectiveMode == CaptureEngineMode.NativeGpuH264;
            string engineExePath = null;
            if (wantNativeEngine)
            {
                engineExePath = await EnsureNativeEngineDeployedAsync();
                if (string.IsNullOrEmpty(engineExePath))
                {
                    if (diag.ScreenCaptureFound)
                    {
                        AppLogger.Warn("LumiaCaptureEngine.exe не найден в пакете, переключаемся на ScreenCapture.exe.");
                        wantNativeEngine = false;
                    }
                    else
                    {
                        EmitError("Встроенный движок LumiaCaptureEngine.exe и ScreenCapture.exe не найдены.");
                        return false;
                    }
                }
            }
            else if (!diag.ScreenCaptureFound)
            {
                EmitError("Не найден " + _activeSettings.ScreenCapturePath + ". Убедись, что CMD Injector полностью установлен.");
                return false;
            }

            _cachedNativeTierText = wantNativeEngine ? "GPU" : "Legacy";

            // Step 2: Optional countdown with audio ticks.
            if (!await RunCountdownAsync())
            {
                return false;
            }

            // Step 3: Prepare clean CaptureSession folder, ExtendedExecution, DisplayRequest, audio & capture.
            try
            {
                _sessionFolder = await ApplicationData.Current.LocalFolder.CreateFolderAsync(
                    SessionFolderName,
                    CreationCollisionOption.ReplaceExisting);

                await AcquireBackgroundResourcesAsync();

                bool shouldRecordMic = _activeSettings.RecordMicrophone && Math.Abs(_activeSettings.SpeedMultiplier - 1.0) < 0.01;
                bool audioOk = false;
                if (shouldRecordMic)
                {
                    audioOk = await _audioRecorder.StartAsync(_sessionFolder, _activeSettings.AudioQuality);
                }

                await _cueService.PlayCueAsync(AudioCueKind.RecordStart, _activeSettings.EnableSoundCues);

                await CloseCaptureTelnetSessionAsync();
                _captureTelnetSession = await _telnet.OpenPersistentSessionAsync(_activeSettings.TelnetHost, _activeSettings.TelnetPort);

                if (wantNativeEngine)
                {
                    _isNativeEngineSession = true;
                    _activeBackend = ActiveSessionBackend.CmdNativeEngine;
                    string rawMp4Path = Path.Combine(_sessionFolder.Path, RawVideoFileName);
                    string statusPath = Path.Combine(_sessionFolder.Path, EngineStatusFileName);
                    string stopFlagPath = Path.Combine(_sessionFolder.Path, "stop.flag");
                    string doneFlagPath = Path.Combine(_sessionFolder.Path, "done.flag");
                    string logPath = Path.Combine(_sessionFolder.Path, EngineLogFileName);
                    string detachStatusPath = Path.Combine(_sessionFolder.Path, DetachStatusFileName);

                    int bitrateBps = Math.Max(1, _activeSettings.BitrateMbps) * 1000000;
                    await WriteEngineConfigAsync(
                        _sessionFolder,
                        rawMp4Path,
                        statusPath,
                        stopFlagPath,
                        doneFlagPath,
                        logPath,
                        detachStatusPath,
                        _sessionFolder.Path,
                        (int)_activeSettings.Resolution,
                        _activeSettings.TargetFps,
                        bitrateBps,
                        _activeSettings.MaxDurationSeconds,
                        _activeSettings.SpeedMultiplier);

                    string localDir = ApplicationData.Current.LocalFolder.Path;
                    AppLogger.Info("Запуск движка захвата: " + _activeSettings.GetSummaryText());
                    await _captureTelnetSession.SendLineAsync("cd /d \"" + localDir + "\"");
                    await Task.Delay(80);
                    await _captureTelnetSession.SendLineAsync("LumiaCaptureEngine.exe --detach --config \"CaptureSession\\" + EngineConfigFileName + "\"");

                    bool engineStarted = false;
                    bool earlyDone = false;
                    DateTime deadline = DateTime.UtcNow.AddMilliseconds(12000);
                    while (DateTime.UtcNow < deadline)
                    {
                        IStorageItem doneItem = await _sessionFolder.TryGetItemAsync("done.flag");
                        if (doneItem != null)
                        {
                            earlyDone = true;
                            break;
                        }
                        IStorageItem statusItem = await _sessionFolder.TryGetItemAsync(EngineStatusFileName);
                        if (statusItem != null)
                        {
                            engineStarted = true;
                            break;
                        }
                        await Task.Delay(120);
                    }

                    await AppendLogFileToAppLoggerAsync(_sessionFolder, EngineLogFileName, "Engine");

                    if (earlyDone || !engineStarted)
                    {
                        string doneText = await ReadSessionTextFileAsync(_sessionFolder, "done.flag");
                        string failMsg = ParseKeyValue(doneText, "message");
                        string logTail = BuildLogTailSnippet(await ReadSessionTextFileAsync(_sessionFolder, EngineLogFileName), 3);

                        if (string.IsNullOrWhiteSpace(failMsg))
                        {
                            string outSnap = _captureTelnetSession != null ? _captureTelnetSession.GetCapturedOutput() : string.Empty;
                            if (!string.IsNullOrEmpty(logTail))
                            {
                                failMsg = "Движок захвата не запустился: " + logTail;
                            }
                            else
                            {
                                failMsg = !string.IsNullOrWhiteSpace(outSnap)
                                    ? "LumiaCaptureEngine.exe завершился при запуске. Подробности во вкладке CMD -> Журнал."
                                    : "LumiaCaptureEngine.exe не ответил за 12 сек. Проверь CMD Injector и Журнал CMD.";
                            }
                        }
                        else
                        {
                            failMsg = string.IsNullOrEmpty(logTail)
                                ? "Ошибка движка захвата: " + failMsg + " (подробности в Журнале CMD)."
                                : "Ошибка движка захвата: " + failMsg + " [" + logTail + "]";
                        }

                        await CleanupFailedStartAsync();
                        EmitError(failMsg);
                        return false;
                    }

                    string detachText = await ReadSessionTextFileAsync(_sessionFolder, DetachStatusFileName);
                    bool isDetached = string.Equals(ParseKeyValue(detachText, "detached"), "1", StringComparison.Ordinal);
                    if (isDetached)
                    {
                        await CloseCaptureTelnetSessionAsync();
                        await Task.Delay(350);

                        IStorageItem quickDone = await _sessionFolder.TryGetItemAsync("done.flag");
                        if (quickDone != null)
                        {
                            await AppendLogFileToAppLoggerAsync(_sessionFolder, EngineLogFileName, "Engine");
                            string doneText = await ReadSessionTextFileAsync(_sessionFolder, "done.flag");
                            string failMsg = ParseKeyValue(doneText, "message");
                            await CleanupFailedStartAsync();
                            EmitError(!string.IsNullOrEmpty(failMsg)
                                ? "Движок остановился сразу после отвязки: " + failMsg
                                : "Движок остановился сразу после запуска.");
                            return false;
                        }
                    }
                    else
                    {
                        AppLogger.Warn("CreateProcessW detach не удался (оставляем Telnet активным до Стоп).");
                    }

                    await PollNativeStatusAsync();
                }
                else
                {
                    _isNativeEngineSession = false;
                    _activeBackend = ActiveSessionBackend.CmdLegacyBatch;
                    StorageFile batchFile = await WriteLegacyCaptureBatchAsync(_sessionFolder, _activeSettings);
                    string helperExe = await EnsureNativeEngineDeployedAsync();
                    bool usedDetachHelper = !string.IsNullOrEmpty(helperExe);
                    string localDir = ApplicationData.Current.LocalFolder.Path;

                    AppLogger.Info("Запуск Legacy-захвата (ScreenCapture.exe)...");
                    if (usedDetachHelper)
                    {
                        await _captureTelnetSession.SendLineAsync("cd /d \"" + localDir + "\"");
                        await Task.Delay(80);
                        await _captureTelnetSession.SendLineAsync(
                            "LumiaCaptureEngine.exe --detach-bat \"CaptureSession\\capture_loop.bat\" \"CaptureSession\\" + DetachStatusFileName + "\"");
                    }
                    else
                    {
                        await _captureTelnetSession.SendLineAsync("cmd.exe /c \"" + batchFile.Path + "\"");
                    }

                    bool batchStarted = false;
                    DateTime startWaitDeadline = DateTime.UtcNow.AddMilliseconds(5000);
                    while (DateTime.UtcNow < startWaitDeadline)
                    {
                        IStorageItem startedFlag = await _sessionFolder.TryGetItemAsync("started.flag");
                        if (startedFlag != null)
                        {
                            batchStarted = true;
                            break;
                        }
                        await Task.Delay(120);
                    }

                    if (!batchStarted)
                    {
                        await CleanupFailedStartAsync();
                        EmitError("Не удалось запустить Legacy-захват (started.flag не создан за 5 сек). Проверь CMD Injector.");
                        return false;
                    }

                    if (usedDetachHelper)
                    {
                        string detachText = await ReadSessionTextFileAsync(_sessionFolder, DetachStatusFileName);
                        if (string.Equals(ParseKeyValue(detachText, "detached"), "1", StringComparison.Ordinal))
                        {
                            await CloseCaptureTelnetSessionAsync();
                        }
                        else
                        {
                            AppLogger.Warn("Legacy detach не удался — держим Telnet открытым до Стоп.");
                        }
                    }
                }

                _recordStartUtc = DateTime.UtcNow;
                _state = RecorderState.Recording;
                await WriteSessionMetaAsync(_sessionFolder, _recordStartUtc, wantNativeEngine, _activeSettings, audioOk);

                if (_activeSettings.ShowNotifications)
                {
                    ToastNotificationHelper.ShowRecordingToast(_activeSettings.GetSummaryText());
                }
                else
                {
                    ToastNotificationHelper.UpdateRecordingBadge(true);
                }

                if (_telemetryTimer != null)
                {
                    _telemetryTimer.Start();
                }

                EmitTelemetry(new CaptureTelemetry
                {
                    State = RecorderState.Recording,
                    Elapsed = TimeSpan.Zero,
                    FrameCount = _cachedNativeFrames,
                    EffectiveFps = _cachedNativeFps,
                    BufferMegabytes = _cachedNativeMb,
                    IsAudioRecording = audioOk,
                    IsBackgroundActive = _extSession != null,
                    ActiveResolutionText = _cachedNativeResText,
                    EngineTierText = _cachedNativeTierText,
                    StatusMessage = _isNativeEngineSession
                        ? string.Format(CultureInfo.InvariantCulture, "Идёт запись {0} ({1})...", _cachedNativeResText, _cachedNativeTierText)
                        : "Идёт запись (Legacy ScreenCapture)..."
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

        [MethodImpl(MethodImplOptions.NoInlining)]
        private async Task<bool> StartWgcFlowAsync()
        {
            if (!PlatformHelper.IsWindowsGraphicsCaptureSupported())
            {
                string msg = PlatformHelper.IsXbox
                    ? "Системный захват экрана Windows.Graphics.Capture не поддерживается песочницей Xbox для других игр (на Xbox системную запись игр делает Xbox Game DVR — кнопка Xbox -> Начать запись). Для записи через LumiaRec Pro на Xbox выбери режим «Mixed Reality / Камера» с USB-картой захвата."
                    : "Windows.Graphics.Capture доступен на Windows 10 (1803+) / 11 для ПК и Mixed Reality. Для старых систем выбери режим Lumia CMD или Камера.";
                EmitError(msg);
                return false;
            }

            GraphicsCaptureItem item = null;
            try
            {
                WindowsGraphicsCaptureService wgc = GetOrCreateWgcService();
                item = await wgc.PickCaptureItemAsync();
            }
            catch (Exception ex)
            {
                EmitError("Не удалось открыть выбор экрана/окна Windows: " + ex.Message);
                return false;
            }

            if (item == null)
            {
                EmitTelemetry(new CaptureTelemetry { State = RecorderState.Idle, StatusMessage = "Выбор экрана отменён" });
                return false;
            }

            if (!await RunCountdownAsync())
            {
                return false;
            }

            try
            {
                _sessionFolder = await ApplicationData.Current.LocalFolder.CreateFolderAsync(
                    SessionFolderName,
                    CreationCollisionOption.ReplaceExisting);

                await AcquireBackgroundResourcesAsync();

                bool shouldRecordMic = _activeSettings.RecordMicrophone && Math.Abs(_activeSettings.SpeedMultiplier - 1.0) < 0.01;
                bool audioOk = false;
                if (shouldRecordMic)
                {
                    audioOk = await _audioRecorder.StartAsync(_sessionFolder, _activeSettings.AudioQuality);
                }

                await _cueService.PlayCueAsync(AudioCueKind.RecordStart, _activeSettings.EnableSoundCues);

                WindowsGraphicsCaptureService wgc = GetOrCreateWgcService();
                bool started = await wgc.StartAsync(item, _sessionFolder, _activeSettings, OnWgcClosedUnexpectedly);
                if (!started)
                {
                    throw new InvalidOperationException("Не удалось запустить Windows Graphics Capture.");
                }

                _activeBackend = ActiveSessionBackend.WindowsGraphicsCapture;
                _recordStartUtc = DateTime.UtcNow;
                _state = RecorderState.Recording;

                if (_activeSettings.ShowNotifications)
                {
                    ToastNotificationHelper.ShowRecordingToast(_activeSettings.GetSummaryText());
                }
                else
                {
                    ToastNotificationHelper.UpdateRecordingBadge(true);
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
                    EffectiveFps = 0.0,
                    BufferMegabytes = 0.0,
                    IsAudioRecording = audioOk,
                    IsBackgroundActive = _extSession != null,
                    ActiveResolutionText = wgc.ActiveResolutionText,
                    EngineTierText = "WGC GPU",
                    StatusMessage = "Запись экрана Windows (" + item.DisplayName + ")..."
                });

                return true;
            }
            catch (Exception ex)
            {
                AppLogger.Error("Ошибка запуска WGC-захвата", ex);
                await CleanupFailedStartAsync();
                EmitError("Не удалось запустить захват экрана Windows: " + ex.Message);
                return false;
            }
        }

        private void OnWgcClosedUnexpectedly()
        {
            if (_state == RecorderState.Recording && !_isStopping)
            {
                var ignored = DispatchAsync(async () =>
                {
                    AppLogger.Info("Захватываемое окно/монитор закрыто, финализируем MP4...");
                    await StopRecordingAsync();
                });
            }
        }

        private async Task<bool> StartMixedRealityFlowAsync()
        {
            try
            {
                DeviceInformationCollection devs = await DeviceInformation.FindAllAsync(DeviceClass.VideoCapture);
                if (devs == null || devs.Count == 0)
                {
                    string hint = PlatformHelper.IsXbox
                        ? "Видеоустройство / USB-карта захвата не найдена на Xbox. Подключи USB-камеру/карту захвата или используй встроенный Xbox Game DVR для записи игр."
                        : "Камера, HoloLens MRC или USB-карта захвата не найдена.";
                    EmitError(hint);
                    return false;
                }
            }
            catch (Exception ex)
            {
                EmitError("Не удалось проверить видеоустройства: " + ex.Message);
                return false;
            }

            if (!await RunCountdownAsync())
            {
                return false;
            }

            try
            {
                await AcquireBackgroundResourcesAsync();
                await _cueService.PlayCueAsync(AudioCueKind.RecordStart, _activeSettings.EnableSoundCues);

                StorageFolder videosFolder = await _library.GetOrCreateVideosFolderAsync();
                bool ok = await _mrcService.StartAsync(videosFolder, _activeSettings);
                if (!ok)
                {
                    throw new InvalidOperationException("Не удалось запустить MediaCapture.");
                }

                _activeBackend = ActiveSessionBackend.MixedRealityCamera;
                _recordStartUtc = DateTime.UtcNow;
                _state = RecorderState.Recording;

                if (_activeSettings.ShowNotifications)
                {
                    ToastNotificationHelper.ShowRecordingToast(_activeSettings.GetSummaryText());
                }
                else
                {
                    ToastNotificationHelper.UpdateRecordingBadge(true);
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
                    EffectiveFps = _activeSettings.TargetFps,
                    BufferMegabytes = 0.0,
                    IsAudioRecording = _activeSettings.RecordMicrophone,
                    IsBackgroundActive = _extSession != null,
                    ActiveResolutionText = _mrcService.ActiveResolutionText,
                    EngineTierText = _mrcService.ActiveModeLabel,
                    StatusMessage = "Запись (" + _mrcService.ActiveModeLabel + ")..."
                });

                return true;
            }
            catch (Exception ex)
            {
                AppLogger.Error("Ошибка запуска Mixed Reality / Камеры", ex);
                await CleanupFailedStartAsync();
                EmitError("Не удалось запустить запись камеры/MRC: " + ex.Message);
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
                StatusMessage = _activeBackend == ActiveSessionBackend.WindowsGraphicsCapture
                    ? "Сохранение видео с экрана Windows..."
                    : (_activeBackend == ActiveSessionBackend.MixedRealityCamera
                        ? "Завершение камеры / Mixed Reality..."
                        : (_isNativeEngineSession ? "Завершение видеопотока H.264..." : "Завершение захвата кадров..."))
            });

            ToastNotificationHelper.ClearRecordingToast();

            if (_activeSettings != null)
            {
                await _cueService.PlayCueAsync(AudioCueKind.RecordStop, _activeSettings.EnableSoundCues);
            }

            if (_activeBackend == ActiveSessionBackend.WindowsGraphicsCapture)
            {
                await StopAndSaveWgcSessionAsync(recordedDuration);
                return;
            }

            if (_activeBackend == ActiveSessionBackend.MixedRealityCamera)
            {
                await StopAndSaveMrcSessionAsync(recordedDuration);
                return;
            }

            if (_isNativeEngineSession)
            {
                await StopAndSaveNativeSessionAsync(recordedDuration);
                return;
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

        [MethodImpl(MethodImplOptions.NoInlining)]
        private async Task StopAndSaveWgcSessionAsync(TimeSpan recordedDuration)
        {
            _state = RecorderState.Encoding;
            _encodingCts = new CancellationTokenSource();
            try
            {
                WindowsGraphicsCaptureService wgc = GetOrCreateWgcService();
                StorageFile videoFile = await wgc.StopAsync();
                StorageFile audioFile = await _audioRecorder.StopAsync();

                if (videoFile == null)
                {
                    throw new InvalidOperationException("Windows Graphics Capture не создал видеофайл.");
                }

                StorageFolder videosFolder = await _library.GetOrCreateVideosFolderAsync();
                StorageFile resultFile = null;

                if (audioFile != null)
                {
                    EmitTelemetry(new CaptureTelemetry
                    {
                        State = RecorderState.Encoding,
                        Elapsed = recordedDuration,
                        EncodingProgress = 35.0,
                        StatusMessage = "Склейка звука с экраном Windows..."
                    });

                    var progress = new Progress<double>(pct =>
                    {
                        EmitTelemetry(new CaptureTelemetry
                        {
                            State = RecorderState.Encoding,
                            Elapsed = recordedDuration,
                            EncodingProgress = pct,
                            StatusMessage = string.Format(CultureInfo.InvariantCulture, "Сохранение MP4... {0:0}%", pct)
                        });
                    });

                    try
                    {
                        resultFile = await _encoder.MergeVideoAndAudioAsync(
                            videoFile,
                            audioFile,
                            videosFolder,
                            _activeSettings ?? RecorderSettings.Load(),
                            progress,
                            _encodingCts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception mergeEx)
                    {
                        AppLogger.Warn("Ошибка склейки аудио WGC (" + mergeEx.Message + "), сохраняем видеопоток напрямую.");
                        resultFile = await _encoder.SaveReadyMp4Async(videoFile, videosFolder);
                    }
                }
                else
                {
                    EmitTelemetry(new CaptureTelemetry
                    {
                        State = RecorderState.Encoding,
                        Elapsed = recordedDuration,
                        EncodingProgress = 85.0,
                        StatusMessage = "Сохранение MP4 в Галерею..."
                    });
                    resultFile = await _encoder.SaveReadyMp4Async(videoFile, videosFolder);
                }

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
                AppLogger.Warn("Сохранение WGC-записи отменено.");
            }
            catch (Exception ex)
            {
                AppLogger.Error("Ошибка сохранения WGC-записи", ex);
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
                _activeBackend = ActiveSessionBackend.None;
                _state = RecorderState.Idle;
                EmitTelemetry(new CaptureTelemetry { State = RecorderState.Idle, StatusMessage = "Готов к записи" });
            }
        }

        private async Task StopAndSaveMrcSessionAsync(TimeSpan recordedDuration)
        {
            _state = RecorderState.Stopping;
            try
            {
                StorageFile saved = await _mrcService.StopAsync();
                if (saved == null)
                {
                    throw new InvalidOperationException("Не удалось сохранить видео из MediaCapture.");
                }

                BasicPropertiesInfo(saved, recordedDuration);
                var completedHandler = RecordingCompleted;
                if (completedHandler != null)
                {
                    await DispatchAsync(() => completedHandler(this, saved));
                }
            }
            catch (Exception ex)
            {
                AppLogger.Error("Ошибка остановки камеры/MRC", ex);
                EmitError(ex.Message);
            }
            finally
            {
                ReleaseBackgroundResources();
                _isStopping = false;
                _activeBackend = ActiveSessionBackend.None;
                _state = RecorderState.Idle;
                EmitTelemetry(new CaptureTelemetry { State = RecorderState.Idle, StatusMessage = "Готов к записи" });
            }
        }

        private async Task StopAndSaveNativeSessionAsync(TimeSpan recordedDuration)
        {
            _state = RecorderState.Encoding;
            bool delegatedToJpegEncoder = false;
            try
            {
                if (_sessionFolder == null)
                {
                    throw new InvalidOperationException("Папка сессии отсутствует.");
                }

                // Trigger instant stop in native engine AND stop mic simultaneously.
                try
                {
                    await _sessionFolder.CreateFileAsync("stop.flag", CreationCollisionOption.OpenIfExists);
                }
                catch
                {
                    // Ignore flag race.
                }

                StorageFile audioFile = await _audioRecorder.StopAsync();
                if (audioFile == null)
                {
                    audioFile = await FindValidAudioInFolderAsync(_sessionFolder, "mic_audio.m4a");
                }

                EmitTelemetry(new CaptureTelemetry
                {
                    State = RecorderState.Encoding,
                    Elapsed = recordedDuration,
                    EncodingProgress = 20.0,
                    StatusMessage = "Финализация видеопотока..."
                });

                bool doneArrived = await WaitForSessionFileAsync(_sessionFolder, "done.flag", 25000);
                await AppendLogFileToAppLoggerAsync(_sessionFolder, EngineLogFileName, "Engine");

                string doneText = await ReadSessionTextFileAsync(_sessionFolder, "done.flag");
                string doneMode = ParseKeyValue(doneText, "mode");
                string statusText = await ReadSessionTextFileAsync(_sessionFolder, EngineStatusFileName);
                string statusMode = ParseKeyValue(statusText, "mode");

                if (string.Equals(doneMode, "jpeg", StringComparison.OrdinalIgnoreCase) ||
                    (!doneArrived && string.Equals(statusMode, "jpeg", StringComparison.OrdinalIgnoreCase)))
                {
                    delegatedToJpegEncoder = true;
                    await EncodeCurrentSessionAsync(audioFile, recordedDuration);
                    return;
                }

                StorageFile rawVideoFile = null;
                for (int probeTry = 0; probeTry < 5; probeTry++)
                {
                    rawVideoFile = await FindValidMp4InFolderAsync(_sessionFolder, RawVideoFileName);
                    if (rawVideoFile != null)
                    {
                        break;
                    }
                    await Task.Delay(200);
                }

                if (rawVideoFile == null)
                {
                    if (string.Equals(statusMode, "jpeg", StringComparison.OrdinalIgnoreCase))
                    {
                        delegatedToJpegEncoder = true;
                        await EncodeCurrentSessionAsync(audioFile, recordedDuration);
                        return;
                    }

                    string msg = ParseKeyValue(doneText, "message");
                    string logTail = BuildLogTailSnippet(await ReadSessionTextFileAsync(_sessionFolder, EngineLogFileName), 3);
                    string tailSuffix = string.IsNullOrEmpty(logTail) ? string.Empty : " [" + logTail + "]";
                    throw new InvalidOperationException(
                        !string.IsNullOrEmpty(msg)
                            ? "Движок не сохранил видео: " + msg + tailSuffix
                            : (doneArrived
                                ? "Файл raw_video.mp4 пустой или повреждён." + tailSuffix
                                : "Таймаут финализации видеопотока H.264." + tailSuffix));
                }

                StorageFile finalSourceMp4 = rawVideoFile;

                if (audioFile != null)
                {
                    EmitTelemetry(new CaptureTelemetry
                    {
                        State = RecorderState.Encoding,
                        Elapsed = recordedDuration,
                        EncodingProgress = 55.0,
                        StatusMessage = "Склейка звука (без перекодирования)..."
                    });

                    await Task.Delay(150);

                    await DeleteSessionFileIfExistsAsync(_sessionFolder, MuxDoneFileName);
                    await DeleteSessionFileIfExistsAsync(_sessionFolder, FinalMuxedFileName);

                    if (_captureTelnetSession == null || !_captureTelnetSession.IsConnected)
                    {
                        await CloseCaptureTelnetSessionAsync();
                        _captureTelnetSession = await _telnet.OpenPersistentSessionAsync(_activeSettings.TelnetHost, _activeSettings.TelnetPort);
                    }

                    string localDir = ApplicationData.Current.LocalFolder.Path;
                    AppLogger.Info("Lossless remux видео + микрофона...");
                    await _captureTelnetSession.SendLineAsync("cd /d \"" + localDir + "\"");
                    await Task.Delay(80);
                    await _captureTelnetSession.SendLineAsync("LumiaCaptureEngine.exe --mux-dir \"" + SessionFolderName + "\"");

                    bool muxDone = await WaitForSessionFileAsync(_sessionFolder, MuxDoneFileName, 20000);
                    await AppendLogFileToAppLoggerAsync(_sessionFolder, MuxLogFileName, "Mux");

                    if (muxDone)
                    {
                        string muxStatus = await ReadSessionTextFileAsync(_sessionFolder, MuxDoneFileName);
                        string okVal = ParseKeyValue(muxStatus, "ok");
                        StorageFile muxedFile = null;
                        if (string.Equals(okVal, "1", StringComparison.Ordinal))
                        {
                            for (int mTry = 0; mTry < 3; mTry++)
                            {
                                muxedFile = await FindValidMp4InFolderAsync(_sessionFolder, FinalMuxedFileName);
                                if (muxedFile != null) break;
                                await Task.Delay(150);
                            }
                        }

                        if (string.Equals(okVal, "1", StringComparison.Ordinal) && muxedFile != null)
                        {
                            finalSourceMp4 = muxedFile;
                        }
                        else
                        {
                            AppLogger.Warn("Remux звука не удался (ok=" + okVal + "), сохраняем видео без микрофона.");
                        }
                    }
                    else
                    {
                        AppLogger.Warn("Таймаут remux звука, сохраняем видео без микрофона.");
                    }
                }

                await CloseCaptureTelnetSessionAsync();

                EmitTelemetry(new CaptureTelemetry
                {
                    State = RecorderState.Encoding,
                    Elapsed = recordedDuration,
                    EncodingProgress = 88.0,
                    StatusMessage = "Сохранение MP4 в Галерею..."
                });

                StorageFolder videosFolder = await _library.GetOrCreateVideosFolderAsync();
                StorageFile resultFile = await _encoder.SaveReadyMp4Async(finalSourceMp4, videosFolder);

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
            catch (Exception ex)
            {
                AppLogger.Error("Ошибка сохранения записи GPU", ex);
                EmitError(ex.Message);
            }
            finally
            {
                await CloseCaptureTelnetSessionAsync();
                _isNativeEngineSession = false;
                if (!delegatedToJpegEncoder)
                {
                    ReleaseBackgroundResources();
                    _isStopping = false;
                    _activeBackend = ActiveSessionBackend.None;
                    _state = RecorderState.Idle;
                    EmitTelemetry(new CaptureTelemetry { State = RecorderState.Idle, StatusMessage = "Готов к записи" });
                }
            }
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
                if (!PlatformHelper.IsMobile)
                {
                    EmitError("Серийные скриншоты CMD ScreenCapture работают на Windows 10 Mobile (с CMD Injector). На ПК / Xbox / VR используй системный скриншот или кнопку записи MP4.");
                }
                else
                {
                    EmitError(!string.IsNullOrEmpty(diag.ErrorMessage)
                        ? diag.ErrorMessage
                        : "CMD Injector или ScreenCapture.exe недоступны.");
                }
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
                _activeBackend = ActiveSessionBackend.None;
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

        public async Task<bool> TryReattachActiveSessionAsync()
        {
            if (_state == RecorderState.Recording)
            {
                ForceTelemetryRefresh();
                return true;
            }

            if (_state != RecorderState.Idle && _state != RecorderState.Error)
            {
                return false;
            }

            try
            {
                IStorageItem folderItem = await ApplicationData.Current.LocalFolder.TryGetItemAsync(SessionFolderName);
                var folder = folderItem as StorageFolder;
                if (folder == null)
                {
                    return false;
                }

                IStorageItem doneItem = await folder.TryGetItemAsync("done.flag");
                IStorageItem stopItem = await folder.TryGetItemAsync("stop.flag");
                if (doneItem != null || stopItem != null)
                {
                    return false;
                }

                string metaText = await ReadSessionTextFileAsync(folder, SessionMetaFileName);
                IStorageItem statusItem = await folder.TryGetItemAsync(EngineStatusFileName);
                var statusFile = statusItem as StorageFile;

                if (statusFile != null)
                {
                    bool isAlive = false;
                    var props = await statusFile.GetBasicPropertiesAsync();
                    TimeSpan age = DateTimeOffset.UtcNow - props.DateModified;
                    if (age.TotalSeconds >= -5.0 && age.TotalSeconds <= 15.0)
                    {
                        isAlive = true;
                    }
                    else
                    {
                        string snap1 = await ReadSessionTextFileAsync(folder, EngineStatusFileName);
                        await Task.Delay(450);
                        string snap2 = await ReadSessionTextFileAsync(folder, EngineStatusFileName);
                        int f1 = 0;
                        int f2 = 0;
                        int.TryParse(ParseKeyValue(snap1, "frames"), NumberStyles.Integer, CultureInfo.InvariantCulture, out f1);
                        int.TryParse(ParseKeyValue(snap2, "frames"), NumberStyles.Integer, CultureInfo.InvariantCulture, out f2);
                        if (f2 > f1 && f2 > 0)
                        {
                            isAlive = true;
                        }
                    }

                    if (!isAlive)
                    {
                        return false;
                    }

                    _sessionFolder = folder;
                    _isNativeEngineSession = true;
                    _activeBackend = ActiveSessionBackend.CmdNativeEngine;
                    _isStopping = false;
                    _autoStopTriggered = false;
                    _lastPolledNativeFrames = -1;
                    _lastPolledStatusModified = DateTimeOffset.MinValue;
                    _staleStatusTicks = 0;

                    _activeSettings = RecorderSettings.Load();
                    string savedHost = ParseKeyValue(metaText, "host");
                    if (!string.IsNullOrEmpty(savedHost))
                    {
                        _activeSettings.TelnetHost = savedHost;
                    }
                    int savedPort;
                    if (int.TryParse(ParseKeyValue(metaText, "port"), NumberStyles.Integer, CultureInfo.InvariantCulture, out savedPort) && savedPort > 0)
                    {
                        _activeSettings.TelnetPort = savedPort;
                    }

                    string statusText = await ReadSessionTextFileAsync(folder, EngineStatusFileName);
                    long startTicks;
                    if (long.TryParse(ParseKeyValue(metaText, "start_utc_ticks"), NumberStyles.Integer, CultureInfo.InvariantCulture, out startTicks) && startTicks > 0)
                    {
                        _recordStartUtc = new DateTime(startTicks, DateTimeKind.Utc);
                    }
                    else
                    {
                        double elapsedMs = 0.0;
                        double.TryParse(ParseKeyValue(statusText, "elapsed_ms"), NumberStyles.Float, CultureInfo.InvariantCulture, out elapsedMs);
                        _recordStartUtc = DateTime.UtcNow.AddMilliseconds(-Math.Max(0.0, elapsedMs));
                    }

                    await AcquireBackgroundResourcesAsync();
                    await PollNativeStatusAsync();

                    _state = RecorderState.Recording;
                    if (_telemetryTimer != null)
                    {
                        _telemetryTimer.Start();
                    }

                    ToastNotificationHelper.UpdateRecordingBadge(true);

                    EmitTelemetry(new CaptureTelemetry
                    {
                        State = RecorderState.Recording,
                        Elapsed = DateTime.UtcNow - _recordStartUtc,
                        FrameCount = _cachedNativeFrames,
                        EffectiveFps = _cachedNativeFps,
                        BufferMegabytes = _cachedNativeMb,
                        IsAudioRecording = _audioRecorder.IsRecording,
                        IsBackgroundActive = true,
                        ActiveResolutionText = _cachedNativeResText,
                        EngineTierText = _cachedNativeTierText,
                        StatusMessage = string.Format(
                            CultureInfo.InvariantCulture,
                            "Запись {0} ({1}) • {2:0.0} FPS",
                            _cachedNativeResText,
                            _cachedNativeTierText,
                            _cachedNativeFps)
                    });

                    AppLogger.Info("Восстановлена связь с активным фоновым процессом записи.");
                    return true;
                }

                // Check active detached Legacy batch session as well
                IStorageItem startedItem = await folder.TryGetItemAsync("started.flag");
                IStorageItem logItem = await folder.TryGetItemAsync("frames.log");
                var logFile = logItem as StorageFile;
                if (startedItem != null && logFile != null)
                {
                    var logProps = await logFile.GetBasicPropertiesAsync();
                    TimeSpan logAge = DateTimeOffset.UtcNow - logProps.DateModified;
                    if (logAge.TotalSeconds >= -5.0 && logAge.TotalSeconds <= 15.0)
                    {
                        _sessionFolder = folder;
                        _isNativeEngineSession = false;
                        _activeBackend = ActiveSessionBackend.CmdLegacyBatch;
                        _isStopping = false;
                        _autoStopTriggered = false;
                        _countedFrameNames.Clear();
                        _cachedFrameBytes = 0;
                        _telemetryTickCount = 0;
                        _activeSettings = RecorderSettings.Load();

                        long startTicks;
                        if (long.TryParse(ParseKeyValue(metaText, "start_utc_ticks"), NumberStyles.Integer, CultureInfo.InvariantCulture, out startTicks) && startTicks > 0)
                        {
                            _recordStartUtc = new DateTime(startTicks, DateTimeKind.Utc);
                        }
                        else
                        {
                            _recordStartUtc = logFile.DateCreated.UtcDateTime;
                        }

                        await AcquireBackgroundResourcesAsync();
                        _state = RecorderState.Recording;
                        if (_telemetryTimer != null)
                        {
                            _telemetryTimer.Start();
                        }

                        ToastNotificationHelper.UpdateRecordingBadge(true);
                        ForceTelemetryRefresh();
                        AppLogger.Info("Восстановлена связь с активной Legacy-записью.");
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("Ошибка проверки активной фоновой сессии: " + ex.Message);
            }

            return false;
        }

        private async void TelemetryTimer_Tick(object sender, object e)
        {
            if (_state != RecorderState.Recording)
            {
                return;
            }

            TimeSpan elapsed = DateTime.UtcNow - _recordStartUtc;
            _telemetryTickCount++;

            if (_activeBackend == ActiveSessionBackend.WindowsGraphicsCapture)
            {
                await TickWgcTelemetryAsync(elapsed);
                return;
            }

            if (_activeBackend == ActiveSessionBackend.MixedRealityCamera)
            {
                long mrcBytes = await _mrcService.GetLiveBytesAsync();
                double mrcMb = mrcBytes / (1024.0 * 1024.0);
                double approxFps = _activeSettings != null ? _activeSettings.TargetFps : 30.0;

                EmitTelemetry(new CaptureTelemetry
                {
                    State = RecorderState.Recording,
                    Elapsed = elapsed,
                    FrameCount = (int)Math.Round(elapsed.TotalSeconds * approxFps),
                    EffectiveFps = approxFps,
                    BufferMegabytes = mrcMb,
                    IsAudioRecording = _activeSettings != null && _activeSettings.RecordMicrophone,
                    IsBackgroundActive = _extSession != null,
                    ActiveResolutionText = _mrcService.ActiveResolutionText,
                    EngineTierText = _mrcService.ActiveModeLabel,
                    StatusMessage = string.Format(
                        CultureInfo.InvariantCulture,
                        "Запись {0} ({1})...",
                        _mrcService.ActiveResolutionText,
                        _mrcService.ActiveModeLabel)
                });

                if (_activeSettings != null &&
                    _activeSettings.MaxDurationSeconds > 0 &&
                    elapsed.TotalSeconds >= _activeSettings.MaxDurationSeconds &&
                    !_autoStopTriggered)
                {
                    _autoStopTriggered = true;
                    await StopRecordingAsync();
                }
                return;
            }

            if (_sessionFolder == null)
            {
                return;
            }

            if (_isNativeEngineSession)
            {
                await PollNativeStatusAsync();
                if (_state != RecorderState.Recording)
                {
                    return;
                }

                // Check if native engine already finished (e.g. reached --maxsec) or stalled unexpectedly
                try
                {
                    IStorageItem doneItem = await _sessionFolder.TryGetItemAsync("done.flag");
                    if (doneItem != null && !_autoStopTriggered && !_isStopping)
                    {
                        _autoStopTriggered = true;
                        AppLogger.Info("Движок завершил запись в фоне.");
                        await StopRecordingAsync();
                        return;
                    }
                }
                catch
                {
                    // Ignore transient check error.
                }

                if (_staleStatusTicks >= 30 && !_autoStopTriggered && !_isStopping)
                {
                    _autoStopTriggered = true;
                    AppLogger.Warn("Статус движка не обновлялся >15 сек, пробуем сохранить запись...");
                    await StopRecordingAsync();
                    return;
                }

                EmitTelemetry(new CaptureTelemetry
                {
                    State = RecorderState.Recording,
                    Elapsed = elapsed,
                    FrameCount = _cachedNativeFrames,
                    EffectiveFps = _cachedNativeFps,
                    BufferMegabytes = _cachedNativeMb,
                    IsAudioRecording = _audioRecorder.IsRecording,
                    IsBackgroundActive = true,
                    ActiveResolutionText = _cachedNativeResText,
                    EngineTierText = _cachedNativeTierText,
                    StatusMessage = string.Format(
                        CultureInfo.InvariantCulture,
                        "Запись {0} ({1}) • {2:0.0} FPS",
                        _cachedNativeResText,
                        _cachedNativeTierText,
                        _cachedNativeFps)
                });

                if (_activeSettings != null &&
                    _activeSettings.MaxDurationSeconds > 0 &&
                    elapsed.TotalSeconds >= _activeSettings.MaxDurationSeconds + 1.5 &&
                    !_autoStopTriggered)
                {
                    _autoStopTriggered = true;
                    await StopRecordingAsync();
                }
                return;
            }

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
                ActiveResolutionText = _activeSettings != null ? _activeSettings.GetResolutionLabel() : "Legacy",
                EngineTierText = "Legacy",
                StatusMessage = _extSession != null ? "Запись Legacy в фоне активна" : "Запись Legacy (ScreenCapture.exe)"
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

        private async Task PollNativeStatusAsync()
        {
            if (_sessionFolder == null)
            {
                return;
            }

            DateTimeOffset modified = _lastPolledStatusModified;
            try
            {
                IStorageItem item = await _sessionFolder.TryGetItemAsync(EngineStatusFileName);
                var sf = item as StorageFile;
                if (sf != null)
                {
                    var props = await sf.GetBasicPropertiesAsync();
                    modified = props.DateModified;
                }
            }
            catch
            {
                // Ignore property read race.
            }

            string text = await ReadSessionTextFileAsync(_sessionFolder, EngineStatusFileName);
            if (string.IsNullOrEmpty(text))
            {
                _staleStatusTicks++;
                return;
            }

            int frames;
            if (int.TryParse(ParseKeyValue(text, "frames"), NumberStyles.Integer, CultureInfo.InvariantCulture, out frames))
            {
                _cachedNativeFrames = frames;
            }

            double fps;
            if (double.TryParse(ParseKeyValue(text, "fps"), NumberStyles.Float, CultureInfo.InvariantCulture, out fps))
            {
                _cachedNativeFps = fps;
            }

            ulong bytes;
            if (ulong.TryParse(ParseKeyValue(text, "bytes"), NumberStyles.Integer, CultureInfo.InvariantCulture, out bytes))
            {
                _cachedNativeMb = bytes / (1024.0 * 1024.0);
            }

            string wStr = ParseKeyValue(text, "width");
            string hStr = ParseKeyValue(text, "height");
            if (!string.IsNullOrEmpty(wStr) && !string.IsNullOrEmpty(hStr))
            {
                _cachedNativeResText = wStr + "x" + hStr;
            }

            string tierName = ParseKeyValue(text, "tier_name");
            if (!string.IsNullOrEmpty(tierName))
            {
                _cachedNativeTierText = tierName;
            }
            else if (string.Equals(ParseKeyValue(text, "mode"), "jpeg", StringComparison.OrdinalIgnoreCase))
            {
                _cachedNativeTierText = "DXGI-JPEG";
            }

            if (_cachedNativeFrames != _lastPolledNativeFrames || modified != _lastPolledStatusModified)
            {
                _lastPolledNativeFrames = _cachedNativeFrames;
                _lastPolledStatusModified = modified;
                _staleStatusTicks = 0;
            }
            else
            {
                _staleStatusTicks++;
            }
        }

        private static async Task WriteEngineConfigAsync(
            StorageFolder folder,
            string outPath,
            string statusPath,
            string stopFlagPath,
            string doneFlagPath,
            string logPath,
            string detachStatusPath,
            string framesDir,
            int resPreset,
            int targetFps,
            int bitrateBps,
            int maxSeconds,
            double speedMultiplier)
        {
            if (folder == null)
            {
                return;
            }

            StorageFile cfgFile = await folder.CreateFileAsync(EngineConfigFileName, CreationCollisionOption.ReplaceExisting);
            var sb = new StringBuilder();
            sb.AppendLine("out=" + (outPath ?? string.Empty));
            sb.AppendLine("status=" + (statusPath ?? string.Empty));
            sb.AppendLine("stop=" + (stopFlagPath ?? string.Empty));
            sb.AppendLine("done=" + (doneFlagPath ?? string.Empty));
            sb.AppendLine("log=" + (logPath ?? string.Empty));
            sb.AppendLine("detach_status=" + (detachStatusPath ?? string.Empty));
            sb.AppendLine("frames_dir=" + (framesDir ?? string.Empty));
            sb.AppendLine("res=" + resPreset.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("fps=" + targetFps.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("bitrate=" + bitrateBps.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("maxsec=" + maxSeconds.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("speed=" + speedMultiplier.ToString("0.##", CultureInfo.InvariantCulture));
            await FileIO.WriteBytesAsync(cfgFile, Utf8NoBom.GetBytes(sb.ToString()));
        }

        private static string BuildLogTailSnippet(string logText, int maxLines)
        {
            if (string.IsNullOrWhiteSpace(logText) || maxLines <= 0)
            {
                return string.Empty;
            }

            string[] lines = logText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0)
            {
                return string.Empty;
            }

            int start = Math.Max(0, lines.Length - maxLines);
            var sb = new StringBuilder();
            for (int i = start; i < lines.Length; i++)
            {
                string trimmed = lines[i].Trim();
                if (trimmed.Length == 0) continue;
                if (sb.Length > 0) sb.Append(" | ");
                sb.Append(trimmed);
            }

            string joined = sb.ToString();
            if (joined.Length > 260)
            {
                joined = joined.Substring(joined.Length - 260);
            }
            return joined;
        }

        private static async Task WriteSessionMetaAsync(
            StorageFolder folder,
            DateTime startUtc,
            bool isNative,
            RecorderSettings settings,
            bool micActive)
        {
            if (folder == null)
            {
                return;
            }
            try
            {
                StorageFile file = await folder.CreateFileAsync(SessionMetaFileName, CreationCollisionOption.ReplaceExisting);
                var sb = new StringBuilder();
                sb.AppendLine("start_utc_ticks=" + startUtc.Ticks.ToString(CultureInfo.InvariantCulture));
                sb.AppendLine("mode=" + (isNative ? "native" : "legacy"));
                sb.AppendLine("mic=" + (micActive ? "1" : "0"));
                if (settings != null)
                {
                    sb.AppendLine("host=" + (settings.TelnetHost ?? "127.0.0.1"));
                    sb.AppendLine("port=" + settings.TelnetPort.ToString(CultureInfo.InvariantCulture));
                    sb.AppendLine("summary=" + settings.GetSummaryText());
                }
                await FileIO.WriteBytesAsync(file, Utf8NoBom.GetBytes(sb.ToString()));
            }
            catch
            {
                // Ignore metadata write error.
            }
        }

        private static async Task<StorageFile> FindValidAudioInFolderAsync(StorageFolder folder, string fileName)
        {
            return await FindValidMp4InFolderAsync(folder, fileName);
        }

        private static async Task<StorageFile> WriteLegacyCaptureBatchAsync(StorageFolder sessionFolder, RecorderSettings settings)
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
            sb.AppendLine("\"%ScreenCap%\" \"%FramesDir%\\f_!Padded!.jpg\"");
            if (settings.FrameDelaySeconds > 0)
            {
                sb.AppendLine("if exist \"%SystemRoot%\\System32\\sleep.exe\" sleep.exe " + settings.FrameDelaySeconds);
            }
            sb.AppendLine("if exist \"%StopFlag%\" goto Done");
            sb.AppendLine("if !Num! GEQ " + MaxCaptureFrames + " goto Done");
            sb.AppendLine("goto Loop");
            sb.AppendLine(":Done");
            sb.AppendLine(">\"%DoneFlag%\" echo done");
            sb.AppendLine("goto :EOF");

            await FileIO.WriteBytesAsync(batFile, Utf8NoBom.GetBytes(sb.ToString()));
            return batFile;
        }

        private static async Task<StorageFile> FindValidMp4InFolderAsync(StorageFolder folder, string fileName)
        {
            if (folder == null || string.IsNullOrEmpty(fileName))
            {
                return null;
            }
            try
            {
                IStorageItem item = await folder.TryGetItemAsync(fileName);
                var file = item as StorageFile;
                if (file != null)
                {
                    var props = await file.GetBasicPropertiesAsync();
                    if (props.Size > 1024)
                    {
                        return file;
                    }
                }
            }
            catch
            {
                // Ignore storage probe error.
            }
            return null;
        }

        private static async Task<bool> WaitForSessionFileAsync(StorageFolder folder, string fileName, int timeoutMs)
        {
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                try
                {
                    IStorageItem item = await folder.TryGetItemAsync(fileName);
                    if (item != null)
                    {
                        await Task.Delay(60);
                        return true;
                    }
                }
                catch
                {
                    // Ignore transient check failure.
                }
                await Task.Delay(120);
            }
            return false;
        }

        private static async Task<string> ReadSessionTextFileAsync(StorageFolder folder, string fileName)
        {
            if (folder == null || string.IsNullOrEmpty(fileName))
            {
                return string.Empty;
            }
            try
            {
                IStorageItem item = await folder.TryGetItemAsync(fileName);
                var file = item as StorageFile;
                if (file == null)
                {
                    return string.Empty;
                }

                using (Stream stream = await file.OpenStreamForReadAsync())
                {
                    byte[] buffer = new byte[16384];
                    int read = await stream.ReadAsync(buffer, 0, buffer.Length);
                    if (read <= 0)
                    {
                        return string.Empty;
                    }
                    return Encoding.UTF8.GetString(buffer, 0, read);
                }
            }
            catch
            {
                return string.Empty;
            }
        }

        private static async Task AppendLogFileToAppLoggerAsync(StorageFolder folder, string fileName, string prefix)
        {
            string logText = await ReadSessionTextFileAsync(folder, fileName);
            if (string.IsNullOrWhiteSpace(logText))
            {
                return;
            }

            string[] lines = logText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < lines.Length; i++)
            {
                AppLogger.Info("[" + prefix + "] " + lines[i].Trim());
            }
        }

        private static async Task DeleteSessionFileIfExistsAsync(StorageFolder folder, string fileName)
        {
            if (folder == null || string.IsNullOrEmpty(fileName))
            {
                return;
            }
            try
            {
                IStorageItem item = await folder.TryGetItemAsync(fileName);
                if (item != null)
                {
                    await item.DeleteAsync(StorageDeleteOption.PermanentDelete);
                }
            }
            catch
            {
                // Ignore delete error.
            }
        }

        private static string ParseKeyValue(string text, string key)
        {
            if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(key))
            {
                return string.Empty;
            }

            string prefix = key + "=";
            string[] lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return line.Substring(prefix.Length).Trim();
                }
            }
            return string.Empty;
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
                    AppLogger.Warn("ExtendedExecution отклонён системой (" + result + "). Запись работает через внешний процесс.");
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

        [MethodImpl(MethodImplOptions.NoInlining)]
        private async Task TickWgcTelemetryAsync(TimeSpan elapsed)
        {
            WindowsGraphicsCaptureService wgc = GetOrCreateWgcService();
            long bytes = await wgc.GetLiveBytesAsync();
            if (_state != RecorderState.Recording)
            {
                return;
            }

            double mb = bytes / (1024.0 * 1024.0);
            int frames = wgc.CapturedFrames;
            double fps = wgc.CurrentFps;
            if (fps <= 0.1 && elapsed.TotalSeconds > 0.25 && frames > 0)
            {
                fps = frames / elapsed.TotalSeconds;
            }

            EmitTelemetry(new CaptureTelemetry
            {
                State = RecorderState.Recording,
                Elapsed = elapsed,
                FrameCount = frames,
                EffectiveFps = fps,
                BufferMegabytes = mb,
                IsAudioRecording = _audioRecorder.IsRecording,
                IsBackgroundActive = _extSession != null,
                ActiveResolutionText = wgc.ActiveResolutionText,
                EngineTierText = "WGC GPU",
                StatusMessage = string.Format(
                    CultureInfo.InvariantCulture,
                    "Запись {0} (WGC GPU) • {1:0.0} FPS",
                    wgc.ActiveResolutionText,
                    fps)
            });

            if (_activeSettings != null &&
                _activeSettings.MaxDurationSeconds > 0 &&
                elapsed.TotalSeconds >= _activeSettings.MaxDurationSeconds &&
                !_autoStopTriggered)
            {
                _autoStopTriggered = true;
                await StopRecordingAsync();
            }
        }

        private async Task CleanupFailedStartAsync()
        {
            if (_telemetryTimer != null)
            {
                _telemetryTimer.Stop();
            }
            if (_wgcService != null && _wgcService.IsRecording)
            {
                try { await _wgcService.StopAsync(); } catch { }
            }
            if (_mrcService.IsRecording)
            {
                try { await _mrcService.StopAsync(); } catch { }
            }
            if (_sessionFolder != null)
            {
                try
                {
                    await _sessionFolder.CreateFileAsync("stop.flag", CreationCollisionOption.OpenIfExists);
                }
                catch
                {
                    // Ignore stop flag creation failure.
                }
            }
            await CloseCaptureTelnetSessionAsync();
            await _audioRecorder.StopAsync();
            ReleaseBackgroundResources();
            ToastNotificationHelper.ClearRecordingToast();
            _isNativeEngineSession = false;
            _activeBackend = ActiveSessionBackend.None;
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
