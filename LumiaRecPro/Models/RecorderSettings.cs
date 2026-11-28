using System;
using System.Globalization;
using Windows.Storage;

namespace LumiaRecPro.Models
{
    public enum ResolutionPreset
    {
        Native = 0,
        FullHd1080p = 1,
        Hd720p = 2,
        Sd480p = 3,
        Compact360p = 4
    }

    public enum TimingMode
    {
        RealTimeSync = 0,
        FixedFps = 1
    }

    public enum CaptureEngineMode
    {
        Auto = 0,
        WindowsGraphicsCapture = 1,
        MixedRealityCamera = 2,
        NativeGpuH264 = 3,
        LegacyScreenCapture = 4
    }

    public enum AudioQualityPreset
    {
        High = 0,
        Medium = 1,
        Low = 2
    }

    public sealed class RecorderSettings
    {
        private const string Prefix = "LumiaRecPro_";
        private const int CurrentSchemaVersion = 3;

        public ResolutionPreset Resolution { get; set; }
        public TimingMode TimingMode { get; set; }
        public int TargetFps { get; set; }
        public int BitrateMbps { get; set; }
        public double SpeedMultiplier { get; set; }

        public bool RecordMicrophone { get; set; }
        public AudioQualityPreset AudioQuality { get; set; }
        public int AudioVolumePercent { get; set; }

        public int CountdownSeconds { get; set; }
        public CaptureEngineMode CaptureMode { get; set; }
        public int FrameDelaySeconds { get; set; }
        public int MaxDurationSeconds { get; set; }

        public bool ShowNotifications { get; set; }
        public bool EnableSoundCues { get; set; }
        public bool AutoCleanupTempFrames { get; set; }
        public int ScreenshotDelaySeconds { get; set; }

        public string TelnetHost { get; set; }
        public int TelnetPort { get; set; }
        public string ScreenCapturePath { get; set; }

        public RecorderSettings()
        {
            ResetToDefaults();
        }

        public void ResetToDefaults()
        {
            Resolution = ResolutionPreset.Hd720p;
            TimingMode = TimingMode.RealTimeSync;
            TargetFps = 60;
            BitrateMbps = 12;
            SpeedMultiplier = 1.0;

            RecordMicrophone = true;
            AudioQuality = AudioQualityPreset.High;
            AudioVolumePercent = 100;

            CountdownSeconds = 3;
            CaptureMode = CaptureEngineMode.Auto;
            FrameDelaySeconds = 0;
            MaxDurationSeconds = 0;

            ShowNotifications = true;
            EnableSoundCues = true;
            AutoCleanupTempFrames = true;
            ScreenshotDelaySeconds = 3;

            TelnetHost = "127.0.0.1";
            TelnetPort = 9999;
            ScreenCapturePath = @"C:\Windows\System32\ScreenCapture.exe";
        }

