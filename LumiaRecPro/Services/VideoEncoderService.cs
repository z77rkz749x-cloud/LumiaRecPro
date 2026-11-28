using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using LumiaRecPro.Models;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Media.Editing;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Storage;
using Windows.Storage.Streams;

namespace LumiaRecPro.Services
{
    public sealed class VideoEncoderService
    {
        private static readonly Regex FrameIndexRegex = new Regex(@"(\d+)", RegexOptions.Compiled);

        public async Task<StorageFile> RenderSessionToMp4Async(
            StorageFolder sessionFolder,
            StorageFile audioFile,
            StorageFolder outputFolder,
            RecorderSettings settings,
            TimeSpan recordedDuration,
            IProgress<double> progress,
            CancellationToken cancellationToken)
        {
            if (sessionFolder == null || outputFolder == null || settings == null)
            {
                throw new ArgumentNullException("sessionFolder");
            }

            IReadOnlyList<StorageFile> rawFiles = await sessionFolder.GetFilesAsync();
            var frameFiles = new List<StorageFile>();
            StorageFile logFile = null;

            for (int i = 0; i < rawFiles.Count; i++)
            {
                StorageFile item = rawFiles[i];
                if (string.Equals(item.Name, "frames.log", StringComparison.OrdinalIgnoreCase))
                {
                    logFile = item;
                    continue;
                }

                string ext = Path.GetExtension(item.Name);
                if (string.Equals(ext, ".jpg", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(ext, ".jpeg", StringComparison.OrdinalIgnoreCase))
                {
                    frameFiles.Add(item);
                }
            }

            if (frameFiles.Count == 0)
            {
                throw new InvalidOperationException("Не захвачено ни одного кадра. Проверь, что CMD Injector и ScreenCapture.exe работают.");
            }

            frameFiles.Sort(CompareFrameFiles);

            // Filter out zero-byte or unreadable files before creating clips.
            var validFrames = new List<StorageFile>(frameFiles.Count);
            for (int i = 0; i < frameFiles.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var basicProps = await frameFiles[i].GetBasicPropertiesAsync();
                    if (basicProps.Size > 256)
                    {
                        validFrames.Add(frameFiles[i]);
                    }
                }
                catch
                {
                    // Skip unreadable partial frame.
                }
            }

            if (validFrames.Count == 0)
            {
                throw new InvalidOperationException("Все захваченные кадры оказались пустыми или повреждёнными.");
            }

            uint srcWidth = 720;
            uint srcHeight = 1280;
            bool gotDims = false;

            for (int i = 0; i < validFrames.Count && !gotDims; i++)
            {
                try
                {
                    using (IRandomAccessStream stream = await validFrames[i].OpenReadAsync())
                    {
                        BitmapDecoder decoder = await BitmapDecoder.CreateAsync(stream);
                        if (decoder.PixelWidth > 0 && decoder.PixelHeight > 0)
                        {
                            srcWidth = decoder.PixelWidth;
                            srcHeight = decoder.PixelHeight;
                            gotDims = true;
                        }
                    }
                }
                catch
                {
                    // Try next frame if first frame is corrupt.
                }
            }

            uint targetWidth;
            uint targetHeight;
            ComputeTargetDimensions(srcWidth, srcHeight, settings.Resolution, out targetWidth, out targetHeight);

            Dictionary<int, double> timestamps = await ParseFramesLogAsync(logFile);
            double[] frameDurationsMs = ComputeFrameDurationsMs(validFrames, timestamps, settings, recordedDuration);

            var composition = new MediaComposition();
            int addedCount = 0;

            for (int i = 0; i < validFrames.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    TimeSpan clipDur = TimeSpan.FromMilliseconds(frameDurationsMs[i]);
                    MediaClip clip = await MediaClip.CreateFromImageFileAsync(validFrames[i], clipDur);
                    composition.Clips.Add(clip);
                    addedCount++;
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("Пропущен повреждённый кадр " + validFrames[i].Name + ": " + ex.Message);
                }

                if (progress != null)
                {
                    double pct = ((double)(i + 1) / validFrames.Count) * 35.0;
                    progress.Report(pct);
                }
            }

