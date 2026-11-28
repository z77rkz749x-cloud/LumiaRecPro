using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using LumiaRecPro.Models;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.System;
using Windows.UI.Core;
using Windows.UI.Xaml.Media.Imaging;

namespace LumiaRecPro.Services
{
    public sealed class VideoLibraryService
    {
        private const string FolderName = "LumiaRec Pro";

        public async Task<StorageFolder> GetOrCreateVideosFolderAsync()
        {
            try
            {
                StorageFolder videosRoot = KnownFolders.VideosLibrary;
                return await videosRoot.CreateFolderAsync(FolderName, CreationCollisionOption.OpenIfExists);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("Библиотека Видео недоступна, используем LocalFolder: " + ex.Message);
                return await ApplicationData.Current.LocalFolder.CreateFolderAsync("Videos", CreationCollisionOption.OpenIfExists);
            }
        }

        public async Task<StorageFolder> GetOrCreatePicturesFolderAsync()
        {
            try
            {
                StorageFolder picsRoot = KnownFolders.PicturesLibrary;
                return await picsRoot.CreateFolderAsync(FolderName, CreationCollisionOption.OpenIfExists);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("Библиотека Изображения недоступна, используем LocalFolder: " + ex.Message);
                return await ApplicationData.Current.LocalFolder.CreateFolderAsync("Screenshots", CreationCollisionOption.OpenIfExists);
            }
        }

        public async Task<List<RecordingItem>> LoadRecordingsAsync(CoreDispatcher uiDispatcher)
        {
            var items = new List<RecordingItem>();
            StorageFolder folder = await GetOrCreateVideosFolderAsync();
            IReadOnlyList<StorageFile> files = await folder.GetFilesAsync();

            var mp4Files = new List<StorageFile>();
            for (int i = 0; i < files.Count; i++)
            {
                string ext = Path.GetExtension(files[i].Name);
                if (string.Equals(ext, ".mp4", StringComparison.OrdinalIgnoreCase))
                {
                    mp4Files.Add(files[i]);
                }
            }

            mp4Files.Sort((a, b) => b.DateCreated.CompareTo(a.DateCreated));

            for (int i = 0; i < mp4Files.Count; i++)
            {
                StorageFile file = mp4Files[i];
                try
                {
                    BasicProperties basic = await file.GetBasicPropertiesAsync();
                    VideoProperties vid = await file.Properties.GetVideoPropertiesAsync();

                    var item = new RecordingItem
                    {
                        File = file,
                        FileName = file.Name,
                        DisplayName = Path.GetFileNameWithoutExtension(file.Name),
                        Duration = vid.Duration,
                        DurationText = FormatDuration(vid.Duration),
                        Width = vid.Width,
                        Height = vid.Height,
                        ResolutionText = (vid.Width > 0 && vid.Height > 0)
                            ? (vid.Bitrate > 500000
                                ? string.Format(CultureInfo.InvariantCulture, "{0}x{1} • {2:0.#} Мбит/с", vid.Width, vid.Height, vid.Bitrate / 1000000.0)
                                : string.Format(CultureInfo.InvariantCulture, "{0}x{1}", vid.Width, vid.Height))
                            : "MP4",
                        SizeBytes = basic.Size,
                        SizeText = FormatSize(basic.Size),
                        DateText = file.DateCreated.LocalDateTime.ToString("dd.MM HH:mm", CultureInfo.InvariantCulture)
                    };

                    items.Add(item);

                    // Load video thumbnail cleanly on UI thread.
                    if (uiDispatcher != null)
                    {
                        await LoadThumbnailIntoItemAsync(item, uiDispatcher);
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("Ошибка чтения метаданных " + file.Name + ": " + ex.Message);
                }
            }

            return items;
        }

        private static async Task LoadThumbnailIntoItemAsync(RecordingItem item, CoreDispatcher uiDispatcher)
        {
            try
            {
                StorageItemThumbnail thumb = await item.File.GetThumbnailAsync(ThumbnailMode.VideosView, 160);
                if (thumb == null)
                {
                    return;
                }

                await uiDispatcher.RunAsync(CoreDispatcherPriority.Low, async () =>
                {
                    try
                    {
                        var bmp = new BitmapImage();
                        bmp.DecodePixelWidth = 160;
                        await bmp.SetSourceAsync(thumb);
                        item.Thumbnail = bmp;
                    }
                    catch
                    {
                        // Ignore thumbnail decode issues.
                    }
                    finally
                    {
                        thumb.Dispose();
                    }
                });
            }
            catch
            {
                // Ignore thumbnail generation errors.
            }
        }

        public async Task RenameAsync(RecordingItem item, string newBaseName)
        {
            if (item == null || item.File == null || string.IsNullOrWhiteSpace(newBaseName))
            {
                return;
            }

            string sanitized = SanitizeFileName(newBaseName.Trim());
            if (string.IsNullOrEmpty(sanitized))
            {
                throw new ArgumentException("Некорректное имя файла.");
            }

            string targetName = sanitized.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)
                ? sanitized
                : sanitized + ".mp4";

            await item.File.RenameAsync(targetName, NameCollisionOption.GenerateUniqueName);
            item.FileName = item.File.Name;
            item.DisplayName = Path.GetFileNameWithoutExtension(item.File.Name);
        }

        public async Task DeleteAsync(RecordingItem item)
        {
            if (item == null || item.File == null)
            {
                return;
            }
            await item.File.DeleteAsync(StorageDeleteOption.Default);
        }

        public async Task<bool> OpenExternallyAsync(RecordingItem item)
        {
            if (item == null || item.File == null)
            {
                return false;
            }
            return await Launcher.LaunchFileAsync(item.File);
        }

        public static string FormatDuration(TimeSpan ts)
        {
            if (ts < TimeSpan.Zero)
            {
                ts = TimeSpan.Zero;
            }
            if (ts.TotalHours >= 1.0)
            {
                return ts.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);
            }
            return ts.ToString(@"mm\:ss", CultureInfo.InvariantCulture);
        }

        public static string FormatSize(ulong bytes)
        {
            if (bytes < 1024)
            {
                return bytes + " Б";
            }
            if (bytes < 1024 * 1024)
            {
                return string.Format(CultureInfo.InvariantCulture, "{0:0.#} КБ", bytes / 1024.0);
            }
            return string.Format(CultureInfo.InvariantCulture, "{0:0.0} МБ", bytes / (1024.0 * 1024.0));
        }

        private static string SanitizeFileName(string name)
        {
            char[] invalid = new[] { '<', '>', ':', '"', '/', '\\', '|', '?', '*' };
            for (int i = 0; i < invalid.Length; i++)
            {
                name = name.Replace(invalid[i], '_');
            }
            for (int c = 0; c < 32; c++)
            {
                name = name.Replace((char)c, '_');
            }
            return name;
        }
    }
}