        public static RecorderSettings Load()
        {
            var settings = new RecorderSettings();
            try
            {
                var values = ApplicationData.Current.LocalSettings.Values;
                int schema = GetInt(values, "SchemaVersion", 1);

                settings.Resolution = ClampEnum(GetInt(values, "Resolution", (int)ResolutionPreset.Hd720p), ResolutionPreset.Native, ResolutionPreset.Compact360p);
                settings.TimingMode = ClampEnum(GetInt(values, "TimingMode", (int)TimingMode.RealTimeSync), TimingMode.RealTimeSync, TimingMode.FixedFps);
                settings.TargetFps = ClampInt(GetInt(values, "TargetFps", 60), 1, 60);
                settings.BitrateMbps = ClampInt(GetInt(values, "BitrateMbps", 12), 1, 35);
                settings.SpeedMultiplier = ClampDouble(GetDouble(values, "SpeedMultiplier", 1.0), 0.25, 8.0);

                settings.RecordMicrophone = GetBool(values, "RecordMicrophone", true);
                settings.AudioQuality = ClampEnum(GetInt(values, "AudioQuality", (int)AudioQualityPreset.High), AudioQualityPreset.High, AudioQualityPreset.Low);
                settings.AudioVolumePercent = ClampInt(GetInt(values, "AudioVolumePercent", 100), 0, 150);

                settings.CountdownSeconds = ClampInt(GetInt(values, "CountdownSeconds", 3), 0, 15);
                settings.CaptureMode = ClampEnum(GetInt(values, "CaptureMode", (int)CaptureEngineMode.Auto), CaptureEngineMode.Auto, CaptureEngineMode.LegacyScreenCapture);
                settings.FrameDelaySeconds = ClampInt(GetInt(values, "FrameDelaySeconds", 0), 0, 10);
                settings.MaxDurationSeconds = ClampInt(GetInt(values, "MaxDurationSeconds", 0), 0, 3600);

                settings.ShowNotifications = GetBool(values, "ShowNotifications", true);
                settings.EnableSoundCues = GetBool(values, "EnableSoundCues", true);
                settings.AutoCleanupTempFrames = GetBool(values, "AutoCleanupTempFrames", true);
                settings.ScreenshotDelaySeconds = ClampInt(GetInt(values, "ScreenshotDelaySeconds", 3), 0, 15);

                settings.TelnetHost = GetString(values, "TelnetHost", "127.0.0.1");
                settings.TelnetPort = ClampInt(GetInt(values, "TelnetPort", 9999), 1, 65535);
                settings.ScreenCapturePath = GetString(values, "ScreenCapturePath", @"C:\Windows\System32\ScreenCapture.exe");

                if (schema < CurrentSchemaVersion)
                {
                    if (settings.TargetFps <= 15)
                    {
                        settings.TargetFps = 60;
                    }
                    if (settings.BitrateMbps <= 8)
                    {
                        settings.BitrateMbps = 12;
                    }
                    settings.CaptureMode = CaptureEngineMode.Auto;
                    settings.Save();
                }
            }
            catch
            {
                // Fallback safely to defaults if settings store cannot be read.
            }
            return settings;
        }

        public void Save()
        {
            try
            {
                var values = ApplicationData.Current.LocalSettings.Values;

                values[Prefix + "SchemaVersion"] = CurrentSchemaVersion;
                values[Prefix + "Resolution"] = (int)Resolution;
                values[Prefix + "TimingMode"] = (int)TimingMode;
                values[Prefix + "TargetFps"] = ClampInt(TargetFps, 1, 60);
                values[Prefix + "BitrateMbps"] = ClampInt(BitrateMbps, 1, 35);
                values[Prefix + "SpeedMultiplier"] = ClampDouble(SpeedMultiplier, 0.25, 8.0);

                values[Prefix + "RecordMicrophone"] = RecordMicrophone;
                values[Prefix + "AudioQuality"] = (int)AudioQuality;
                values[Prefix + "AudioVolumePercent"] = ClampInt(AudioVolumePercent, 0, 150);

                values[Prefix + "CountdownSeconds"] = ClampInt(CountdownSeconds, 0, 15);
                values[Prefix + "CaptureMode"] = (int)CaptureMode;
                values[Prefix + "FrameDelaySeconds"] = ClampInt(FrameDelaySeconds, 0, 10);
                values[Prefix + "MaxDurationSeconds"] = ClampInt(MaxDurationSeconds, 0, 3600);

                values[Prefix + "ShowNotifications"] = ShowNotifications;
                values[Prefix + "EnableSoundCues"] = EnableSoundCues;
                values[Prefix + "AutoCleanupTempFrames"] = AutoCleanupTempFrames;
                values[Prefix + "ScreenshotDelaySeconds"] = ClampInt(ScreenshotDelaySeconds, 0, 15);

                values[Prefix + "TelnetHost"] = string.IsNullOrWhiteSpace(TelnetHost) ? "127.0.0.1" : TelnetHost.Trim();
                values[Prefix + "TelnetPort"] = ClampInt(TelnetPort, 1, 65535);
                values[Prefix + "ScreenCapturePath"] = string.IsNullOrWhiteSpace(ScreenCapturePath)
                    ? @"C:\Windows\System32\ScreenCapture.exe"
                    : ScreenCapturePath.Trim();
            }
            catch
            {
                // Ignore storage write errors on constrained shutdown paths.
            }
        }