            if (addedCount == 0 || composition.Clips.Count == 0)
            {
                throw new InvalidOperationException("Не удалось собрать ни одного валидного видеокадра для MP4.");
            }

            // Attach microphone audio track when recording in real-time 1x speed.
            if (audioFile != null &&
                settings.TimingMode == TimingMode.RealTimeSync &&
                Math.Abs(settings.SpeedMultiplier - 1.0) < 0.01)
            {
                try
                {
                    BackgroundAudioTrack audioTrack = await BackgroundAudioTrack.CreateFromFileAsync(audioFile);
                    double rawVol = Math.Max(0.0, Math.Min(1.5, settings.AudioVolumePercent / 100.0));
                    try
                    {
                        audioTrack.Volume = rawVol;
                    }
                    catch
                    {
                        audioTrack.Volume = Math.Max(0.0, Math.Min(1.0, rawVol));
                    }

                    if (audioTrack.OriginalDuration > composition.Duration && composition.Duration > TimeSpan.Zero)
                    {
                        audioTrack.TrimTimeFromEnd = audioTrack.OriginalDuration - composition.Duration;
                    }

                    composition.BackgroundAudioTracks.Add(audioTrack);
                    AppLogger.Info("Аудиодорожка прикреплена (" + audioTrack.TrimmedDuration.ToString(@"mm\:ss") + ").");
                }
                catch (Exception ex)
                {
                    AppLogger.Error("Не удалось прикрепить аудиодорожку, сохраняем без звука", ex);
                }
            }

            string outputName = string.Format(CultureInfo.InvariantCulture, "LumiaRec_{0:yyyyMMdd_HHmmss}.mp4", DateTime.Now);
            StorageFile outputFile = await outputFolder.CreateFileAsync(outputName, CreationCollisionOption.GenerateUniqueName);

            MediaEncodingProfile profile = MediaEncodingProfile.CreateMp4(SelectQualityBySize((int)targetWidth, (int)targetHeight));
            profile.Video.Width = targetWidth;
            profile.Video.Height = targetHeight;
            profile.Video.Bitrate = (uint)(Math.Max(1, settings.BitrateMbps) * 1000000);

            int outputFps = settings.TimingMode == TimingMode.FixedFps
                ? Math.Max(1, Math.Min(60, settings.TargetFps))
                : ComputeAverageFps(addedCount, composition.Duration);

            profile.Video.FrameRate.Numerator = (uint)outputFps;
            profile.Video.FrameRate.Denominator = 1;

            AppLogger.Info(string.Format(
                CultureInfo.InvariantCulture,
                "Кодирование MP4: {0}x{1}, {2} кадр., ~{3} FPS, {4} Мбит/с -> {5}",
                targetWidth,
                targetHeight,
                addedCount,
                outputFps,
                settings.BitrateMbps,
                outputFile.Name));

            await RenderCompositionAsync(composition, outputFile, profile, 35.0, 100.0, progress, cancellationToken);
            return outputFile;
        }

        public async Task<StorageFile> TrimVideoAsync(
            StorageFile sourceFile,
            StorageFolder outputFolder,
            TimeSpan trimStart,
            TimeSpan trimEnd,
            IProgress<double> progress,
            CancellationToken cancellationToken)
        {
            if (sourceFile == null || outputFolder == null)
            {
                throw new ArgumentNullException("sourceFile");
            }

            MediaClip clip = await MediaClip.CreateFromFileAsync(sourceFile);
            TimeSpan orig = clip.OriginalDuration;

            if (trimStart < TimeSpan.Zero)
            {
                trimStart = TimeSpan.Zero;
            }
            if (trimEnd < TimeSpan.Zero)
            {
                trimEnd = TimeSpan.Zero;
            }

            TimeSpan minKeep = TimeSpan.FromMilliseconds(500);
            if (trimStart + trimEnd >= orig - minKeep)
            {
                throw new InvalidOperationException("Выбранный фрагмент слишком короткий (минимум 0.5 сек).");
            }

            clip.TrimTimeFromStart = trimStart;
            clip.TrimTimeFromEnd = trimEnd;

            var composition = new MediaComposition();
            composition.Clips.Add(clip);

            var vidProps = await sourceFile.Properties.GetVideoPropertiesAsync();
            uint w = vidProps.Width > 0 ? (vidProps.Width / 2) * 2 : 720;
            uint h = vidProps.Height > 0 ? (vidProps.Height / 2) * 2 : 1280;
            if (w < 160) w = 160;
            if (h < 160) h = 160;

            MediaEncodingProfile profile = MediaEncodingProfile.CreateMp4(SelectQualityBySize((int)w, (int)h));
            profile.Video.Width = w;
            profile.Video.Height = h;
            if (vidProps.Bitrate > 500000)
            {
                profile.Video.Bitrate = vidProps.Bitrate;
            }

            string baseName = Path.GetFileNameWithoutExtension(sourceFile.Name);
            string targetName = baseName + "_trim.mp4";
            StorageFile outputFile = await outputFolder.CreateFileAsync(targetName, CreationCollisionOption.GenerateUniqueName);

            await RenderCompositionAsync(composition, outputFile, profile, 0.0, 100.0, progress, cancellationToken);
            return outputFile;
        }

