using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Netch.Utils;
using Netch.Controllers;
using Netch.Servers;
using Serilog;

namespace Netch.Services
{
    internal static class CoreUpdates
    {
        private static readonly Regex VersionPattern = new(@"\b\d+\.\d+\.\d+\b");
        internal record Update(string Executable, Version Version, Uri Download, string Sha256, Uri? Proxy);
        internal record Result(string Detail, Update? Pending)
        {
            public bool UpdateAvailable => Pending != null;
        }

        private static HttpClient CreateClient(TimeSpan timeout, Uri? proxy = null)
        {
            var handler = new HttpClientHandler();
            if (proxy != null)
                handler.Proxy = new WebProxy(proxy);
            var client = new HttpClient(handler) { Timeout = timeout };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Netch-Core-Updates/1.0");
            return client;
        }

        public static async Task<Result> CheckAsync(string repository, string executable)
        {
            var path = Path.Combine(Global.NetchDir, "bin", executable);
            var installed = File.Exists(path) ? await ReadVersionAsync(path) : null;
            var releaseUrl = $"https://github.com/{repository}/releases/latest";

            try
            {
                if (MainController.Socks5Server is Socks5LocalServer local)
                {
                    var proxy = new UriBuilder("socks5", local.Hostname, local.Port).Uri;
                    try { return await QueryAsync(repository, executable, installed, proxy); }
                    catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
                    {
                        Log.Debug(error, "Core update check through local proxy failed");
                    }
                }
                return await QueryAsync(repository, executable, installed, null);
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or System.Collections.Generic.KeyNotFoundException or InvalidOperationException)
            {
                Log.Warning(ex, "Failed to check {Executable} core update", executable);
                return new Result(Describe(executable, installed, null, "Update check failed", releaseUrl) + "\n" + ex.Message, null);
            }
        }

        private static async Task<Result> QueryAsync(string repository, string executable, Version? installed, Uri? proxy)
        {
            using var client = CreateClient(TimeSpan.FromSeconds(20), proxy);
            using var response = await client.GetAsync($"https://api.github.com/repos/{repository}/releases/latest").ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var release = JsonDocument.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
            return ParseRelease(repository, executable, installed, release.RootElement, proxy);
        }

        internal static Result ParseRelease(string repository, string executable, Version? installed, JsonElement release, Uri? proxy = null)
        {
            var tag = release.GetProperty("tag_name").GetString() ?? "";
            var latest = Version.TryParse(tag.TrimStart('v', 'V'), out var parsed) ? parsed : null;
            var releaseUrl = $"https://github.com/{repository}/releases/latest";
            if (latest == null)
                return new Result(Describe(executable, installed, tag, "Unable to compare versions", releaseUrl), null);
            if (installed != null && installed >= latest)
                return new Result(Describe(executable, installed, tag, "Up to date", releaseUrl), null);

            var fileName = executable == "xray.exe" ? "Xray-windows-64.zip" : $"sing-box-{latest}-windows-amd64.zip";
            var download = new Uri($"https://github.com/{repository}/releases/download/{tag}/{fileName}");
            foreach (var asset in release.GetProperty("assets").EnumerateArray())
            {
                if (asset.GetProperty("name").GetString() != fileName ||
                    asset.GetProperty("browser_download_url").GetString() != download.AbsoluteUri ||
                    !asset.TryGetProperty("digest", out var digest))
                    continue;

                var hash = digest.GetString();
                if (hash?.StartsWith("sha256:", StringComparison.Ordinal) == true &&
                    hash.Length == 71 && hash[7..].All(Uri.IsHexDigit))
                    return new Result(Describe(executable, installed, tag, "Update available", releaseUrl),
                        new Update(executable, latest, download, hash[7..], proxy));
            }

            return new Result(Describe(executable, installed, tag, "Verified core package unavailable", releaseUrl), null);
        }

        internal sealed class PreparedUpdate : IDisposable
        {
            private readonly string _directory;
            private readonly string _install;
            private bool _preserveBackup;

