using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace LumiaRecPro.Services
{
    public static class AppLogger
    {
        private const int MaxEntries = 150;
        private static readonly object SyncRoot = new object();
        private static readonly List<string> Entries = new List<string>();

        public static event EventHandler LogUpdated;

        public static void Info(string message)
        {
            Append("INFO", message);
        }

        public static void Warn(string message)
        {
            Append("WARN", message);
        }

        public static void Error(string message, Exception ex = null)
        {
            if (ex != null)
            {
                Append("ERR", string.Format(CultureInfo.InvariantCulture, "{0}: {1}", message, ex.Message));
            }
            else
            {
                Append("ERR", message);
            }
        }

        public static void Clear()
        {
            lock (SyncRoot)
            {
                Entries.Clear();
            }
            RaiseUpdated();
        }

        public static string GetAllText()
        {
            lock (SyncRoot)
            {
                if (Entries.Count == 0)
                {
                    return "Журнал событий пуст.";
                }

                var sb = new StringBuilder();
                for (int i = 0; i < Entries.Count; i++)
                {
                    sb.AppendLine(Entries[i]);
                }
                return sb.ToString();
            }
        }

        private static void Append(string level, string message)
        {
            string line = string.Format(
                CultureInfo.InvariantCulture,
                "[{0:HH:mm:ss}] [{1}] {2}",
                DateTime.Now,
                level,
                message ?? string.Empty);

            lock (SyncRoot)
            {
                if (Entries.Count >= MaxEntries)
                {
                    Entries.RemoveAt(0);
                }
                Entries.Add(line);
            }

            RaiseUpdated();
        }

        private static void RaiseUpdated()
        {
            var handler = LogUpdated;
            if (handler != null)
            {
                try
                {
                    handler(null, EventArgs.Empty);
                }
                catch
                {
                    // Ignore UI listener exceptions when logging from background threads.
                }
            }
        }
    }
}
