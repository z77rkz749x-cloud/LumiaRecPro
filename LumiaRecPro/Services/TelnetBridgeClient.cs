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
    public sealed class PersistentTelnetSession : IDisposable
    {
        private StreamSocket _socket;
        private DataWriter _writer;
        private DataReader _reader;
        private CancellationTokenSource _drainCts;
        private readonly SemaphoreSlim _sendLock = new SemaphoreSlim(1, 1);
        private bool _disposed;

        public bool IsConnected
        {
            get { return !_disposed && _socket != null && _writer != null; }
        }

        public async Task ConnectAsync(string host, int port)
        {
            string safeHost = string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host.Trim();
            int safePort = port > 0 && port <= 65535 ? port : 9999;

            var socket = new StreamSocket();
            var connectCts = new CancellationTokenSource(4000);
            try
            {
                await socket.ConnectAsync(new HostName(safeHost), safePort.ToString(CultureInfo.InvariantCulture)).AsTask(connectCts.Token);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
            finally
            {
                connectCts.Dispose();
            }

            _socket = socket;
            _writer = new DataWriter(_socket.OutputStream);
            _reader = new DataReader(_socket.InputStream);
            _reader.InputStreamOptions = InputStreamOptions.Partial;
            _drainCts = new CancellationTokenSource();

            // Drain incoming banner/echo continuously so the TCP receive buffer never blocks cmd.exe.
            var ignored = DrainLoopAsync();
            await Task.Delay(150);
        }

        public async Task SendLineAsync(string command)
        {
            if (_disposed || _writer == null)
            {
                throw new ObjectDisposedException("PersistentTelnetSession");
            }

            await _sendLock.WaitAsync();
            try
            {
                if (_disposed || _writer == null)
                {
                    return;
                }

                byte[] payload = Encoding.UTF8.GetBytes((command ?? string.Empty) + "\r\n");
                _writer.WriteBytes(payload);
                await _writer.StoreAsync();
                await _writer.FlushAsync();
            }
            finally
            {
                _sendLock.Release();
            }
        }

        public async Task CloseGracefullyAsync()
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                if (_writer != null)
                {
                    await SendLineAsync("exit");
                    await Task.Delay(200);
                }
            }
            catch
            {
                // Ignore graceful exit send errors.
            }

            Dispose();
        }

        private async Task DrainLoopAsync()
        {
            try
            {
                while (!_disposed && _reader != null && _drainCts != null && !_drainCts.IsCancellationRequested)
                {
                    uint loaded = await _reader.LoadAsync(4096).AsTask(_drainCts.Token);
                    if (loaded == 0)
                    {
                        break;
                    }
                    _reader.ReadBuffer(loaded);
                }
            }
            catch
            {
                // Expected on socket close or cancellation.
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;

            if (_drainCts != null)
            {
                try { _drainCts.Cancel(); } catch { }
                _drainCts.Dispose();
                _drainCts = null;
            }

            if (_writer != null)
            {
                try { _writer.DetachStream(); } catch { }
                _writer.Dispose();
                _writer = null;
            }

            if (_reader != null)
            {
                try { _reader.DetachStream(); } catch { }
                _reader.Dispose();
                _reader = null;
            }

            if (_socket != null)
            {
                _socket.Dispose();
                _socket = null;
            }

            _sendLock.Dispose();
        }
    }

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

        public async Task<PersistentTelnetSession> OpenPersistentSessionAsync(string host, int port)
        {
            var session = new PersistentTelnetSession();
            await session.ConnectAsync(host, port);
            return session;
        }

        public async Task<DiagnosticResult> TestAndDiagnoseAsync(string host, int port, string screenCapturePath)
        {
            var result = new DiagnosticResult
            {
                PackageFamilyName = GetPackageFamilyName(),
                LoopbackCommand = GetLoopbackExemptionCommand(),
                TelnetConnected = false,
                ScreenCaptureFound = false,
                ResolvedPort = 0,
                ResolvedScreenCapturePath = string.Empty,
                Details = string.Empty,
                ErrorMessage = string.Empty
            };

            string safeHost = string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host.Trim();
            int safePort = port > 0 && port <= 65535 ? port : 9999;
            string safePath = string.IsNullOrWhiteSpace(screenCapturePath)
                ? @"C:\Windows\System32\ScreenCapture.exe"
                : screenCapturePath.Trim();

            var portsToTry = new List<int>();
            portsToTry.Add(safePort);
            int fallbackPort = safePort == 23 ? 9999 : 23;
            portsToTry.Add(fallbackPort);

            Exception lastConnEx = null;
            int activePort = safePort;

            for (int p = 0; p < portsToTry.Count; p++)
            {
                int candidatePort = portsToTry[p];
                try
                {
                    AppLogger.Info(string.Format(CultureInfo.InvariantCulture, "Проверка Telnet {0}:{1}...", safeHost, candidatePort));
                    string pingOutput = await ExecuteCommandAsync(safeHost, candidatePort, "echo __LR^_PONG__", 2200);
                    if (pingOutput != null &&
                        (pingOutput.IndexOf("__LR_PONG__", StringComparison.OrdinalIgnoreCase) >= 0 || pingOutput.Length > 0))
                    {
                        result.TelnetConnected = true;
                        result.ResolvedPort = candidatePort;
                        activePort = candidatePort;
                        break;
                    }
                }
                catch (Exception ex)
                {
                    lastConnEx = ex;
                }
            }

            if (!result.TelnetConnected)
            {
                if (lastConnEx != null)
                {
                    result.ErrorMessage = DescribeConnectionError(lastConnEx, safePort);
                    result.Details = result.ErrorMessage;
                    AppLogger.Error("Ошибка диагностики CMD Injector", lastConnEx);
                }
                else
                {
                    result.ErrorMessage = "Нет ответа от CMD Injector (порты 9999 / 23).";
                    result.Details = result.ErrorMessage;
                }
                return result;
            }

            try
            {
                string resolvedExe = await ProbeScreenCaptureAsync(safeHost, activePort, safePath);
                if (!string.IsNullOrEmpty(resolvedExe))
                {
                    result.ScreenCaptureFound = true;
                    result.ResolvedScreenCapturePath = resolvedExe;
                }

                result.Details = string.Format(
                    CultureInfo.InvariantCulture,
                    "Telnet {0}:{1} = ОК; Захватчик = {2}",
                    safeHost,
                    activePort,
                    result.ScreenCaptureFound ? result.ResolvedScreenCapturePath : "Не найден");

                AppLogger.Info(result.Details);
            }
            catch (Exception ex)
            {
                result.ErrorMessage = DescribeConnectionError(ex, activePort);
                result.Details = result.ErrorMessage;
                AppLogger.Error("Ошибка проверки ScreenCapture.exe", ex);
            }

            return result;
        }

        private async Task<string> ProbeScreenCaptureAsync(string host, int port, string preferredPath)
        {
            string probeCmd = string.Format(
                CultureInfo.InvariantCulture,
                "if exist \"{0}\" (echo __SC^_FOUND__=\"{0}\") else (if exist \"C:\\Windows\\System32\\ScreenCapture.exe\" (echo __SC^_FOUND__=\"C:\\Windows\\System32\\ScreenCapture.exe\") else (if exist \"C:\\Windows\\System32\\msnap.exe\" (echo __SC^_FOUND__=\"C:\\Windows\\System32\\msnap.exe\") else (echo __SC^_MISS__)))",
                preferredPath);

            string output = await ExecuteCommandAsync(host, port, probeCmd, 2500);
            string found = ExtractMarkerPath(output, "__SC_FOUND__=");
            if (!string.IsNullOrEmpty(found))
            {
                return found;
            }

            // Fallback: check PATH via where ScreenCapture.exe
            string whereOutput = await ExecuteCommandAsync(
                host,
                port,
                "for /f \"delims=\" %i in ('where ScreenCapture.exe 2^>nul') do @echo __SC^_FOUND__=\"%i\"",
                2500);
            return ExtractMarkerPath(whereOutput, "__SC_FOUND__=");
        }

        private static string ExtractMarkerPath(string output, string marker)
        {
            if (string.IsNullOrEmpty(output))
            {
                return string.Empty;
            }

            int idx = output.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                return string.Empty;
            }

            int start = idx + marker.Length;
            int end = output.IndexOfAny(new[] { '\r', '\n' }, start);
            string raw = end >= 0 ? output.Substring(start, end - start) : output.Substring(start);
            return raw.Trim().Trim('"');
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
                await ReadAvailableTextAsync(reader, 220);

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
                    if (partial.IndexOf("__SC_FOUND__=", StringComparison.Ordinal) >= 0 ||
                        partial.IndexOf("__SC_MISS__", StringComparison.Ordinal) >= 0 ||
                        partial.IndexOf("__LR_PONG__", StringComparison.Ordinal) >= 0 ||
                        partial.IndexOf("__SHOT_DONE__", StringComparison.Ordinal) >= 0)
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

        private static string DescribeConnectionError(Exception ex, int port)
        {
            string msg = ex.Message ?? string.Empty;
            if (msg.IndexOf("refused", StringComparison.OrdinalIgnoreCase) >= 0 ||
                msg.IndexOf("отверг", StringComparison.OrdinalIgnoreCase) >= 0 ||
                msg.IndexOf("cannot be reached", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return string.Format(
                    CultureInfo.InvariantCulture,
                    "Не удалось подключиться к 127.0.0.1:{0}. Выполни команду CheckNetIsolation в CMD Injector (кнопка ниже) и убедись, что CMD Injector запущен.",
                    port);
            }

            if (ex is OperationCanceledException || msg.IndexOf("timed out", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return string.Format(
                    CultureInfo.InvariantCulture,
                    "Таймаут подключения к CMD Injector (127.0.0.1:{0}). Проверь запуск telnetd.exe и разрешение Loopback.",
                    port);
            }

            return "Ошибка подключения к CMD Injector: " + msg;
        }
    }
}
