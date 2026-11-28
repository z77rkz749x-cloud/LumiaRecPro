using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LumiaRecPro.Models;
using Windows.ApplicationModel;
using Windows.Networking;
using Windows.Networking.Connectivity;
using Windows.Storage;

namespace LumiaRecPro.Services
{
    public sealed class PersistentTelnetSession : IDisposable
    {
        private const int MaxCapturedBytes = 8192;
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

        private TcpClient _tcp;
        private NetworkStream _stream;
        private CancellationTokenSource _drainCts;
        private readonly SemaphoreSlim _sendLock = new SemaphoreSlim(1, 1);
        private readonly object _outputLock = new object();
        private readonly List<byte> _outputBytes = new List<byte>(1024);
        private bool _disposed;

        public bool IsConnected
        {
            get { return !_disposed && _tcp != null && _tcp.Connected && _stream != null; }
        }

        public async Task ConnectAsync(string host, int port, int connectTimeoutMs = 3500)
        {
            string safeHost = string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host.Trim();
            int safePort = port > 0 && port <= 65535 ? port : 9999;

            var tcp = new TcpClient(AddressFamily.InterNetwork);
            tcp.NoDelay = true;

            try
            {
                Task connectTask = tcp.ConnectAsync(safeHost, safePort);
                Task winner = await Task.WhenAny(connectTask, Task.Delay(connectTimeoutMs));
                if (winner != connectTask)
                {
                    var ignoredFault = connectTask.ContinueWith(
                        t => { Exception ex = t.Exception; },
                        TaskContinuationOptions.OnlyOnFaulted);
                    throw new TimeoutException(string.Format(
                        CultureInfo.InvariantCulture,
                        "Таймаут TCP-подключения к {0}:{1} ({2} мс)",
                        safeHost,
                        safePort,
                        connectTimeoutMs));
                }

                await connectTask;
            }
            catch
            {
                try { tcp.Dispose(); } catch { }
                throw;
            }

            _tcp = tcp;
            _stream = tcp.GetStream();
            _drainCts = new CancellationTokenSource();

            var ignoredDrain = DrainLoopAsync();
            // Give CMD Injector's telnetd.exe + spawned cmd.exe 200ms to finish prompt setup (matches CMD.Injector Terminal.xaml.cs).
            await Task.Delay(200);
        }

        public async Task SendLineAsync(string command)
        {
            if (_disposed || _stream == null)
            {
                throw new ObjectDisposedException("PersistentTelnetSession");
            }

            await _sendLock.WaitAsync();
            try
            {
                if (_disposed || _stream == null)
                {
                    return;
                }

                byte[] payload = Utf8NoBom.GetBytes((command ?? string.Empty) + "\r\n");
                await _stream.WriteAsync(payload, 0, payload.Length);
                await _stream.FlushAsync();
            }
            finally
            {
                _sendLock.Release();
            }
        }

        public string GetCapturedOutput()
        {
            byte[] snapshot;
            lock (_outputLock)
            {
                snapshot = _outputBytes.ToArray();
            }
            return TelnetBridgeClient.StripTelnetIac(snapshot);
        }

        public async Task CloseGracefullyAsync()
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                if (_stream != null && _tcp != null && _tcp.Connected)
                {
                    await SendLineAsync("exit");
                    await Task.Delay(150);
                }
            }
            catch
            {
                // Ignore graceful exit errors.
            }