            internal PreparedUpdate(string directory, string install)
            {
                _directory = directory;
                _install = install;
            }

            internal void Install()
            {
                _preserveBackup = true;
                Updater.ApplyPackage(Path.Combine(_directory, "payload"), _install,
                    Path.Combine(_directory, "backup"), () => { });
                _preserveBackup = false;
            }

            public void Dispose()
            {
                if (_preserveBackup)
                    return;

                try { Directory.Delete(_directory, recursive: true); }
                catch (IOException ex) { Log.Warning(ex, "Core update cleanup failed"); }
                catch (UnauthorizedAccessException ex) { Log.Warning(ex, "Core update cleanup failed"); }
            }
        }

        internal static async Task<PreparedUpdate> PrepareAsync(Update[] updates, string? install = null)
        {
            install = Path.TrimEndingDirectorySeparator(install ?? Global.NetchDir);
            var directory = Path.Combine(install, ".netch-core-update-" + Guid.NewGuid().ToString("N"));
            var bin = Path.Combine(directory, "payload", "bin");
            Directory.CreateDirectory(bin);
            var prepared = new PreparedUpdate(directory, install);
            try
            {
                foreach (var update in updates)
                {
                    using var client = CreateClient(TimeSpan.FromMinutes(5), update.Proxy);
                    var archivePath = Path.Combine(directory, update.Executable + ".zip");
                    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
                    using (var response = await client.GetAsync(update.Download, HttpCompletionOption.ResponseHeadersRead, timeout.Token))
                    {
                        response.EnsureSuccessStatusCode();
                        await using var output = File.Create(archivePath);
                        await response.Content.CopyToAsync(output, timeout.Token);
                    }
                    await using (var input = File.OpenRead(archivePath))
                    {
                        var hash = Convert.ToHexString(await SHA256.HashDataAsync(input, timeout.Token));
                        if (!hash.Equals(update.Sha256, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("Core package SHA-256 mismatch.");
                    }
                    using (var archive = ZipFile.OpenRead(archivePath))
                        ExtractCore(archive, update.Executable, bin);

                    if (await ReadVersionAsync(Path.Combine(bin, update.Executable)) != update.Version)
                        throw new InvalidDataException("The downloaded core version did not match GitHub.");
                }

                return prepared;
            }
            catch
            {
                prepared.Dispose();
                throw;
            }
        }

        internal static void ExtractCore(ZipArchive archive, string executable, string bin)
        {
            var program = archive.Entries.SingleOrDefault(e => e.Name.Equals(executable, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidDataException("The core executable is missing from the archive.");
            program.ExtractToFile(Path.Combine(bin, executable));
            var license = archive.Entries.FirstOrDefault(e => e.Name is "LICENSE" or "LICENSE.txt");
            license?.ExtractToFile(Path.Combine(bin, executable + ".LICENSE.txt"));
        }

        private static string Describe(string executable, Version? installed, string? latest, string status, string url)
        {
            var unknown = i18N.Translate("Unknown");
            return i18N.TranslateFormat("{0} | Installed: {1} | Latest: {2} | {3}",
                executable, installed?.ToString() ?? unknown, latest ?? unknown, status) + "\n" + url;
        }

        private static Version? ParseVersion(string value)
        {
            var match = VersionPattern.Match(value);
            return Version.TryParse(match.Value, out var parsed) ? parsed : null;
        }

        private static async Task<Version?> ReadVersionAsync(string path)
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo(path, "version")
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true,
                    WorkingDirectory = Path.GetDirectoryName(path)!
                }
            };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                process.Start();
                var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
                var errors = process.StandardError.ReadToEndAsync(timeout.Token);
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                var lines = await Task.WhenAll(output, errors).ConfigureAwait(false);
                return process.ExitCode == 0 ? ParseVersion(string.Join("\n", lines)) : null;
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
                return null;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                return null;
            }
        }
    }
}