        public RecorderSettings Clone()
        {
            return new RecorderSettings
            {
                Resolution = Resolution,
                TimingMode = TimingMode,
                TargetFps = TargetFps,
                BitrateMbps = BitrateMbps,
                SpeedMultiplier = SpeedMultiplier,
                RecordMicrophone = RecordMicrophone,
                AudioQuality = AudioQuality,
                AudioVolumePercent = AudioVolumePercent,
                CountdownSeconds = CountdownSeconds,
                CaptureMode = CaptureMode,
                FrameDelaySeconds = FrameDelaySeconds,
                MaxDurationSeconds = MaxDurationSeconds,
                ShowNotifications = ShowNotifications,
                EnableSoundCues = EnableSoundCues,
                AutoCleanupTempFrames = AutoCleanupTempFrames,
                ScreenshotDelaySeconds = ScreenshotDelaySeconds,
                TelnetHost = TelnetHost,
                TelnetPort = TelnetPort,
                ScreenCapturePath = ScreenCapturePath
            };
        }

        public void ApplyPreset(string presetKey)
        {
            if (string.IsNullOrEmpty(presetKey))
            {
                return;
            }

            switch (presetKey.ToLowerInvariant())
            {
                case "hd60":
                case "standard":
                    Resolution = ResolutionPreset.Hd720p;
                    TimingMode = TimingMode.RealTimeSync;
                    TargetFps = 60;
                    BitrateMbps = 12;
                    SpeedMultiplier = 1.0;
                    CaptureMode = CaptureEngineMode.Auto;
                    FrameDelaySeconds = 0;
                    RecordMicrophone = true;
                    break;

                case "fhd60":
                case "prohd":
                    Resolution = ResolutionPreset.FullHd1080p;
                    TimingMode = TimingMode.RealTimeSync;
                    TargetFps = 60;
                    BitrateMbps = 20;
                    SpeedMultiplier = 1.0;
                    CaptureMode = CaptureEngineMode.Auto;
                    FrameDelaySeconds = 0;
                    RecordMicrophone = true;
                    break;

                case "fhd30":
                    Resolution = ResolutionPreset.FullHd1080p;
                    TimingMode = TimingMode.RealTimeSync;
                    TargetFps = 30;
                    BitrateMbps = 12;
                    SpeedMultiplier = 1.0;
                    CaptureMode = CaptureEngineMode.Auto;
                    FrameDelaySeconds = 0;
                    RecordMicrophone = true;
                    break;

                case "timelapse":
                    Resolution = ResolutionPreset.Hd720p;
                    TimingMode = TimingMode.FixedFps;
                    TargetFps = 30;
                    BitrateMbps = 8;
                    SpeedMultiplier = 2.0;
                    CaptureMode = CaptureEngineMode.Auto;
                    FrameDelaySeconds = 0;
                    RecordMicrophone = false;
                    break;

                case "lite480":
                case "lite":
                    Resolution = ResolutionPreset.Sd480p;
                    TimingMode = TimingMode.RealTimeSync;
                    TargetFps = 30;
                    BitrateMbps = 5;
                    SpeedMultiplier = 1.0;
                    CaptureMode = CaptureEngineMode.Auto;
                    FrameDelaySeconds = 0;
                    RecordMicrophone = true;
                    break;
            }
        }