            Dispose();
        }

        private async Task DrainLoopAsync()
        {
            byte[] buffer = new byte[2048];
            try
            {
                while (!_disposed && _stream != null && _drainCts != null && !_drainCts.IsCancellationRequested)
                {
                    int read = await _stream.ReadAsync(buffer, 0, buffer.Length, _drainCts.Token);
                    if (read <= 0)
                    {
                        break;
                    }

                    lock (_outputLock)
                    {
                        if (_outputBytes.Count < MaxCapturedBytes)
                        {
                            int toCopy = Math.Min(read, MaxCapturedBytes - _outputBytes.Count);
                            for (int i = 0; i < toCopy; i++)
                            {
                                _outputBytes.Add(buffer[i]);
                            }
                        }
                    }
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
                try { _drainCts.Dispose(); } catch { }
                _drainCts = null;
            }

            if (_stream != null)
            {
                try { _stream.Dispose(); } catch { }
                _stream = null;
            }

            if (_tcp != null)
            {
                try { _tcp.Dispose(); } catch { }
                _tcp = null;
            }

            try { _sendLock.Dispose(); } catch { }
        }
    }

    public sealed class TelnetBridgeClient
    {
        private const string DiagProbeFileName = "lr_diag_probe.txt";
        private const string DiagDoneFileName = "lr_diag_done.flag";
        private const string DiagWhereFileName = "lr_diag_where.txt";

        private struct EndpointCandidate
        {
            public string Host;
            public int Port;
        }

        public string GetPackageFamilyName()
        {
            try
            {
                return Package.Current.Id.FamilyName;
            }
            catch
            {
                return "LumiaRecPro_PublisherId";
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

        public async Task<bool> IsNativeEngineBundledAsync()
        {
            try
            {
                IStorageItem assetsItem = await Package.Current.InstalledLocation.TryGetItemAsync("Assets");
                var assetsFolder = assetsItem as StorageFolder;
                if (assetsFolder == null) return false;

                IStorageItem engineItem = await assetsFolder.TryGetItemAsync("Engine");
                var engineFolder = engineItem as StorageFolder;
                if (engineFolder == null) return false;

                IStorageItem exeItem = await engineFolder.TryGetItemAsync("LumiaCaptureEngine.exe");
                return exeItem is StorageFile;
            }
            catch
            {
                return false;
            }
        }

        public async Task<DiagnosticResult> TestAndDiagnoseAsync(string host, int port, string screenCapturePath)
        {
            bool bundled = await IsNativeEngineBundledAsync();
            var result = new DiagnosticResult
            {
                PackageFamilyName = GetPackageFamilyName(),
                LoopbackCommand = GetLoopbackExemptionCommand(),
                TelnetConnected = false,
                ScreenCaptureFound = false,
                NativeEngineBundled = bundled,
                ResolvedHost = string.Empty,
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

            List<EndpointCandidate> candidates = BuildCandidateEndpoints(safeHost, safePort);
            StorageFolder localFolder = ApplicationData.Current.LocalFolder;
            string probePath = Path.Combine(localFolder.Path, DiagProbeFileName);
            string donePath = Path.Combine(localFolder.Path, DiagDoneFileName);
            string wherePath = Path.Combine(localFolder.Path, DiagWhereFileName);

            var endpointErrors = new List<string>();
            bool sawAccessDenied = false;
            bool sawCmdNoFile = false;

            for (int i = 0; i < candidates.Count; i++)
            {
                EndpointCandidate ep = candidates[i];
                await CleanupDiagFilesAsync(localFolder);

                var session = new PersistentTelnetSession();
                bool connectedTcp = false;
                try
                {
                    AppLogger.Info(string.Format(CultureInfo.InvariantCulture, "Проверка Telnet (TcpClient) {0}:{1}...", ep.Host, ep.Port));
                    await session.ConnectAsync(ep.Host, ep.Port, 3500);
                    connectedTcp = true;
                }
                catch (Exception ex)
                {
                    if (IsAccessDeniedError(ex))
                    {
                        sawAccessDenied = true;
                    }
                    string errLine = FormatEndpointError(ep.Host, ep.Port, ex);
                    endpointErrors.Add(errLine);
                    AppLogger.Warn(errLine);
                    session.Dispose();
                    continue;
                }

                if (!connectedTcp)
                {
                    session.Dispose();
                    continue;
                }

                try
                {
                    // File-based handshake (proven by CMD.Injector Terminal): immune to telnetd.exe echo/IAC quirks.
                    await session.SendLineAsync(string.Format(CultureInfo.InvariantCulture, ">\"{0}\" echo PING_OK", probePath));
                    await Task.Delay(50);
                    await session.SendLineAsync(string.Format(CultureInfo.InvariantCulture, "if exist \"{0}\" >>\"{1}\" echo SC={0}", safePath, probePath));
                    await Task.Delay(50);
                    await session.SendLineAsync(string.Format(CultureInfo.InvariantCulture, "if exist \"C:\\Windows\\System32\\ScreenCapture.exe\" >>\"{0}\" echo SC=C:\\Windows\\System32\\ScreenCapture.exe", probePath));
                    await Task.Delay(50);
                    await session.SendLineAsync(string.Format(CultureInfo.InvariantCulture, "if exist \"C:\\Windows\\System32\\msnap.exe\" >>\"{0}\" echo SC=C:\\Windows\\System32\\msnap.exe", probePath));
                    await Task.Delay(50);
                    await session.SendLineAsync(string.Format(CultureInfo.InvariantCulture, ">\"{0}\" echo DONE", donePath));

                    await WaitForFileAsync(localFolder, DiagDoneFileName, 4000);
                    string probeText = await ReadTextFileSafeAsync(localFolder, DiagProbeFileName);
                    string telnetStdout = session.GetCapturedOutput();

                    if (!string.IsNullOrEmpty(probeText) &&
                        probeText.IndexOf("PING_OK", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        result.TelnetConnected = true;
                        result.ResolvedHost = ep.Host;
                        result.ResolvedPort = ep.Port;

                        string foundSc = ExtractScreenCaptureFromProbe(probeText);
                        if (!string.IsNullOrEmpty(foundSc))
                        {
                            result.ScreenCaptureFound = true;
                            result.ResolvedScreenCapturePath = foundSc;
                        }
                        else
                        {
                            await DeleteFileIfExistsAsync(localFolder, DiagDoneFileName);
                            await DeleteFileIfExistsAsync(localFolder, DiagWhereFileName);

                            await session.SendLineAsync(string.Format(CultureInfo.InvariantCulture, "where ScreenCapture.exe >\"{0}\" 2>nul", wherePath));
                            await Task.Delay(50);
                            await session.SendLineAsync(string.Format(CultureInfo.InvariantCulture, ">\"{0}\" echo DONE", donePath));

                            await WaitForFileAsync(localFolder, DiagDoneFileName, 2500);
                            string whereText = await ReadTextFileSafeAsync(localFolder, DiagWhereFileName);
                            string fromWhere = ExtractFirstExeLine(whereText);
                            if (!string.IsNullOrEmpty(fromWhere))
                            {
                                result.ScreenCaptureFound = true;
                                result.ResolvedScreenCapturePath = fromWhere;
                            }
                        }

                        await session.CloseGracefullyAsync();
                        await CleanupDiagFilesAsync(localFolder);

                        result.Details = string.Format(
                            CultureInfo.InvariantCulture,
                            "Telnet {0}:{1} = ОК; Движок = {2}; ScreenCapture = {3}",
                            result.ResolvedHost,
                            result.ResolvedPort,
                            result.NativeEngineBundled ? "GPU H.264 (до 60 FPS)" : "Не встроен",
                            result.ScreenCaptureFound ? result.ResolvedScreenCapturePath : "Не найден");

                        AppLogger.Info(result.Details);
                        return result;
                    }
                    else
                    {
                        sawCmdNoFile = true;
                        string snippet = BuildCompactSnippet(telnetStdout);
                        string msg = string.IsNullOrEmpty(snippet)
                            ? string.Format(CultureInfo.InvariantCulture, "{0}:{1}: TCP открылся, но cmd.exe не создал файл проверки в LocalState", ep.Host, ep.Port)
                            : string.Format(CultureInfo.InvariantCulture, "{0}:{1}: TCP открылся, cmd.exe не создал файл (вывод: {2})", ep.Host, ep.Port, snippet);
                        endpointErrors.Add(msg);
                        AppLogger.Warn(msg);
                        await session.CloseGracefullyAsync();
                    }
                }
                catch (Exception ex)
                {
                    string errLine = FormatEndpointError(ep.Host, ep.Port, ex);
                    endpointErrors.Add(errLine);
                    AppLogger.Error("Ошибка обмена с CMD Injector", ex);
                    session.Dispose();
                }
                finally
                {
                    await CleanupDiagFilesAsync(localFolder);
                }
            }

            result.ErrorMessage = BuildDiagnosticFailureMessage(endpointErrors, sawAccessDenied, sawCmdNoFile);
            result.Details = result.ErrorMessage;
            AppLogger.Error("Диагностика CMD Injector не пройдена:\n" + result.ErrorMessage);
            return result;
        }

        public async Task<bool> ExecuteWithFlagAsync(PersistentTelnetSession session, string command, string flagFileName, int timeoutMs = 3500)
        {
            if (session == null || !session.IsConnected)
            {
                throw new InvalidOperationException("Сессия Telnet не подключена.");
            }

            StorageFolder localFolder = ApplicationData.Current.LocalFolder;
            string flagPath = Path.Combine(localFolder.Path, flagFileName);
            await DeleteFileIfExistsAsync(localFolder, flagFileName);

            string wrapped = string.Format(CultureInfo.InvariantCulture, "{0} & >\"{1}\" echo DONE", command ?? string.Empty, flagPath);
            await session.SendLineAsync(wrapped);
            bool completed = await WaitForFileAsync(localFolder, flagFileName, timeoutMs);
            await DeleteFileIfExistsAsync(localFolder, flagFileName);
            return completed;
        }

        public async Task<string> ExecuteCommandAsync(string host, int port, string command, int waitMs = 1500)
        {
            var session = new PersistentTelnetSession();
            try
            {
                await session.ConnectAsync(host, port, 3500);
                await session.SendLineAsync(command);
                if (waitMs > 0)
                {
                    await Task.Delay(waitMs);
                }
                string captured = session.GetCapturedOutput();
                await session.CloseGracefullyAsync();
                return captured;
            }
            finally
            {
                session.Dispose();
            }
        }

        internal static string StripTelnetIac(byte[] raw)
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

        private static List<EndpointCandidate> BuildCandidateEndpoints(string safeHost, int safePort)
        {
            var list = new List<EndpointCandidate>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            int fallbackPort = safePort == 23 ? 9999 : 23;
            AddCandidate(list, seen, safeHost, safePort);
            AddCandidate(list, seen, safeHost, fallbackPort);

            bool isLoopbackHost =
                string.Equals(safeHost, "127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(safeHost, "localhost", StringComparison.OrdinalIgnoreCase);

            if (isLoopbackHost)
            {
                try
                {
                    IReadOnlyList<HostName> hostNames = NetworkInformation.GetHostNames();
                    if (hostNames != null)
                    {
                        for (int i = 0; i < hostNames.Count; i++)
                        {
                            HostName hn = hostNames[i];
                            if (hn == null || hn.Type != HostNameType.Ipv4 || string.IsNullOrWhiteSpace(hn.CanonicalName))
                            {
                                continue;
                            }

                            string ip = hn.CanonicalName.Trim();
                            if (string.Equals(ip, "127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(ip, "0.0.0.0", StringComparison.OrdinalIgnoreCase) ||
                                ip.StartsWith("127.", StringComparison.OrdinalIgnoreCase) ||
                                ip.StartsWith("169.254.", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            IPAddress parsed;
                            if (!IPAddress.TryParse(ip, out parsed) || parsed.AddressFamily != AddressFamily.InterNetwork)
                            {
                                continue;
                            }

                            AddCandidate(list, seen, ip, safePort);
                            AddCandidate(list, seen, ip, fallbackPort);
                        }
                    }
                }
                catch
                {
                    // Ignore NetworkInformation enumeration failure.
                }
            }

            return list;
        }

        private static void AddCandidate(List<EndpointCandidate> list, HashSet<string> seen, string host, int port)
        {
            string key = string.Format(CultureInfo.InvariantCulture, "{0}:{1}", host, port);
            if (seen.Add(key))
            {
                list.Add(new EndpointCandidate { Host = host, Port = port });
            }
        }

        private static async Task<bool> WaitForFileAsync(StorageFolder folder, string fileName, int timeoutMs)
        {
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                try
                {
                    IStorageItem item = await folder.TryGetItemAsync(fileName);
                    if (item != null)
                    {
                        // Small settle delay so cmd.exe closes the redirected handle.
                        await Task.Delay(50);
                        return true;
                    }
                }
                catch
                {
                    // Ignore transient storage check error.
                }
                await Task.Delay(120);
            }
            return false;
        }

        private static async Task<string> ReadTextFileSafeAsync(StorageFolder folder, string fileName)
        {
            try
            {
                IStorageItem item = await folder.TryGetItemAsync(fileName);
                var file = item as StorageFile;
                if (file == null)
                {
                    return string.Empty;
                }

                using (Stream stream = await file.OpenStreamForReadAsync())
                {
                    byte[] buffer = new byte[4096];
                    int read = await stream.ReadAsync(buffer, 0, buffer.Length);
                    if (read <= 0)
                    {
                        return string.Empty;
                    }
                    return Encoding.UTF8.GetString(buffer, 0, read);
                }
            }
            catch
            {
                return string.Empty;
            }
        }

        private static async Task DeleteFileIfExistsAsync(StorageFolder folder, string fileName)
        {
            try
            {
                IStorageItem item = await folder.TryGetItemAsync(fileName);
                if (item != null)
                {
                    await item.DeleteAsync(StorageDeleteOption.PermanentDelete);
                }
            }
            catch
            {
                // Ignore delete error.
            }
        }

        private static async Task CleanupDiagFilesAsync(StorageFolder folder)
        {
            await DeleteFileIfExistsAsync(folder, DiagDoneFileName);
            await DeleteFileIfExistsAsync(folder, DiagProbeFileName);
            await DeleteFileIfExistsAsync(folder, DiagWhereFileName);
        }

        private static string ExtractScreenCaptureFromProbe(string probeText)
        {
            if (string.IsNullOrEmpty(probeText))
            {
                return string.Empty;
            }

            string[] lines = probeText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.StartsWith("SC=", StringComparison.OrdinalIgnoreCase))
                {
                    string candidate = line.Substring(3).Trim().Trim('"');
                    if (!string.IsNullOrEmpty(candidate))
                    {
                        return candidate;
                    }
                }
            }

            return string.Empty;
        }

        private static string ExtractFirstExeLine(string whereText)
        {
            if (string.IsNullOrEmpty(whereText))
            {
                return string.Empty;
            }

            string[] lines = whereText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim().Trim('"');
                if (line.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    return line;
                }
            }

            return string.Empty;
        }

        private static string BuildCompactSnippet(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return string.Empty;
            }

            string single = raw.Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (single.Length > 110)
            {
                return single.Substring(0, 110) + "...";
            }
            return single;
        }

        private static bool IsAccessDeniedError(Exception ex)
        {
            Exception cur = ex;
            while (cur != null)
            {
                var sex = cur as SocketException;
                if (sex != null && sex.SocketErrorCode == SocketError.AccessDenied)
                {
                    return true;
                }
                if (cur.HResult == unchecked((int)0x80070005) || cur.HResult == unchecked((int)0x8007271D))
                {
                    return true;
                }
                cur = cur.InnerException;
            }
            return false;
        }

        private static string FormatEndpointError(string host, int port, Exception ex)
        {
            Exception innermost = ex;
            while (innermost.InnerException != null)
            {
                innermost = innermost.InnerException;
            }

            var sex = innermost as SocketException;
            if (sex != null)
            {
                return string.Format(
                    CultureInfo.InvariantCulture,
                    "{0}:{1} → SocketError.{2} ({3}, 0x{4:X8})",
                    host,
                    port,
                    sex.SocketErrorCode,
                    (int)sex.SocketErrorCode,
                    sex.HResult);
            }

            return string.Format(
                CultureInfo.InvariantCulture,
                "{0}:{1} → {2}: {3} (0x{4:X8})",
                host,
                port,
                innermost.GetType().Name,
                innermost.Message,
                innermost.HResult);
        }

        private static string BuildDiagnosticFailureMessage(List<string> endpointErrors, bool sawAccessDenied, bool sawCmdNoFile)
        {
            var sb = new StringBuilder();
            sb.AppendLine("Не удалось подключиться к CMD Injector.");

            if (endpointErrors.Count > 0)
            {
                sb.AppendLine("Проверено:");
                for (int i = 0; i < endpointErrors.Count; i++)
                {
                    sb.Append("• ");
                    sb.AppendLine(endpointErrors[i]);
                }
            }

            if (sawCmdNoFile)
            {
                sb.Append("TCP-порт ответил, но cmd.exe не смог создать файл проверки в LocalState — проверь права или перезагрузи телефон.");
            }
            else if (sawAccessDenied)
            {
                sb.Append("Loopback заблокирован (AccessDenied). Если CheckNetIsolation уже ответил «OK.», полностью закрой LumiaRec Pro (удерживай «Назад» → закрой карточку) и открой снова.");
            }
            else
            {
                sb.Append("1) Выполни CheckNetIsolation (кнопка выше). 2) Если уже выдало «OK.», полностью закрой LumiaRec Pro (через «Назад») и запусти заново. 3) Убедись, что в CMD Injector работает вкладка Terminal.");
            }

            return sb.ToString();
        }
    }
}
