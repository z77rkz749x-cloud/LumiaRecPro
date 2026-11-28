using System.Globalization;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace LumiaRecPro.Services
{
    public static class ToastNotificationHelper
    {
        private const string ActiveRecordingTag = "LumiaRecActive";

        private static string EscapeXml(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return string.Empty;
            }

            return text
                .Replace("&", "&amp;")
                .Replace("<", "&lt;")
                .Replace(">", "&gt;")
                .Replace("\"", "&quot;")
                .Replace("'", "&apos;");
        }

        public static void UpdateRecordingBadge(bool active)
        {
            try
            {
                var updater = BadgeUpdateManager.CreateBadgeUpdaterForApplication();
                if (!active)
                {
                    updater.Clear();
                    return;
                }

                var doc = new XmlDocument();
                doc.LoadXml("<badge value=\"activity\" />");
                updater.Update(new BadgeNotification(doc));
            }
            catch
            {
                // Ignore badge update failures on restricted shell states.
            }
        }

        public static void ShowRecordingToast(string profileSummary)
        {
            UpdateRecordingBadge(true);
            try
            {
                string safeSummary = EscapeXml(profileSummary ?? "Идёт захват экрана");
                string xml = string.Format(
                    CultureInfo.InvariantCulture,
                    "<toast launch=\"action=open_recorder\">" +
                    "  <visual>" +
                    "    <binding template=\"ToastGeneric\">" +
                    "      <text>● Идёт запись экрана — LumiaRec Pro</text>" +
                    "      <text>{0}</text>" +
                    "    </binding>" +
                    "  </visual>" +
                    "  <actions>" +
                    "    <action content=\"Остановить запись\" arguments=\"action=stop_recording\" activationType=\"foreground\" />" +
                    "  </actions>" +
                    "  <audio silent=\"true\" />" +
                    "</toast>",
                    safeSummary);

                var doc = new XmlDocument();
                doc.LoadXml(xml);

                var toast = new ToastNotification(doc);
                toast.Tag = ActiveRecordingTag;
                ToastNotificationManager.CreateToastNotifier().Show(toast);
            }
            catch
            {
                // Ignore toast failure on unsupported shell states.
            }
        }

        public static void ClearRecordingToast()
        {
            UpdateRecordingBadge(false);
            try
            {
                ToastNotificationManager.History.Remove(ActiveRecordingTag);
            }
            catch
            {
                // Ignore history removal failure.
            }
        }

        public static void ShowCompletedToast(string fileName, string durationText, string sizeText)
        {
            try
            {
                string safeName = EscapeXml(fileName ?? "video.mp4");
                string details = EscapeXml(string.Format(
                    CultureInfo.InvariantCulture,
                    "{0} ({1} • {2})",
                    safeName,
                    durationText ?? "00:00",
                    sizeText ?? "0 МБ"));

                string xml = string.Format(
                    CultureInfo.InvariantCulture,
                    "<toast launch=\"action=open_library\">" +
                    "  <visual>" +
                    "    <binding template=\"ToastGeneric\">" +
                    "      <text>Запись сохранена в Видео</text>" +
                    "      <text>{0}</text>" +
                    "    </binding>" +
                    "  </visual>" +
                    "  <actions>" +
                    "    <action content=\"Открыть галерею\" arguments=\"action=open_library\" activationType=\"foreground\" />" +
                    "  </actions>" +
                    "</toast>",
                    details);

                var doc = new XmlDocument();
                doc.LoadXml(xml);
                ToastNotificationManager.CreateToastNotifier().Show(new ToastNotification(doc));
            }
            catch
            {
                // Ignore toast failure.
            }
        }

        public static void ShowScreenshotToast(string title, string fileInfo)
        {
            try
            {
                string safeTitle = EscapeXml(title ?? "Скриншот сохранён");
                string safeInfo = EscapeXml(fileInfo ?? "Изображения\\LumiaRec Pro");

                string xml = string.Format(
                    CultureInfo.InvariantCulture,
                    "<toast launch=\"action=open_recorder\">" +
                    "  <visual>" +
                    "    <binding template=\"ToastGeneric\">" +
                    "      <text>{0}</text>" +
                    "      <text>{1}</text>" +
                    "    </binding>" +
                    "  </visual>" +
                    "</toast>",
                    safeTitle,
                    safeInfo);

                var doc = new XmlDocument();
                doc.LoadXml(xml);
                ToastNotificationManager.CreateToastNotifier().Show(new ToastNotification(doc));
            }
            catch
            {
                // Ignore toast failure.
            }
        }
    }
}