        public async Task<StorageFile> MergeVideoAndAudioAsync(
            StorageFile videoFile,
            StorageFile audioFile,
            StorageFolder outputFolder,
            RecorderSettings settings,
            IProgress<double> progress,
            CancellationToken cancellationToken)
        {
            if (videoFile == null || outputFolder == null)
            {
                throw new ArgumentNullException("videoFile");
            }

            if (audioFile == null)
            {
                return await SaveReadyMp4Async(videoFile, outputFolder);
            }

            MediaClip clip = await MediaClip.CreateFromFileAsync(videoFile);
            var composition = new MediaComposition();
            composition.Clips.Add(clip);

            try
            {
                BackgroundAudioTrack audioTrack = await BackgroundAudioTrack.CreateFromFileAsync(audioFile);
                double rawVol = Math.Max(0.0, Math.Min(1.5, (settings != null ? settings.AudioVolumePercent : 100) / 100.0));
                try
                {
                    audioTrack.Volume = rawVol;
                }
                catch
                {
                    audioTrack.Volume = Math.Max(0.0, Math.Min(1.0, rawVol));
                }

                if (audioTrack.OriginalDuration > composition.Duration && composition.Duration > TimeSpan.Zero)
                {
                    audioTrack.TrimTimeFromEnd = audioTrack.OriginalDuration - composition.Duration;
                }

                composition.BackgroundAudioTracks.Add(audioTrack);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("Не удалось прикрепить аудиодорожку к видео (" + ex.Message + "), сохраняем без звука.");
                return await SaveReadyMp4Async(videoFile, outputFolder);
            }

            var vidProps = await videoFile.Properties.GetVideoPropertiesAsync();
            uint w = vidProps.Width > 0 ? (vidProps.Width == 1080 ? 1080u : (vidProps.Width / 16u) * 16u) : 1280u;
            uint h = vidProps.Height > 0 ? (vidProps.Height == 1080 ? 1080u : (vidProps.Height / 16u) * 16u) : 720u;
            if (w < 160) w = 160;
            if (h < 160) h = 160;

            MediaEncodingProfile profile = MediaEncodingProfile.CreateMp4(SelectQualityBySize((int)w, (int)h));
            profile.Video.Width = w;
            profile.Video.Height = h;
            if (settings != null)
            {
                profile.Video.Bitrate = (uint)(Math.Max(1, settings.BitrateMbps) * 1000000);
                uint fps = (uint)Math.Max(1, Math.Min(60, settings.TargetFps));
                profile.Video.FrameRate.Numerator = fps;
                profile.Video.FrameRate.Denominator = 1;
            }

            string outputName = string.Format(CultureInfo.InvariantCulture, "LumiaRec_{0:yyyyMMdd_HHmmss}.mp4", DateTime.Now);
            StorageFile outputFile = await outputFolder.CreateFileAsync(outputName, CreationCollisionOption.GenerateUniqueName);

            await RenderCompositionAsync(composition, outputFile, profile, 35.0, 100.0, progress, cancellationToken);
            return outputFile;
        }

