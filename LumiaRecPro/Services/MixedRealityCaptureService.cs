using System;
using System.Globalization;
using System.Threading.Tasks;
using LumiaRecPro.Models;
using Windows.Devices.Enumeration;
using Windows.Foundation.Collections;
using Windows.Media.Capture;
using Windows.Media.Effects;
using Windows.Media.MediaProperties;
using Windows.Storage;

namespace LumiaRecPro.Services
{
    public sealed class MixedRealityCaptureService
    {
        private MediaCapture _capture;
        private StorageFile _outputFile;
        private bool _isRecording;
        private string _activeModeLabel = "Камера/Захват";
        private string _activeResolutionText = "Авто";

        public bool IsRecording
        {
            get { return _isRecording; }
        }

        public StorageFile OutputVideoFile
        {
            get { return _outputFile; }
        }

        public string ActiveModeLabel
        {
            get { return _activeModeLabel; }
        }

        public string ActiveResolutionText
        {
            get { return _activeResolutionText; }
        }

        public async Task<long> GetLiveBytesAsync()
        {
            if (_outputFile == null)
            {
                return 0L;
            }
            try
            {
                var props = await _outputFile.GetBasicPropertiesAsync();
                return (long)props.Size;
            }
            catch
            {
                return 0L;
            }
        }

        public async Task<bool> StartAsync(StorageFolder outputFolder, RecorderSettings settings)
        {
            if (outputFolder == null || settings == null)
            {
                return false;
            }

            await StopAndCleanupOnErrorAsync();

            DeviceInformationCollection devices = await DeviceInformation.FindAllAsync(DeviceClass.VideoCapture);
            if (devices == null || devices.Count == 0)
            {
                throw new InvalidOperationException(
                    PlatformHelper.IsXbox
                        ? "Видеоустройство / USB-камера / карта захвата не найдена. Подключи USB-камеру/карту захвата или используй встроенный Xbox Game DVR (кнопка Xbox -> Запись)."
                        : "Видеоустройство, камера или USB-карта захвата не найдены.");
            }

            string deviceId = devices[0].Id;
            bool recordAudio = settings.RecordMicrophone && Math.Abs(settings.SpeedMultiplier - 1.0) < 0.01;
            bool initialized = false;

            if (recordAudio)
            {
                try
                {
                    await InitializeMediaCaptureAsync(deviceId, StreamingCaptureMode.AudioAndVideo);
                    initialized = true;
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("AudioAndVideo инициализация не удалась (" + ex.Message + "), пробуем Video-only...");
                    DisposeCapture();
                    recordAudio = false;
                }
            }

            if (!initialized)
            {
                await InitializeMediaCaptureAsync(deviceId, StreamingCaptureMode.Video);
            }

            bool mrcEffectAttached = false;
            try
            {
                var mrcVideoProps = new PropertySet();
                mrcVideoProps["HologramCompositionEnabled"] = true;
                mrcVideoProps["RecordingIndicatorEnabled"] = true;
                mrcVideoProps["VideoStabilizationEnabled"] = false;
                mrcVideoProps["GlobalOpacityCoefficient"] = 1.0f;

                var mrcVideoDef = new VideoEffectDefinition(
                    "Windows.Media.MixedRealityCapture.MixedRealityCaptureVideoEffect",
                    mrcVideoProps);
                await _capture.AddVideoEffectAsync(mrcVideoDef, MediaStreamType.VideoRecord);
                mrcEffectAttached = true;
                AppLogger.Info("Эффект Mixed Reality Capture (голограммы + среда) подключён.");
            }
            catch (Exception ex)
            {
                if (PlatformHelper.IsHolographic)
                {
                    AppLogger.Warn("MRC видеоэффект недоступен (" + ex.Message + "), пишем напрямую с PV-камеры.");
                }
            }

            if (mrcEffectAttached && recordAudio)
            {
                try
                {
                    var mrcAudioDef = new AudioEffectDefinition(
                        "Windows.Media.MixedRealityCapture.MixedRealityCaptureAudioEffect");
                    await _capture.AddAudioEffectAsync(mrcAudioDef, MediaStreamType.Audio);
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("MRC аудиоэффект недоступен: " + ex.Message);
                }
            }

            _activeModeLabel = mrcEffectAttached ? "HoloLens MRC" : "Камера/Захват";
            _activeResolutionText = settings.GetResolutionLabel();

            string fileName = string.Format(CultureInfo.InvariantCulture, "LumiaRec_{0:yyyyMMdd_HHmmss}.mp4", DateTime.Now);
            _outputFile = await outputFolder.CreateFileAsync(fileName, CreationCollisionOption.GenerateUniqueName);

            MediaEncodingProfile customProfile = BuildEncodingProfile(settings, recordAudio);
            try
            {
                await _capture.StartRecordToStorageFileAsync(customProfile, _outputFile);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("Профиль записи не принят камерой (" + ex.Message + "), пробуем профиль Auto...");
                MediaEncodingProfile autoProfile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.Auto);
                if (!recordAudio)
                {
                    autoProfile.Audio = null;
                }
                await _capture.StartRecordToStorageFileAsync(autoProfile, _outputFile);
            }

