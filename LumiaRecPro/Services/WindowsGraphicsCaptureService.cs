using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using LumiaRecPro.Models;
using Windows.Foundation.Metadata;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Media.Core;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Storage;
using Windows.Storage.Streams;

namespace LumiaRecPro.Services
{
    public sealed class WindowsGraphicsCaptureService
    {
        private static readonly Guid IidDxgiDevice = new Guid("54ec77fa-1377-44e6-8c32-88fd5f44c84c");

        [DllImport("d3d11.dll", EntryPoint = "D3D11CreateDevice", CallingConvention = CallingConvention.StdCall)]
        private static extern int D3D11CreateDeviceNative(
            IntPtr pAdapter,
            int driverType,
            IntPtr software,
            uint flags,
            IntPtr pFeatureLevels,
            uint featureLevels,
            uint sdkVersion,
            out IntPtr ppDevice,
            out int pFeatureLevel,
            out IntPtr ppImmediateContext);

        [DllImport("d3d11.dll", EntryPoint = "CreateDirect3D11DeviceFromDXGIDevice", CallingConvention = CallingConvention.StdCall)]
        private static extern int CreateDirect3D11DeviceFromDXGIDeviceNative(
            IntPtr dxgiDevice,
            out IntPtr graphicsDevice);

        private readonly object _frameLock = new object();
        private readonly object _fpsLock = new object();
        private readonly Queue<long> _frameTicksWindow = new Queue<long>(36);

        private IDirect3DDevice _d3dDevice;
        private GraphicsCaptureItem _item;
        private Direct3D11CaptureFramePool _framePool;
        private GraphicsCaptureSession _session;
        private MediaStreamSource _mediaStreamSource;
        private MediaTranscoder _transcoder;
        private IRandomAccessStream _outputStream;
        private Task _transcodeTask;

        private Direct3D11CaptureFrame _pendingFrame;
        private Direct3D11CaptureFrame _retainedCur;
        private Direct3D11CaptureFrame _retainedPrev;

        private AutoResetEvent _frameEvent;
        private ManualResetEvent _stopEvent;
        private WaitHandle[] _waitHandles;

        private TimeSpan? _firstFrameSystemTime;
        private TimeSpan _lastSamplePts;
        private TimeSpan _frameStep;
        private Stopwatch _wallClock;
        private double _speedMultiplier = 1.0;

        private volatile bool _isRecording;
        private volatile bool _stopRequested;
        private volatile bool _itemClosed;
        private Action _onClosedUnexpectedly;

        private int _capturedFrames;
        private double _currentFps;
        private string _activeResolutionText = string.Empty;
        private StorageFile _outputVideoFile;

        public bool IsRecording
        {
            get { return _isRecording; }
        }

        public int CapturedFrames
        {
            get { return _capturedFrames; }
        }

        public double CurrentFps
        {
            get { return _currentFps; }
        }

        public string ActiveResolutionText
        {
            get { return _activeResolutionText; }
        }

