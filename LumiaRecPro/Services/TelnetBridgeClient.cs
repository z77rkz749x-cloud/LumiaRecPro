using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LumiaRecPro.Models;
using Windows.ApplicationModel;
using Windows.Networking;
using Windows.Networking.Sockets;
using Windows.Storage.Streams;

namespace LumiaRecPro.Services
{
    public sealed class TelnetBridgeClient
    {
        public string GetPackageFamilyName()
        {
            try
            {
                return Package.Current.Id.FamilyName;
            }
            catch
            {
                return "LumiaRecPro_<PublisherId>";
            }
        }

        public string GetLoopbackExemptionCommand()
        {
            return "CheckNetIsolation.exe loopbackexempt -a -n=" + GetPackageFamilyName();
        }

        public async Task<DiagnosticResult> TestAndDiagnoseAsync(string host, int port, string screenCapturePath)
        {
            var result = new DiagnosticResult
            {
                PackageFamilyName = GetPackageFamilyName(),
                LoopbackCommand = GetLoopbackExemptionCommand(),
                TelnetConnected = false,
                ScreenCaptureFound = false,
                Details = string.Empty,
                ErrorMessage = string.Empty
            };

            string safeHost = string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host.Trim();
            int safePort = port > 0 && port <= 65535 ? port : 9999;
            string safePath = string.IsNullOrWhiteSpace(screenCapturePath)
                ? @"C:\Windows\System32\ScreenCapture.exe"
                : screenCapturePath.Trim();

            try
            {
                AppLogger.Info(string.Format(CultureInfo.InvariantCulture, "Проверка Telnet {0}:{1}...", safeHost, safePort));
                string pingOutput = await ExecuteCommandAsync(safeHost, safePort, "echo __LUMIAREC_PING__", 2500);
                result.TelnetConnected = pingOutput != null && pingOutput.IndexOf("__LUMIAREC_PING__", StringComparison.OrdinalIgnoreCase) >= 0;

                if (!result.TelnetConnected && pingOutput != null)
                {
                    // Some telnetd builds echo command prompt even if line framing splits token.
                    result.TelnetConnected = pingOutput.Length > 0;
                }

                string checkCmd = string.Format(
                    CultureInfo.InvariantCulture,
                    "if exist \"{0}\" (echo __SC_OK__) else (echo __SC_MISS__)",
                    safePath);

                string checkOutput = await ExecuteCommandAsync(safeHost, safePort, checkCmd, 2500);
                if (checkOutput != null && checkOutput.IndexOf("__SC_OK__", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    result.ScreenCaptureFound = true;
                }

                result.Details = string.Format(
                    CultureInfo.InvariantCulture,
                    "Telnet {0}:{1} = {2}; ScreenCapture.exe = {3}",
                    safeHost,
                    safePort,
                    result.TelnetConnected ? "ОК" : "Нет ответа",
                    result.ScreenCaptureFound ? "Найден" : "Не найден");

                AppLogger.Info(result.Details);
            }
            catch (Exception ex)
            {
                result.ErrorMessage = DescribeConnectionError(ex);
                result.Details = result.ErrorMessage;
                AppLogger.Error("Ошибка диагностики CMD Injector", ex);
            }

            return result;
        }

        public async Task<string> ExecuteCommandAsync(string host, int port, string command, int readTimeoutMs = 1500)
        {
            string safeHost = string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host.Trim();
            int safePort = port > 0 && port <= 65535 ? port : 9999;

            var socket = new StreamSocket();
            DataWriter writer = null;
            DataReader reader = null;
            var cts = new CancellationTokenSource(4000);

            try
            {
                await socket.ConnectAsync(new HostName(safeHost), safePort.ToString(CultureInfo.InvariantCulture)).AsTask(cts.Token);

                writer = new DataWriter(socket.OutputStream);
                reader = new DataReader(socket.InputStream);
                reader.InputStreamOptions = InputStreamOptions.Partial;

                // Drain initial telnet banner briefly if available.
                await ReadAvailableTextAsync(reader, 250);

                byte[] payload = Encoding.UTF8.GetBytes((command ?? string.Empty) + "\r\n");
                writer.WriteBytes(payload);
                await writer.StoreAsync().AsTask(cts.Token);
                await writer.FlushAsync().AsTask(cts.Token);

                string response = await ReadAvailableTextAsync(reader, readTimeoutMs);
                return response;
            }
            finally
            {
                cts.Dispose();
                if (writer != null)
                {
                    try { writer.DetachStream(); } catch { }
                    writer.Dispose();
                }
                if (reader != null)
                {
                    try { reader.DetachStream(); } catch { }
                    reader.Dispose();
                }
                socket.Dispose();
            }
        }

        private static async Task<string> ReadAvailableTextAsync(DataReader reader, int totalWindowMs)
        {
            var collected = new List<byte>();
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(totalWindowMs);

            while (DateTime.UtcNow < deadline)
            {
                int remaining = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
                if (remaining <= 20)
                {
                    break;
                }

                int chunkWait = Math.Min(remaining, 300);
                var readCts = new CancellationTokenSource(chunkWait);
                try
                {
                    uint loaded = await reader.LoadAsync(4096).AsTask(readCts.Token);
                    if (loaded == 0)
                    {
                        break;
                    }

                    byte[] chunk = new byte[loaded];
                    reader.ReadBytes(chunk);
                    collected.AddRange(chunk);

                    string partial = StripTelnetIac(collected.ToArray());
                    if (partial.IndexOf("__SC_OK__", StringComparison.Ordinal) >= 0 ||
                        partial.IndexOf("__SC_MISS__", StringComparison.Ordinal) >= 0)
                    {
                        return partial;
                    }
                }
                catch (OperationCanceledException)
                {
                    if (collected.Count > 0)
                    {
                        break;
                    }
                }
                catch
                {
                    break;
                }
                finally
                {
                    readCts.Dispose();
                }
            }

            return StripTelnetIac(collected.ToArray());
        }

        private static string StripTelnetIac(byte[] raw)
        {
            if (raw == null || raw.Length == 0)
            {
                return string.Empty;
            }

            var clean = new List<byte>(raw.Length);
            int i = 0;
            while (i < raw.Length)
            {
                byte b = raw[i];
                if (b == 0xFF)
                {
                    // Telnet IAC sequence: FF <cmd> [<opt>]
                    if (i + 1 < raw.Length)
                    {
                        byte cmd = raw[i + 1];
                        if (cmd >= 251 && cmd <= 254 && i + 2 < raw.Length)
                        {
                            i += 3;
                            continue;
                        }
                        i += 2;
                        continue;
                    }
                    i++;
                    continue;
                }
                clean.Add(b);
                i++;
            }

            return Encoding.UTF8.GetString(clean.ToArray(), 0, clean.Count);
        }

        private static string DescribeConnectionError(Exception ex)
        {
            string msg = ex.Message ?? string.Empty;
            if (msg.IndexOf("refused", StringComparison.OrdinalIgnoreCase) >= 0 ||
                msg.IndexOf("отверг", StringComparison.OrdinalIgnoreCase) >= 0 ||
                msg.IndexOf("cannot be reached", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "Не удалось подключиться к 127.0.0.1:9999. Проверь, что CMD Injector активен (telnetd) и выполнена команда CheckNetIsolation loopbackexempt.";
            }

            if (ex is OperationCanceledException || msg.IndexOf("timed out", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "Таймаут подключения к CMD Injector (127.0.0.1:9999). Проверь запуск telnetd.exe и разрешение Loopback.";
            }

            return "Ошибка подключения к CMD Injector: " + msg;
        }
    }
}