        private static async Task RenderCompositionAsync(
            MediaComposition composition,
            StorageFile outputFile,
            MediaEncodingProfile profile,
            double startPct,
            double endPct,
            IProgress<double> progress,
            CancellationToken cancellationToken)
        {
            IAsyncOperationWithProgress<TranscodeFailureReason, double> renderOp =
                composition.RenderToFileAsync(outputFile, MediaTrimmingPreference.Precise, profile);

            renderOp.Progress = (info, pct) =>
            {
                if (progress != null)
                {
                    double clamped = Math.Max(0.0, Math.Min(100.0, pct));
                    double mapped = startPct + ((endPct - startPct) * (clamped / 100.0));
                    progress.Report(mapped);
                }
            };

            using (cancellationToken.Register(() =>
            {
                try
                {
                    renderOp.Cancel();
                }
                catch
                {
                    // Ignore cancel race.
                }
            }))
            {
                TranscodeFailureReason reason;
                try
                {
                    reason = await renderOp.AsTask(cancellationToken);
                }
                catch
                {
                    await TryDeleteQuietlyAsync(outputFile);
                    throw;
                }

                if (reason != TranscodeFailureReason.None)
                {
                    await TryDeleteQuietlyAsync(outputFile);
                    throw new InvalidOperationException("Ошибка кодирования MP4: " + reason.ToString());
                }
            }

            if (progress != null)
            {
                progress.Report(endPct);
            }
        }

        public static void ComputeTargetDimensions(
            uint srcWidth,
            uint srcHeight,
            ResolutionPreset preset,
            out uint targetWidth,
            out uint targetHeight)
        {
            if (srcWidth == 0 || srcHeight == 0)
            {
                srcWidth = 720;
                srcHeight = 1280;
            }

            int maxShortEdge;
            switch (preset)
            {
                case ResolutionPreset.Native:
                    maxShortEdge = int.MaxValue;
                    break;
                case ResolutionPreset.FullHd1080p:
                    maxShortEdge = 1080;
                    break;
                case ResolutionPreset.Hd720p:
                    maxShortEdge = 720;
                    break;
                case ResolutionPreset.Sd480p:
                    maxShortEdge = 480;
                    break;
                case ResolutionPreset.Compact360p:
                    maxShortEdge = 360;
                    break;
                default:
                    maxShortEdge = 720;
                    break;
            }

            uint shortEdge = Math.Min(srcWidth, srcHeight);
            double scale = shortEdge > maxShortEdge ? ((double)maxShortEdge / shortEdge) : 1.0;

            uint rawW = (uint)Math.Round(srcWidth * scale);
            uint rawH = (uint)Math.Round(srcHeight * scale);

            // H.264 / Qualcomm MFTs require macroblock (16px) alignment for NV12; keep exact 1080 for standard 1080p.
            uint w = rawW == 1080 ? 1080 : (rawW / 16) * 16;
            uint h = rawH == 1080 ? 1080 : (rawH / 16) * 16;

            if (w < 160) w = 160;
            if (h < 160) h = 160;

            targetWidth = w;
            targetHeight = h;
        }