        public StorageFile OutputVideoFile
        {
            get { return _outputVideoFile; }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public async Task<GraphicsCaptureItem> PickCaptureItemAsync()
        {
            var picker = new GraphicsCapturePicker();
            return await picker.PickSingleItemAsync();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public async Task<bool> StartAsync(
            GraphicsCaptureItem item,
            StorageFolder sessionFolder,
            RecorderSettings settings,
            Action onClosedUnexpectedly)
        {
            if (item == null || sessionFolder == null || settings == null)
            {
                return false;
            }

            CleanupInternal();

            try
            {
                _item = item;
                _onClosedUnexpectedly = onClosedUnexpectedly;
                _speedMultiplier = settings.SpeedMultiplier > 0.01 ? settings.SpeedMultiplier : 1.0;

                int srcWidth = Math.Max(160, (item.Size.Width / 2) * 2);
                int srcHeight = Math.Max(160, (item.Size.Height / 2) * 2);

                uint outW;
                uint outH;
                VideoEncoderService.ComputeTargetDimensions((uint)srcWidth, (uint)srcHeight, settings.Resolution, out outW, out outH);
                _activeResolutionText = string.Format(CultureInfo.InvariantCulture, "{0}x{1}", outW, outH);

                int targetFps = Math.Max(1, Math.Min(60, settings.TargetFps));
                _frameStep = TimeSpan.FromTicks(TimeSpan.TicksPerSecond / targetFps);
                _lastSamplePts = TimeSpan.Zero;
                _firstFrameSystemTime = null;
                _capturedFrames = 0;
                _currentFps = 0.0;
                _stopRequested = false;
                _itemClosed = false;

                lock (_fpsLock)
                {
                    _frameTicksWindow.Clear();
                }

                _d3dDevice = CreateWinRtD3D11Device();
                if (_d3dDevice == null)
                {
                    throw new InvalidOperationException("Не удалось инициализировать Direct3D 11 устройство для захвата экрана.");
                }

                _frameEvent = new AutoResetEvent(false);
                _stopEvent = new ManualResetEvent(false);
                _waitHandles = new WaitHandle[] { _stopEvent, _frameEvent };

                _outputVideoFile = await sessionFolder.CreateFileAsync("wgc_video.mp4", CreationCollisionOption.ReplaceExisting);
                _outputStream = await _outputVideoFile.OpenAsync(FileAccessMode.ReadWrite);

                var poolSize = new SizeInt32 { Width = srcWidth, Height = srcHeight };
                if (ApiInformation.IsMethodPresent("Windows.Graphics.Capture.Direct3D11CaptureFramePool", "CreateFreeThreaded"))
                {
                    _framePool = CreateFreeThreadedPoolNoInline(_d3dDevice, poolSize);
                }
                else
                {
                    _framePool = Direct3D11CaptureFramePool.Create(
                        _d3dDevice,
                        DirectXPixelFormat.B8G8R8A8UIntNormalized,
                        4,
                        poolSize);
                }

                _framePool.FrameArrived += FramePool_FrameArrived;
                _item.Closed += Item_Closed;

                _session = _framePool.CreateCaptureSession(_item);
                if (ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession", "IsCursorCaptureEnabled"))
                {
                    TryEnableCursorCaptureNoInline(_session, true);
                }

                var inputProps = VideoEncodingProperties.CreateUncompressed(MediaEncodingSubtypes.Bgra8, (uint)srcWidth, (uint)srcHeight);
                inputProps.FrameRate.Numerator = (uint)targetFps;
                inputProps.FrameRate.Denominator = 1;
                inputProps.PixelAspectRatio.Numerator = 1;
                inputProps.PixelAspectRatio.Denominator = 1;

                var videoDesc = new VideoStreamDescriptor(inputProps);
                _mediaStreamSource = new MediaStreamSource(videoDesc);
                _mediaStreamSource.BufferTime = TimeSpan.Zero;
                _mediaStreamSource.Starting += MediaStreamSource_Starting;
                _mediaStreamSource.SampleRequested += MediaStreamSource_SampleRequested;

                var profile = new MediaEncodingProfile();
                profile.Container.Subtype = "MPEG4";
                profile.Video.Subtype = "H264";
                profile.Video.Width = outW;
                profile.Video.Height = outH;
                profile.Video.Bitrate = (uint)(Math.Max(1, settings.BitrateMbps) * 1000000);
                profile.Video.FrameRate.Numerator = (uint)targetFps;
                profile.Video.FrameRate.Denominator = 1;
                profile.Video.PixelAspectRatio.Numerator = 1;
                profile.Video.PixelAspectRatio.Denominator = 1;

                _transcoder = new MediaTranscoder
                {
                    HardwareAccelerationEnabled = true
                };

                _wallClock = Stopwatch.StartNew();
                _isRecording = true;
                _session.StartCapture();

                PrepareTranscodeResult prep = await _transcoder.PrepareMediaStreamSourceTranscodeAsync(
                    _mediaStreamSource,
                    _outputStream,
                    profile);

                if (!prep.CanTranscode)
                {
                    throw new InvalidOperationException("MediaTranscoder не смог запустить H.264 поток: " + prep.FailureReason);
                }

                _transcodeTask = prep.TranscodeAsync().AsTask();
                AppLogger.Info(string.Format(
                    CultureInfo.InvariantCulture,
                    "WGC GPU захват запущен: {0} -> {1} @ {2} FPS ({3} Мбит/с).",
                    item.DisplayName,
                    _activeResolutionText,
                    targetFps,
                    settings.BitrateMbps));

                return true;
            }
            catch
            {
                CleanupInternal();
                throw;
            }
        }

        public async Task<long> GetLiveBytesAsync()
        {
            if (_outputVideoFile == null)
            {
                return 0L;
            }
            try
            {
                if (_outputStream != null)
                {
                    ulong pos = _outputStream.Size;
                    if (pos > 0)
                    {
                        return (long)pos;
                    }
                }
                var props = await _outputVideoFile.GetBasicPropertiesAsync();
                return (long)props.Size;
            }
            catch
            {
                return 0L;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public async Task<StorageFile> StopAsync()
        {
            if (!_isRecording && _transcodeTask == null)
            {
                return null;
            }

            _stopRequested = true;
            if (_stopEvent != null)
            {
                _stopEvent.Set();
            }

            Task transcode = _transcodeTask;
            if (transcode != null)
            {
                try
                {
                    await Task.WhenAny(transcode, Task.Delay(15000));
                    if (transcode.IsFaulted && transcode.Exception != null)
                    {
                        AppLogger.Warn("Предупреждение при завершении WGC transcode: " + transcode.Exception.GetBaseException().Message);
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("Ошибка ожидания финализации WGC: " + ex.Message);
                }
            }

            if (_outputStream != null)
            {
                try
                {
                    await _outputStream.FlushAsync();
                }
                catch
                {
                    // Ignore flush errors on stream finalize.
                }
            }

            StorageFile saved = _outputVideoFile;
            CleanupInternal();

            if (saved != null)
            {
                try
                {
                    var props = await saved.GetBasicPropertiesAsync();
                    if (props.Size > 1024)
                    {
                        return saved;
                    }
                }
                catch
                {
                    // Ignore file property error.
                }
            }

            return null;
        }

        private void FramePool_FrameArrived(Direct3D11CaptureFramePool sender, object args)
        {
            if (_stopRequested || _itemClosed)
            {
                return;
            }

            Direct3D11CaptureFrame frame = null;
            try
            {
                frame = sender.TryGetNextFrame();
            }
            catch
            {
                return;
            }

            if (frame == null)
            {
                return;
            }

            Direct3D11CaptureFrame discarded = null;
            lock (_frameLock)
            {
                discarded = _pendingFrame;
                _pendingFrame = frame;
            }

            if (discarded != null)
            {
                try { discarded.Dispose(); } catch { }
            }

            AutoResetEvent ev = _frameEvent;
            if (ev != null)
            {
                try { ev.Set(); } catch { }
            }
        }

        private void Item_Closed(GraphicsCaptureItem sender, object args)
        {
            _itemClosed = true;
            if (_stopEvent != null)
            {
                try { _stopEvent.Set(); } catch { }
            }

            if (!_stopRequested)
            {
                Action cb = _onClosedUnexpectedly;
                if (cb != null)
                {
                    cb();
                }
            }
        }

        private void MediaStreamSource_Starting(MediaStreamSource sender, MediaStreamSourceStartingEventArgs args)
        {
            try
            {
                DateTime deadline = DateTime.UtcNow.AddSeconds(5);
                while (!_stopRequested && !_itemClosed && DateTime.UtcNow < deadline)
                {
                    lock (_frameLock)
                    {
                        if (_pendingFrame != null)
                        {
                            _firstFrameSystemTime = _pendingFrame.SystemRelativeTime;
                            break;
                        }
                    }

                    WaitHandle[] handles = _waitHandles;
                    if (handles == null)
                    {
                        break;
                    }
                    int signaled = WaitHandle.WaitAny(handles, 250);
                    if (signaled == 0)
                    {
                        break;
                    }
                }
            }
            catch
            {
                // Ignore wait cancellation.
            }

            args.Request.SetActualStartPosition(TimeSpan.Zero);
        }

        private void MediaStreamSource_SampleRequested(MediaStreamSource sender, MediaStreamSourceSampleRequestedEventArgs args)
        {
            if (_stopRequested || _itemClosed)
            {
                args.Request.Sample = null;
                return;
            }

            try
            {
                Direct3D11CaptureFrame nextFrame = TakePendingFrame();
                if (nextFrame == null)
                {
                    WaitHandle[] handles = _waitHandles;
                    if (handles == null)
                    {
                        args.Request.Sample = null;
                        return;
                    }

                    int signaled = WaitHandle.WaitAny(handles, 250);
                    if (_stopRequested || _itemClosed || signaled == 0)
                    {
                        args.Request.Sample = null;
                        return;
                    }

                    nextFrame = TakePendingFrame();
                }

                if (nextFrame != null)
                {
                    PromoteRetainedFrame(nextFrame);

                    if (!_firstFrameSystemTime.HasValue)
                    {
                        _firstFrameSystemTime = nextFrame.SystemRelativeTime;
                    }

                    long rawTicks = Math.Max(0L, (nextFrame.SystemRelativeTime - _firstFrameSystemTime.Value).Ticks);
                    TimeSpan scaledPts = TimeSpan.FromTicks((long)(rawTicks / _speedMultiplier));
                    if (scaledPts <= _lastSamplePts && _capturedFrames > 0)
                    {
                        scaledPts = _lastSamplePts + TimeSpan.FromTicks(Math.Max(1000L, _frameStep.Ticks / 4));
                    }
                    _lastSamplePts = scaledPts;

                    var sample = MediaStreamSample.CreateFromDirect3D11Surface(nextFrame.Surface, scaledPts);
                    args.Request.Sample = sample;
                    RecordCapturedFrameMetric();
                    return;
                }

                // Screen stayed static for 250ms: re-emit last captured surface with monotonic timestamp.
                Direct3D11CaptureFrame holdFrame;
                lock (_frameLock)
                {
                    holdFrame = _retainedCur;
                }

                if (holdFrame != null && !_stopRequested && !_itemClosed)
                {
                    long wallTicks = _wallClock != null ? _wallClock.Elapsed.Ticks : 0L;
                    TimeSpan fallbackPts = TimeSpan.FromTicks((long)(wallTicks / _speedMultiplier));
                    TimeSpan minNext = _lastSamplePts + _frameStep;
                    TimeSpan pts = fallbackPts > minNext ? fallbackPts : minNext;
                    _lastSamplePts = pts;

                    var sample = MediaStreamSample.CreateFromDirect3D11Surface(holdFrame.Surface, pts);
                    args.Request.Sample = sample;
                    RecordCapturedFrameMetric();
                    return;
                }

                args.Request.Sample = null;
            }
            catch (Exception ex)
            {
                AppLogger.Warn("WGC SampleRequested прерван: " + ex.Message);
                args.Request.Sample = null;
            }
        }

        private Direct3D11CaptureFrame TakePendingFrame()
        {
            lock (_frameLock)
            {
                Direct3D11CaptureFrame f = _pendingFrame;
                _pendingFrame = null;
                return f;
            }
        }

        private void PromoteRetainedFrame(Direct3D11CaptureFrame newest)
        {
            Direct3D11CaptureFrame toDispose = null;
            lock (_frameLock)
            {
                toDispose = _retainedPrev;
                _retainedPrev = _retainedCur;
                _retainedCur = newest;
            }

            if (toDispose != null)
            {
                try { toDispose.Dispose(); } catch { }
            }
        }

        private void RecordCapturedFrameMetric()
        {
            _capturedFrames++;
            long nowTicks = Stopwatch.GetTimestamp();
            lock (_fpsLock)
            {
                _frameTicksWindow.Enqueue(nowTicks);
                while (_frameTicksWindow.Count > 32)
                {
                    _frameTicksWindow.Dequeue();
                }

                if (_frameTicksWindow.Count >= 2 && Stopwatch.Frequency > 0)
                {
                    long oldest = _frameTicksWindow.Peek();
                    double dt = (double)(nowTicks - oldest) / Stopwatch.Frequency;
                    if (dt > 0.02)
                    {
                        _currentFps = (_frameTicksWindow.Count - 1) / dt;
                    }
                }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Direct3D11CaptureFramePool CreateFreeThreadedPoolNoInline(IDirect3DDevice device, SizeInt32 size)
        {
            return Direct3D11CaptureFramePool.CreateFreeThreaded(
                device,
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                4,
                size);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void TryEnableCursorCaptureNoInline(GraphicsCaptureSession session, bool enabled)
        {
            try
            {
                session.IsCursorCaptureEnabled = enabled;
            }
            catch
            {
                // Ignore if OS build does not expose cursor toggle on this session.
            }
        }

        private static IDirect3DDevice CreateWinRtD3D11Device()
        {
            IntPtr d3dDevicePtr = IntPtr.Zero;
            IntPtr d3dContextPtr = IntPtr.Zero;
            IntPtr dxgiDevicePtr = IntPtr.Zero;
            IntPtr winrtDevicePtr = IntPtr.Zero;

            try
            {
                int featureLevel;
                // 1 = D3D_DRIVER_TYPE_HARDWARE, 0x20 = D3D11_CREATE_DEVICE_BGRA_SUPPORT, 7 = D3D11_SDK_VERSION
                int hr = D3D11CreateDeviceNative(
                    IntPtr.Zero,
                    1,
                    IntPtr.Zero,
                    0x20u,
                    IntPtr.Zero,
                    0u,
                    7u,
                    out d3dDevicePtr,
                    out featureLevel,
                    out d3dContextPtr);

                if (hr < 0 || d3dDevicePtr == IntPtr.Zero)
                {
                    // 5 = D3D_DRIVER_TYPE_WARP fallback
                    hr = D3D11CreateDeviceNative(
                        IntPtr.Zero,
                        5,
                        IntPtr.Zero,
                        0x20u,
                        IntPtr.Zero,
                        0u,
                        7u,
                        out d3dDevicePtr,
                        out featureLevel,
                        out d3dContextPtr);
                }

                if (hr < 0 || d3dDevicePtr == IntPtr.Zero)
                {
                    return null;
                }

                Guid iid = IidDxgiDevice;
                int qiHr = Marshal.QueryInterface(d3dDevicePtr, ref iid, out dxgiDevicePtr);
                if (qiHr < 0 || dxgiDevicePtr == IntPtr.Zero)
                {
                    return null;
                }

                int createHr = CreateDirect3D11DeviceFromDXGIDeviceNative(dxgiDevicePtr, out winrtDevicePtr);
                if (createHr < 0 || winrtDevicePtr == IntPtr.Zero)
                {
                    return null;
                }

                return Marshal.GetObjectForIUnknown(winrtDevicePtr) as IDirect3DDevice;
            }
            finally
            {
                if (winrtDevicePtr != IntPtr.Zero) Marshal.Release(winrtDevicePtr);
                if (dxgiDevicePtr != IntPtr.Zero) Marshal.Release(dxgiDevicePtr);
                if (d3dContextPtr != IntPtr.Zero) Marshal.Release(d3dContextPtr);
                if (d3dDevicePtr != IntPtr.Zero) Marshal.Release(d3dDevicePtr);
            }
        }

        private void CleanupInternal()
        {
            _isRecording = false;
            _stopRequested = true;
            _onClosedUnexpectedly = null;
            _transcodeTask = null;

            if (_wallClock != null)
            {
                try { _wallClock.Stop(); } catch { }
                _wallClock = null;
            }

            if (_mediaStreamSource != null)
            {
                try
                {
                    _mediaStreamSource.Starting -= MediaStreamSource_Starting;
                    _mediaStreamSource.SampleRequested -= MediaStreamSource_SampleRequested;
                }
                catch { }
                _mediaStreamSource = null;
            }

            _transcoder = null;

            if (_session != null)
            {
                try { _session.Dispose(); } catch { }
                _session = null;
            }

            if (_framePool != null)
            {
                try
                {
                    _framePool.FrameArrived -= FramePool_FrameArrived;
                    _framePool.Dispose();
                }
                catch { }
                _framePool = null;
            }

            if (_item != null)
            {
                try { _item.Closed -= Item_Closed; } catch { }
                _item = null;
            }

            lock (_frameLock)
            {
                if (_pendingFrame != null) { try { _pendingFrame.Dispose(); } catch { } _pendingFrame = null; }
                if (_retainedCur != null) { try { _retainedCur.Dispose(); } catch { } _retainedCur = null; }
                if (_retainedPrev != null) { try { _retainedPrev.Dispose(); } catch { } _retainedPrev = null; }
            }

            if (_outputStream != null)
            {
                try { _outputStream.Dispose(); } catch { }
                _outputStream = null;
            }

            if (_d3dDevice != null)
            {
                try { _d3dDevice.Dispose(); } catch { }
                _d3dDevice = null;
            }

            _waitHandles = null;
            if (_frameEvent != null)
            {
                try { _frameEvent.Dispose(); } catch { }
                _frameEvent = null;
            }
            if (_stopEvent != null)
            {
                try { _stopEvent.Dispose(); } catch { }
                _stopEvent = null;
            }
        }
    }
}
