using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace QuantResearchAgent.Services
{
    /// <summary>
    /// Safe subprocess + input validation helpers: ArgumentList (no shell interpolation),
    /// concurrent stdout/stderr reads, timeout that kills the process tree.
    /// </summary>
    public static class SafeProcessRunner
    {
        private static readonly Regex SymbolRx = new(@"^[A-Za-z0-9._^=-]{1,20}$", RegexOptions.Compiled);
        private static readonly Regex VideoIdRx = new(@"^[A-Za-z0-9_-]{6,20}$", RegexOptions.Compiled);
        private static readonly Regex ApiKeyRx = new(@"(?i)(api[_-]?key|apikey|token|secret)=[^&\s""']+", RegexOptions.Compiled);

        public static bool IsValidSymbol(string? s) => !string.IsNullOrEmpty(s) && SymbolRx.IsMatch(s);
        public static bool IsValidVideoId(string? s) => !string.IsNullOrEmpty(s) && VideoIdRx.IsMatch(s);
        public static string ScrubSecrets(string? s) => string.IsNullOrEmpty(s) ? string.Empty : ApiKeyRx.Replace(s, "$1=***");

        public static bool IsPrivateAddress(IPAddress ip)
        {
            if (IPAddress.IsLoopback(ip)) return true;
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            if (ip.AddressFamily == AddressFamily.InterNetworkV6)
                return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.Equals(IPAddress.IPv6Any) ||
                       (ip.GetAddressBytes()[0] & 0xFE) == 0xFC;
            var b = ip.GetAddressBytes();
            return b[0] == 10 || b[0] == 0 || b[0] == 127 ||
                   (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                   (b[0] == 192 && b[1] == 168) ||
                   (b[0] == 169 && b[1] == 254) ||
                   (b[0] == 100 && b[1] >= 64 && b[1] <= 127);
        }

        /// <summary>http/https only; rejects localhost, private IP literals and hosts resolving to private IPs.</summary>
        public static async Task<bool> IsSafePublicHttpUrlAsync(string? url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;
            var host = uri.DnsSafeHost;
            if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
                return false;
            if (IPAddress.TryParse(host, out var lit)) return !IsPrivateAddress(lit);
            try
            {
                var addrs = await Dns.GetHostAddressesAsync(host);
                if (addrs.Length == 0) return false;
                foreach (var a in addrs) if (IsPrivateAddress(a)) return false;
                return true;
            }
            catch { return false; }
        }

        public static async Task<(int ExitCode, string Stdout, string Stderr)> RunAsync(
            string fileName, IEnumerable<string> args, TimeSpan? timeout = null, string? stdin = null,
            string? workingDirectory = null, CancellationToken ct = default)
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = stdin != null,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            if (workingDirectory != null) psi.WorkingDirectory = workingDirectory;
            foreach (var a in args) psi.ArgumentList.Add(a);

            using var process = new Process { StartInfo = psi };
            process.Start();
            var outTask = process.StandardOutput.ReadToEndAsync();
            var errTask = process.StandardError.ReadToEndAsync();
            if (stdin != null)
            {
                await process.StandardInput.WriteAsync(stdin);
                process.StandardInput.Close();
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout ?? TimeSpan.FromMinutes(2));
            try
            {
                await process.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                if (ct.IsCancellationRequested) throw;
                throw new TimeoutException($"Process '{fileName}' timed out");
            }
            return (process.ExitCode, await outTask, await errTask);
        }
    }
}