        private static async Task<Dictionary<int, double>> ParseFramesLogAsync(StorageFile logFile)
        {
            var map = new Dictionary<int, double>();
            if (logFile == null)
            {
                return map;
            }

            try
            {
                string content = await FileIO.ReadTextAsync(logFile);
                if (string.IsNullOrWhiteSpace(content))
                {
                    return map;
                }

                string[] lines = content.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                double dayOffset = 0.0;
                double lastTs = -1.0;

                for (int i = 0; i < lines.Length; i++)
                {
                    string line = lines[i].Trim();
                    if (line.Length < 6)
                    {
                        continue;
                    }

                    int spaceIdx = line.IndexOf(' ');
                    if (spaceIdx <= 0)
                    {
                        continue;
                    }

                    string idxToken = line.Substring(0, spaceIdx).Trim();
                    string timeToken = line.Substring(spaceIdx + 1).Trim();

                    int frameIdx;
                    if (!int.TryParse(idxToken, NumberStyles.Integer, CultureInfo.InvariantCulture, out frameIdx))
                    {
                        continue;
                    }

                    double sec;
                    if (TryParseCmdTime(timeToken, out sec))
                    {
                        if (lastTs >= 0.0 && sec + 60.0 < lastTs)
                        {
                            // Crossed midnight during recording.
                            dayOffset += 86400.0;
                        }

                        double adjusted = sec + dayOffset;
                        map[frameIdx] = adjusted;
                        lastTs = sec;
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("Не удалось прочитать frames.log (будет использована расчётная частота кадров): " + ex.Message);
            }

            return map;
        }

        private static bool TryParseCmdTime(string raw, out double seconds)
        {
            seconds = 0.0;
            if (string.IsNullOrWhiteSpace(raw))
            {
                return false;
            }

            string normalized = raw.Trim().Replace(',', '.');
            string[] parts = normalized.Split(':');
            if (parts.Length != 3)
            {
                return false;
            }

            int hours;
            int minutes;
            double secs;
            if (!int.TryParse(parts[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out hours) ||
                !int.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out minutes) ||
                !double.TryParse(parts[2].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out secs))
            {
                return false;
            }

            seconds = (hours * 3600.0) + (minutes * 60.0) + secs;
            return true;
        }

        private static double[] ComputeFrameDurationsMs(
            List<StorageFile> validFrames,
            Dictionary<int, double> timestamps,
            RecorderSettings settings,
            TimeSpan recordedDuration)
        {
            int count = validFrames.Count;
            var durations = new double[count];
            double speed = settings.SpeedMultiplier > 0.01 ? settings.SpeedMultiplier : 1.0;

            if (count == 1)
            {
                double singleMs = Math.Max(1000.0, recordedDuration.TotalMilliseconds / speed);
                durations[0] = ClampDouble(singleMs, 500.0, 10000.0);
                return durations;
            }

            if (settings.TimingMode == TimingMode.FixedFps)
            {
                double fixedMs = (1000.0 / Math.Max(1, settings.TargetFps)) / speed;
                fixedMs = ClampDouble(fixedMs, 16.0, 5000.0);
                for (int i = 0; i < count; i++)
                {
                    durations[i] = fixedMs;
                }
                return durations;
            }

            // RealTimeSync mode: match timestamps from frames.log whenever >= 2 frames match.
            var frameIndices = new int[count];
            var matched = new bool[count];
            int matchedCount = 0;

            for (int i = 0; i < count; i++)
            {
                int idx = ExtractFrameIndex(validFrames[i].Name);
                frameIndices[i] = idx;
                if (idx >= 0 && timestamps.ContainsKey(idx))
                {
                    matched[i] = true;
                    matchedCount++;
                }
            }

            if (matchedCount >= 2)
            {
                double totalDeltaMs = 0.0;
                int deltaCount = 0;

                for (int i = 0; i < count - 1; i++)
                {
                    if (matched[i] && matched[i + 1])
                    {
                        double dtMs = ((timestamps[frameIndices[i + 1]] - timestamps[frameIndices[i]]) * 1000.0) / speed;
                        dtMs = ClampDouble(dtMs, 16.0, 2500.0);
                        durations[i] = dtMs;
                        totalDeltaMs += dtMs;
                        deltaCount++;
                    }
                    else
                    {
                        durations[i] = -1.0;
                    }
                }

                double avgMs = deltaCount > 0 ? ClampDouble(totalDeltaMs / deltaCount, 16.0, 2500.0) : (1000.0 / Math.Max(1, settings.TargetFps)) / speed;
                for (int i = 0; i < count; i++)
                {
                    if (durations[i] <= 0.0)
                    {
                        durations[i] = avgMs;
                    }
                }
                return durations;
            }

            // Fallback: distribute total elapsed recording time evenly across frames.
            double fallbackMs;
            if (recordedDuration > TimeSpan.FromMilliseconds(200))
            {
                fallbackMs = (recordedDuration.TotalMilliseconds / count) / speed;
            }
            else
            {
                fallbackMs = (1000.0 / Math.Max(1, settings.TargetFps)) / speed;
            }

            fallbackMs = ClampDouble(fallbackMs, 16.0, 2500.0);
            for (int i = 0; i < count; i++)
            {
                durations[i] = fallbackMs;
            }
            return durations;
        }

        private static int ExtractFrameIndex(string fileName)
        {
            if (string.IsNullOrEmpty(fileName))
            {
                return -1;
            }

            Match m = FrameIndexRegex.Match(fileName);
            if (m.Success)
            {
                int val;
                if (int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out val))
                {
                    return val;
                }
            }
            return -1;
        }

        private static int CompareFrameFiles(StorageFile a, StorageFile b)
        {
            int ia = ExtractFrameIndex(a.Name);
            int ib = ExtractFrameIndex(b.Name);
            if (ia >= 0 && ib >= 0 && ia != ib)
            {
                return ia.CompareTo(ib);
            }
            return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        }

        private static int ComputeAverageFps(int frameCount, TimeSpan duration)
        {
            if (duration.TotalSeconds <= 0.1)
            {
                return 30;
            }
            int fps = (int)Math.Round(frameCount / duration.TotalSeconds);
            if (fps < 5) fps = 5;
            if (fps > 60) fps = 60;
            return fps;
        }

        public async Task<StorageFile> SaveReadyMp4Async(StorageFile sourceMp4, StorageFolder outputFolder)
        {
            if (sourceMp4 == null || outputFolder == null)
            {
                throw new ArgumentNullException("sourceMp4");
            }

            string outputName = string.Format(CultureInfo.InvariantCulture, "LumiaRec_{0:yyyyMMdd_HHmmss}.mp4", DateTime.Now);
            Exception lastCopyError = null;

            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    StorageFile copied = await sourceMp4.CopyAsync(outputFolder, outputName, NameCollisionOption.GenerateUniqueName);
                    var copiedProps = await copied.GetBasicPropertiesAsync();
                    if (copiedProps.Size > 1024)
                    {
                        return copied;
                    }
                    await TryDeleteQuietlyAsync(copied);
                    lastCopyError = new InvalidOperationException("Скопированный MP4 оказался меньше 1 КБ.");
                }
                catch (Exception ex)
                {
                    lastCopyError = ex;
                }

                await Task.Delay(250);
            }

