using System;
using System.Threading.Tasks;
using LumiaRecPro.Models;
using Windows.Media.Capture;
using Windows.Media.MediaProperties;
using Windows.Storage;

namespace LumiaRecPro.Services
{
    public sealed class AudioRecorderService
    {
        private MediaCapture _capture;
        private StorageFile _audioFile;
        private bool _isRecording;

        public bool IsRecording
        {
            get { return _isRecording; }
        }

        public async Task<bool> StartAsync(StorageFolder sessionFolder, AudioQualityPreset quality)
        {
            await StopAndCleanupInternalAsync();

            try
            {
                var settings = new MediaCaptureInitializationSettings
                {
                    StreamingCaptureMode = StreamingCaptureMode.Audio
                };

                _capture = new MediaCapture();
                await _capture.InitializeAsync(settings);
                _capture.Failed += Capture_Failed;

                _audioFile = await sessionFolder.CreateFileAsync("mic_audio.m4a", CreationCollisionOption.ReplaceExisting);
                AudioEncodingQuality audioQuality = MapAudioQuality(quality);
                MediaEncodingProfile profile = MediaEncodingProfile.CreateM4a(audioQuality);

                await _capture.StartRecordToStorageFileAsync(profile, _audioFile);
                _isRecording = true;
                AppLogger.Info("Запись звука с микрофона запущена (" + audioQuality + ").");
                return true;
            }
            catch (UnauthorizedAccessException ex)
            {
                AppLogger.Warn("Доступ к микрофону запрещён в системе: " + ex.Message);
                await StopAndCleanupInternalAsync();
                return false;
            }
            catch (Exception ex)
            {
                AppLogger.Error("Не удалось запустить запись с микрофона (продолжаем без звука)", ex);
                await StopAndCleanupInternalAsync();
                return false;
            }
        }

        public async Task<StorageFile> StopAsync()
        {
            StorageFile resultFile = _audioFile;
            if (_capture != null && _isRecording)
            {
                try
                {
                    await _capture.StopRecordAsync();
                    AppLogger.Info("Запись звука с микрофона остановлена.");
                }
                catch (Exception ex)
                {
                    AppLogger.Error("Ошибка при остановке записи микрофона", ex);
                }
            }

            _isRecording = false;
            DisposeCapture();

            if (resultFile != null)
            {
                try
                {
                    var props = await resultFile.GetBasicPropertiesAsync();
                    if (props.Size > 0)
                    {
                        return resultFile;
                    }
                }
                catch
                {
                    // Ignore missing/empty audio file.
                }
            }

            return null;
        }

        private async Task StopAndCleanupInternalAsync()
        {
            _isRecording = false;
            DisposeCapture();
            if (_audioFile != null)
            {
                try
                {
                    await _audioFile.DeleteAsync(StorageDeleteOption.PermanentDelete);
                }
                catch
                {
                    // Ignore cleanup errors.
                }
                _audioFile = null;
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
                    // Ignore disposal errors.
                }
                _capture = null;
            }
        }

        private void Capture_Failed(MediaCapture sender, MediaCaptureFailedEventArgs errorEventArgs)
        {
            _isRecording = false;
            AppLogger.Error("Сбой аудиозахвата: " + (errorEventArgs != null ? errorEventArgs.Message : "неизвестно"));
        }

        private static AudioEncodingQuality MapAudioQuality(AudioQualityPreset preset)
        {
            switch (preset)
            {
                case AudioQualityPreset.High:
                    return AudioEncodingQuality.High;
                case AudioQualityPreset.Medium:
                    return AudioEncodingQuality.Medium;
                case AudioQualityPreset.Low:
                    return AudioEncodingQuality.Low;
                default:
                    return AudioEncodingQuality.High;
            }
        }
    }
}
