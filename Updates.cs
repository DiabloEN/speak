using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using Microsoft.Win32;

namespace Govori
{
    internal sealed class UpdateSession
    {
        public string Source { get; set; }
        public string Language { get; set; }
        public string Model { get; set; }
        public string LocalModel { get; set; }
        public bool Api { get; set; }
        public bool Maximized { get; set; }
    }

    internal static class Updates
    {
        private const string Repository = "DiabloEN/speak";
        private const string AssetName = "Govori.exe";
        private const string InstallerName = "Govori-Setup.exe";
        private const string WorkerName = "Govori.Update.exe";
        private const string SessionName = "session.json";
        private const string ApplyFlag = "--govori-apply-update";
        private const string ResumeFlag = "--govori-resume-update";
        private const string InstallMutex = @"Local\Govori.InstallingUpdate";
        private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{505DF8D8-FC8C-4F50-B8C5-EC0B97A9E307}_is1";
        private static readonly string Executable = Assembly.GetExecutingAssembly().Location;
        private static readonly string Root = Path.Combine(Desktop.DefaultDataDirectory, "updates");
        private static readonly Regex HashFormat = new Regex(@"\A[0-9a-f]{64}\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal sealed class Package
        {
            internal Version Version;
            internal long Size;
            internal string Hash;
            internal Uri Url;
        }

        private sealed class Release
        {
            public string tag_name { get; set; }
            public bool draft { get; set; }
            public bool prerelease { get; set; }
            public Asset[] assets { get; set; }
        }

        private sealed class Asset
        {
            public string name { get; set; }
            public string state { get; set; }
            public string digest { get; set; }
            public string browser_download_url { get; set; }
            public long size { get; set; }
        }

        internal static bool IsInstalled()
        {
            try { return SamePath(Executable, InstalledExecutable()); }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            catch (System.Security.SecurityException) { return false; }
            catch (ArgumentException) { return false; }
        }

        private static string InstalledExecutable()
        {
            using (var key = Registry.CurrentUser.OpenSubKey(UninstallKey))
            {
                if (key == null) return null;
                string directory = key.GetValue("InstallLocation") as string;
                if (String.IsNullOrWhiteSpace(directory)) directory = key.GetValue("Inno Setup: App Path") as string;
                return String.IsNullOrWhiteSpace(directory) ? null : Path.GetFullPath(Path.Combine(directory, AssetName));
            }
        }

        internal static bool IsInstalling()
        {
            using (var mutex = new Mutex(false, InstallMutex))
            {
                if (!Acquire(mutex)) return true;
                mutex.ReleaseMutex();
                return false;
            }
        }

        private static bool Acquire(Mutex mutex)
        {
            try { return mutex.WaitOne(0); }
            catch (AbandonedMutexException) { return true; }
        }

        private static bool SamePath(string first, string second)
        { return String.Equals(first, second, StringComparison.OrdinalIgnoreCase); }

        private static bool TryVersion(string text, out Version version)
        {
            if (!Version.TryParse(text, out version) || version.Build < 0) return false;
            if (version.Revision < 0) version = new Version(version.Major, version.Minor, version.Build, 0);
            return true;
        }

        private static Version FileVersion(string file)
        {
            Version version;
            string text = FileVersionInfo.GetVersionInfo(file).FileVersion;
            if (text == null || !TryVersion(text.Trim(), out version))
                throw new InvalidDataException("Invalid file version.");
            return version;
        }

        private static HttpClient Client()
        {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            { Timeout = TimeSpan.FromSeconds(25) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Govori-Windows-Update");
            return client;
        }

        internal static async Task<Package> Check(CancellationToken cancellation)
        {
            using (var client = Client())
            {
                client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
                using (var response = await client.GetAsync("https://api.github.com/repos/" + Repository + "/releases?per_page=30",
                    cancellation).ConfigureAwait(false))
                {
                    response.EnsureSuccessStatusCode();
                    return ParseReleases(await response.Content.ReadAsStringAsync().ConfigureAwait(false), FileVersion(Executable));
                }
            }
        }

        internal static Package ParseReleases(string text, Version installed)
        {
            var releases = new JavaScriptSerializer().Deserialize<Release[]>(text);
            Package newest = null;
            foreach (var release in releases ?? new Release[0])
            {
                Version version;
                if (release == null || release.draft || release.prerelease || String.IsNullOrEmpty(release.tag_name) ||
                    release.tag_name[0] != 'v' || !TryVersion(release.tag_name.Substring(1), out version) || version <= installed ||
                    (newest != null && version <= newest.Version))
                    continue;
                var asset = (release.assets ?? new Asset[0]).FirstOrDefault(item => item != null && item.name == AssetName && item.state == "uploaded");
                if (asset == null) continue;
                string expectedUrl = "https://github.com/" + Repository + "/releases/download/" + release.tag_name + "/" + AssetName;
                if (asset.size <= 0 || asset.digest == null || !asset.digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ||
                    !HashFormat.IsMatch(asset.digest.Substring(7)) || asset.browser_download_url != expectedUrl)
                    throw new InvalidDataException("Invalid GitHub installer metadata.");
                newest = new Package { Version = version, Hash = asset.digest.Substring(7), Size = asset.size, Url = new Uri(expectedUrl) };
            }
            return newest;
        }

        internal static string CreateStagingDirectory()
        {
            string path = Path.Combine(Root, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return path;
        }

        internal static async Task Download(Package package, string directory, IProgress<int> progress, CancellationToken cancellation)
        {
            string path = Path.Combine(directory, InstallerName);
            using (var client = Client())
            using (var response = await DownloadResponse(client, package.Url, cancellation).ConfigureAwait(false))
            {
                if (response.Content.Headers.ContentLength.HasValue && response.Content.Headers.ContentLength.Value != package.Size)
                    throw new InvalidDataException("Installer response size does not match the release.");
                using (var source = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                {
                    byte[] buffer = new byte[65536];
                    long written = 0;
                    int reported = -1, count;
                    while ((count = await source.ReadAsync(buffer, 0, buffer.Length, cancellation).ConfigureAwait(false)) != 0)
                    {
                        written += count;
                        if (written > package.Size) throw new InvalidDataException("Installer exceeds the release size.");
                        await output.WriteAsync(buffer, 0, count, cancellation).ConfigureAwait(false);
                        int percent = (int)(written * 100.0 / package.Size);
                        if (percent == reported) continue;
                        if (progress != null) progress.Report(percent);
                        reported = percent;
                    }
                }
            }
            cancellation.ThrowIfCancellationRequested();
            VerifyInstaller(path, package);
        }

        private static async Task<HttpResponseMessage> DownloadResponse(HttpClient client, Uri url, CancellationToken cancellation)
        {
            for (int redirect = 0; redirect <= 4; redirect++)
            {
                if (url.Scheme != Uri.UriSchemeHttps || !url.IsDefaultPort || url.UserInfo.Length != 0 ||
                    (url.Host != "github.com" && url.Host != "release-assets.githubusercontent.com" &&
                    url.Host != "objects.githubusercontent.com"))
                    throw new InvalidDataException("Installer download did not remain on GitHub.");
                var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
                int status = (int)response.StatusCode;
                if (status < 300 || status >= 400)
                {
                    if (response.IsSuccessStatusCode) return response;
                    using (response) response.EnsureSuccessStatusCode();
                }
                using (response)
                {
                    if (response.Headers.Location == null) break;
                    url = new Uri(url, response.Headers.Location);
                }
            }
            throw new InvalidDataException("Invalid installer redirect.");
        }

        internal static void VerifyInstaller(string path, Package package)
        {
            using (var stream = File.OpenRead(path))
            using (var sha256 = SHA256.Create())
            {
                if (stream.Length != package.Size)
                    throw new InvalidDataException("Installer size does not match the release.");
                string digest = BitConverter.ToString(sha256.ComputeHash(stream)).Replace("-", "");
                if (!String.Equals(digest, package.Hash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Installer SHA-256 does not match the release.");
            }
            if (FileVersion(path) != package.Version)
                throw new InvalidDataException("Installer version does not match the release tag.");
        }

        internal static void StartInstaller(Package package, string directory, UpdateSession session)
        {
            if (!IsInstalled()) throw new InvalidOperationException("The installation path has changed.");
            File.WriteAllText(Path.Combine(directory, SessionName), new JavaScriptSerializer().Serialize(session));
            string worker = Path.Combine(directory, WorkerName);
            File.Copy(Executable, worker);
            using (var parent = Process.GetCurrentProcess())
            {
                string args = String.Format(CultureInfo.InvariantCulture, "{0} {1} {2} {3} {4}",
                    ApplyFlag, parent.Id, package.Version, package.Size, package.Hash);
                using (Process process = Process.Start(new ProcessStartInfo(worker, args)
                { UseShellExecute = false, WorkingDirectory = directory }))
                {
                    if (process == null) throw new InvalidOperationException("The update process did not start.");
                }
            }
        }

        internal static bool TryRunWorker(string[] args)
        {
            if (args.Length == 0 || args[0] != ApplyFlag) return false;
            UiLanguage.Load(Path.Combine(Desktop.DefaultDataDirectory, "ui-language.txt"));
            string directory = Path.GetDirectoryName(Executable);
            string token = Path.GetFileName(directory);
            string restart = null;
            try
            {
                Guid id;
                int parent;
                long size;
                Version version;
                if (args.Length != 5 || !Guid.TryParseExact(token, "N", out id) ||
                    !SamePath(directory, Path.Combine(Root, token)) || Path.GetFileName(Executable) != WorkerName ||
                    !Int32.TryParse(args[1], out parent) || parent <= 0 || !TryVersion(args[2], out version) ||
                    !Int64.TryParse(args[3], out size) || size <= 0 || !HashFormat.IsMatch(args[4]))
                    throw new InvalidDataException("Invalid update handoff.");
                string installed = InstalledExecutable();
                if (!File.Exists(installed)) throw new FileNotFoundException("The installed application was not found.");

                using (var mutex = new Mutex(false, InstallMutex))
                {
                    if (!Acquire(mutex)) throw new InvalidOperationException("Another update is in progress.");
                    try
                    {
                        WaitForParent(parent, installed);
                        restart = installed;
                        if (FileVersion(installed) < version)
                            Apply(installed, directory, new Package { Version = version, Size = size, Hash = args[4] });
                    }
                    finally { mutex.ReleaseMutex(); }
                }
            }
            catch (Exception error)
            {
                var failure = new Diagnostic("UPDATE-INSTALL", "Не удалось установить обновление. Проверьте доступ к папке программы и повторите попытку.", Diagnostic.Details(error));
                MessageBox.Show(Diagnostic.Display(failure.Message), UiLanguage.AppName, MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                if (SamePath(directory, Path.Combine(Root, token)) && Path.GetFileName(Executable) == WorkerName)
                    DeleteFile(Path.Combine(directory, InstallerName));
            }
            if (File.Exists(restart))
            {
                try
                {
                    using (var process = Process.Start(new ProcessStartInfo(restart, ResumeFlag + " " + token)
                    { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(restart) })) { }
                }
                catch (Exception error)
                {
                    var failure = new Diagnostic("UPDATE-RESTART", "Запустите ГОВОРИ! из меню «Пуск». Автоматический запуск не удался.", Diagnostic.Details(error));
                    MessageBox.Show(Diagnostic.Display(failure.Message), UiLanguage.AppName, MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
            return true;
        }

        private static void WaitForParent(int id, string expectedExecutable)
        {
            Process parent;
            try { parent = Process.GetProcessById(id); }
            catch (ArgumentException) { return; }

            using (parent)
            {
                if (parent.HasExited) return;
                try
                {
                    if (!SamePath(parent.MainModule.FileName, expectedExecutable)) return;
                }
                catch (InvalidOperationException) { if (parent.HasExited) return; throw; }
                catch (System.ComponentModel.Win32Exception) { if (parent.HasExited) return; throw; }
                if (!parent.WaitForExit(30000)) throw new TimeoutException("The application did not exit before installation.");
            }
        }

        private static void Apply(string installed, string directory, Package package)
        {
            string installer = Path.Combine(directory, InstallerName);
            VerifyInstaller(installer, package);
            string args = "/SP- /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /RESTARTEXITCODE=3010 /NOCLOSEAPPLICATIONS /NORESTARTAPPLICATIONS /DIR=\"" +
                Path.GetDirectoryName(installed) + "\"";
            using (Process process = Process.Start(new ProcessStartInfo(installer, args)
            { UseShellExecute = false, WorkingDirectory = directory }))
            {
                if (process == null) throw new InvalidOperationException("The installer did not start.");
                process.WaitForExit();
                if (process.ExitCode != 0)
                    throw new InvalidOperationException("Inno Setup exit code: " + process.ExitCode.ToString(CultureInfo.InvariantCulture));
            }
            if (FileVersion(installed) != package.Version)
                throw new InvalidDataException("The installed executable does not have the expected version.");
        }

        internal static UpdateSession ReadSession(ref string[] files)
        {
            if (files.Length != 2 || files[0] != ResumeFlag) return null;
            string token = files[1];
            files = new string[0];
            Guid id;
            if (!Guid.TryParseExact(token, "N", out id)) return null;
            string directory = Path.Combine(Root, token);
            try { return new JavaScriptSerializer().Deserialize<UpdateSession>(File.ReadAllText(Path.Combine(directory, SessionName))); }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (ArgumentException) { return null; }
            catch (InvalidOperationException) { return null; }
            finally { Cleanup(directory); }
        }

        internal static void Cleanup(string directory)
        {
            if (directory == null) return;
            DeleteFile(Path.Combine(directory, InstallerName));
            DeleteFile(Path.Combine(directory, SessionName));
            DeleteFile(Path.Combine(directory, WorkerName));
            try { Directory.Delete(directory); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        internal static void ClearOldDownloads()
        {
            try
            {
                if (!Directory.Exists(Root)) return;
                foreach (string directory in Directory.EnumerateDirectories(Root))
                {
                    Guid token;
                    if (Guid.TryParseExact(Path.GetFileName(directory), "N", out token) &&
                        Directory.GetLastWriteTimeUtc(directory) < DateTime.UtcNow.AddDays(-1) &&
                        (File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0)
                        Cleanup(directory);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static void DeleteFile(string path)
        {
            try { File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
