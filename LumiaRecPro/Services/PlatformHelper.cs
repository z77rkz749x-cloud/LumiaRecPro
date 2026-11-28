using System;
using System.Runtime.CompilerServices;
using Windows.ApplicationModel;
using Windows.Foundation.Metadata;
using Windows.Graphics.Capture;
using Windows.System.Profile;

namespace LumiaRecPro.Services
{
    public static class PlatformHelper
    {
        public static string GetDeviceFamily()
        {
            try
            {
                string df = AnalyticsInfo.VersionInfo != null ? AnalyticsInfo.VersionInfo.DeviceFamily : null;
                return string.IsNullOrWhiteSpace(df) ? "Windows.Desktop" : df;
            }
            catch
            {
                return "Windows.Desktop";
            }
        }

        public static bool IsMobile
        {
            get { return string.Equals(GetDeviceFamily(), "Windows.Mobile", StringComparison.OrdinalIgnoreCase); }
        }

        public static bool IsDesktop
        {
            get { return string.Equals(GetDeviceFamily(), "Windows.Desktop", StringComparison.OrdinalIgnoreCase); }
        }

        public static bool IsXbox
        {
            get { return string.Equals(GetDeviceFamily(), "Windows.Xbox", StringComparison.OrdinalIgnoreCase); }
        }

        public static bool IsHolographic
        {
            get { return string.Equals(GetDeviceFamily(), "Windows.Holographic", StringComparison.OrdinalIgnoreCase); }
        }

        public static string GetFriendlyDeviceName()
        {
            string df = GetDeviceFamily();
            if (string.Equals(df, "Windows.Mobile", StringComparison.OrdinalIgnoreCase))
            {
                return "Windows 10 Mobile";
            }
            if (string.Equals(df, "Windows.Xbox", StringComparison.OrdinalIgnoreCase))
            {
                return "Xbox";
            }
            if (string.Equals(df, "Windows.Holographic", StringComparison.OrdinalIgnoreCase))
            {
                return "HoloLens / Mixed Reality";
            }
            if (string.Equals(df, "Windows.IoT", StringComparison.OrdinalIgnoreCase))
            {
                return "Windows IoT";
            }
            if (string.Equals(df, "Windows.Team", StringComparison.OrdinalIgnoreCase))
            {
                return "Surface Hub";
            }
            return "Windows PC";
        }

        public static string GetProcessorArchitectureName()
        {
            try
            {
                return Package.Current.Id.Architecture.ToString();
            }
            catch
            {
                return "Unknown";
            }
        }

        public static bool IsWindowsGraphicsCaptureSupported()
        {
            if (IsXbox || IsMobile)
            {
                return false;
            }

            try
            {
                if (!ApiInformation.IsTypePresent("Windows.Graphics.Capture.GraphicsCaptureSession") ||
                    !ApiInformation.IsTypePresent("Windows.Graphics.Capture.GraphicsCapturePicker") ||
                    !ApiInformation.IsMethodPresent("Windows.Media.Core.MediaStreamSample", "CreateFromDirect3D11Surface"))
                {
                    return false;
                }

                return CheckWgcSessionSupportedNoInline();
            }
            catch
            {
                return false;
            }
        }

        public static bool IsMixedRealitySupported()
        {
            return IsHolographic;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool CheckWgcSessionSupportedNoInline()
        {
            return GraphicsCaptureSession.IsSupported();
        }
    }
}