            AppLogger.Warn("CopyAsync не смог перенести MP4 (" + (lastCopyError != null ? lastCopyError.Message : "unknown") + "), пробуем потоковое копирование...");

            Exception lastStreamError = null;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                StorageFile destFile = null;
                try
                {
                    destFile = await outputFolder.CreateFileAsync(outputName, CreationCollisionOption.GenerateUniqueName);
                    byte[] buffer = new byte[131072];

                    using (Stream srcStream = await sourceMp4.OpenStreamForReadAsync())
                    using (Stream dstStream = await destFile.OpenStreamForWriteAsync())
                    {
                        int read;
                        while ((read = await srcStream.ReadAsync(buffer, 0, buffer.Length)) > 0)
                        {
                            await dstStream.WriteAsync(buffer, 0, read);
                        }
                        await dstStream.FlushAsync();
                    }

                    var props = await destFile.GetBasicPropertiesAsync();
                    if (props.Size > 1024)
                    {
                        return destFile;
                    }

                    await TryDeleteQuietlyAsync(destFile);
                    lastStreamError = new InvalidOperationException("Потоковая копия MP4 пуста.");
                }
                catch (Exception ex)
                {
                    lastStreamError = ex;
                    await TryDeleteQuietlyAsync(destFile);
                }

                await Task.Delay(250);
            }

            throw lastStreamError ?? lastCopyError ?? new IOException("Не удалось сохранить MP4 в библиотеку Видео.");
        }

        private static double ClampDouble(double v, double min, double max)
        {
            if (v < min) return min;
            if (v > max) return max;
            return v;
        }

        private static async Task TryDeleteQuietlyAsync(StorageFile file)
        {
            if (file == null)
            {
                return;
            }
            try
            {
                await file.DeleteAsync(StorageDeleteOption.PermanentDelete);
            }
            catch
            {
                // Ignore delete errors.
            }
        }

        public static VideoEncodingQuality SelectQualityBySize(int width, int height)
        {
            int longEdge = Math.Max(width, height);
            int shortEdge = Math.Min(width, height);

            if (longEdge >= 1920 || shortEdge >= 1080)
            {
                return VideoEncodingQuality.HD1080p;
            }
            if (longEdge >= 1280 || shortEdge >= 720)
            {
                return VideoEncodingQuality.HD720p;
            }
            if (longEdge >= 768 || shortEdge >= 480)
            {
                return VideoEncodingQuality.Wvga;
            }
            return VideoEncodingQuality.Vga;
        }
    }
}