            if (customProfile.Video != null && customProfile.Video.Width > 0 && customProfile.Video.Height > 0)
            {
                _activeResolutionText = string.Format(
                    CultureInfo.InvariantCulture,
                    "{0}x{1}",
                    customProfile.Video.Width,
                    customProfile.Video.Height);
            }

            _isRecording = true;
            AppLogger.Info("Запись " + _activeModeLabel + " запущена -> " + _outputFile.Name);
            return true;
        }

        public async Task<StorageFile> StopAsync()
        {
            StorageFile target = _outputFile;
            if (_capture != null && _isRecording)
            {
                try
                {
                    await _capture.StopRecordAsync();
                    AppLogger.Info("Запись " + _activeModeLabel + " остановлена.");
                }
                catch (Exception ex)
                {
                    AppLogger.Error("Ошибка при остановке MediaCapture", ex);
                }
            }

            _isRecording = false;
            DisposeCapture();

            if (target != null)
            {
                try
                {
                    var props = await target.GetBasicPropertiesAsync();
                    if (props.Size > 1024)
                    {
                        return target;
                    }
                    await target.DeleteAsync(StorageDeleteOption.PermanentDelete);
                }
                catch
                {
                    // Ignore validation error on stop.
                }
            }

            _outputFile = null;
            return null;
        }

        private async Task InitializeMediaCaptureAsync(string videoDeviceId, StreamingCaptureMode mode)
        {
            var initSettings = new MediaCaptureInitializationSettings
            {
                VideoDeviceId = videoDeviceId,
                StreamingCaptureMode = mode,
                PhotoCaptureSource = PhotoCaptureSource.VideoPreview
            };

            _capture = new MediaCapture();
            await _capture.InitializeAsync(initSettings);
            _capture.Failed += Capture_Failed;
        }

        private static MediaEncodingProfile BuildEncodingProfile(RecorderSettings settings, bool includeAudio)
        {
            VideoEncodingQuality quality;
            switch (settings.Resolution)
            {
                case ResolutionPreset.Native:
                case ResolutionPreset.FullHd1080p:
                    quality = VideoEncodingQuality.HD1080p;
                    break;
                case ResolutionPreset.Hd720p:
                    quality = VideoEncodingQuality.HD720p;
                    break;
                case ResolutionPreset.Sd480p:
                    quality = VideoEncodingQuality.Wvga;
                    break;
                default:
                    quality = VideoEncodingQuality.Vga;
                    break;
            }

            MediaEncodingProfile profile = MediaEncodingProfile.CreateMp4(quality);
            if (profile.Video != null && settings.Resolution != ResolutionPreset.Native)
            {
                profile.Video.Bitrate = (uint)(Math.Max(1, settings.BitrateMbps) * 1000000);
                uint fps = (uint)Math.Max(1, Math.Min(60, settings.TargetFps));
                profile.Video.FrameRate.Numerator = fps;
                profile.Video.FrameRate.Denominator = 1;
            }
            if (!includeAudio)
            {
                profile.Audio = null;
            }
            return profile;
        }

        private async Task StopAndCleanupOnErrorAsync()
        {
            _isRecording = false;
            DisposeCapture();
            if (_outputFile != null)
            {
                try
                {
                    await _outputFile.DeleteAsync(StorageDeleteOption.PermanentDelete);
                }
                catch
                {
                    // Ignore cleanup error.
                }
                _outputFile = null;
            }
        }

        private void DisposeCapture()
        {
            if (_capture != null)
            {
                try
                {
                    _capture.Failed -= Capture_Failed;
                    _capture.Dispose();
                }
                catch
                {
                    // Ignore dispose error.
                }
                _capture = null;
            }
        }

        private void Capture_Failed(MediaCapture sender, MediaCaptureFailedEventArgs errorEventArgs)
        {
            _isRecording = false;
            AppLogger.Error("Сбой MediaCapture (" + _activeModeLabel + "): " + (errorEventArgs != null ? errorEventArgs.Message : "неизвестно"));
        }
    }
}