        public string GetResolutionLabel()
        {
            switch (Resolution)
            {
                case ResolutionPreset.Native:
                    return "Натив";
                case ResolutionPreset.FullHd1080p:
                    return "1080p";
                case ResolutionPreset.Hd720p:
                    return "720p";
                case ResolutionPreset.Sd480p:
                    return "480p";
                case ResolutionPreset.Compact360p:
                    return "360p";
                default:
                    return "720p";
            }
        }

        public string GetSummaryText()
        {
            string res = GetResolutionLabel();
            string engine;
            switch (CaptureMode)
            {
                case CaptureEngineMode.WindowsGraphicsCapture:
                    engine = "Экран Win";
                    break;
                case CaptureEngineMode.MixedRealityCamera:
                    engine = "MR/Камера";
                    break;
                case CaptureEngineMode.NativeGpuH264:
                    engine = "Lumia GPU";
                    break;
                case CaptureEngineMode.LegacyScreenCapture:
                    engine = "Legacy";
                    break;
                default:
                    engine = "Авто";
                    break;
            }
            string fpsText = string.Format(CultureInfo.InvariantCulture, "{0} FPS", TargetFps);
            string speed = Math.Abs(SpeedMultiplier - 1.0) < 0.01
                ? string.Empty
                : string.Format(CultureInfo.InvariantCulture, " • {0:0.##}x", SpeedMultiplier);
            string mic = (RecordMicrophone && Math.Abs(SpeedMultiplier - 1.0) < 0.01)
                ? " • Мик"
                : " • Без звука";
            return string.Format(
                CultureInfo.InvariantCulture,
                "{0} • {1} • {2} Мбит/с • {3}{4}{5}",
                res,
                fpsText,
                BitrateMbps,
                engine,
                speed,
                mic);
        }

        private static int GetInt(Windows.Foundation.Collections.IPropertySet values, string key, int fallback)
        {
            object raw;
            if (values.TryGetValue(Prefix + key, out raw) && raw != null)
            {
                try
                {
                    return Convert.ToInt32(raw, CultureInfo.InvariantCulture);
                }
                catch
                {
                    return fallback;
                }
            }
            return fallback;
        }

        private static double GetDouble(Windows.Foundation.Collections.IPropertySet values, string key, double fallback)
        {
            object raw;
            if (values.TryGetValue(Prefix + key, out raw) && raw != null)
            {
                try
                {
                    return Convert.ToDouble(raw, CultureInfo.InvariantCulture);
                }
                catch
                {
                    return fallback;
                }
            }
            return fallback;
        }

        private static bool GetBool(Windows.Foundation.Collections.IPropertySet values, string key, bool fallback)
        {
            object raw;
            if (values.TryGetValue(Prefix + key, out raw) && raw != null)
            {
                try
                {
                    return Convert.ToBoolean(raw, CultureInfo.InvariantCulture);
                }
                catch
                {
                    return fallback;
                }
            }
            return fallback;
        }

        private static string GetString(Windows.Foundation.Collections.IPropertySet values, string key, string fallback)
        {
            object raw;
            if (values.TryGetValue(Prefix + key, out raw) && raw is string)
            {
                string s = (string)raw;
                if (!string.IsNullOrWhiteSpace(s))
                {
                    return s;
                }
            }
            return fallback;
        }

        private static int ClampInt(int val, int min, int max)
        {
            if (val < min) return min;
            if (val > max) return max;
            return val;
        }

        private static double ClampDouble(double val, double min, double max)
        {
            if (val < min) return min;
            if (val > max) return max;
            return val;
        }

        private static T ClampEnum<T>(int val, T min, T max)
        {
            int minInt = Convert.ToInt32(min, CultureInfo.InvariantCulture);
            int maxInt = Convert.ToInt32(max, CultureInfo.InvariantCulture);
            if (val < minInt || val > maxInt)
            {
                return min;
            }
            return (T)(object)val;
        }
    }
}
