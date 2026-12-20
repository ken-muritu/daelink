using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Daelink
{
    sealed class UpdateException : Exception
    {
        public UpdateException(string message) : base(message) { }
    }

    [DataContract]
    sealed class ReleaseAsset
    {
        [DataMember(Name = "name")] public string Name { get; set; }
        [DataMember(Name = "browser_download_url")] public string Url { get; set; }
        [DataMember(Name = "digest")] public string Digest { get; set; }
    }

    [DataContract]
    sealed class Release
    {
        [DataMember(Name = "tag_name")] public string Tag { get; set; }
        [DataMember(Name = "assets")] public List<ReleaseAsset> Assets { get; set; }

        public string Version => Tag.TrimStart('v');

        /// <summary>The named file, only if it comes from this project's releases and has a checksum.</summary>
        public ReleaseAsset Find(string name) => Assets?.FirstOrDefault(a => a.Name == name
            && a.Url != null && a.Url.StartsWith(Updater.Downloads, StringComparison.Ordinal)
            && a.Digest != null && a.Digest.StartsWith("sha256:", StringComparison.Ordinal));

        public bool Has(string name) => Find(name) != null;
    }

    /// <summary>
    /// Finds newer releases on GitHub and installs them: this PC app, and the companion app on the phone.
    /// The only request made is for this project's public "latest release"; nothing about you is sent.
    /// </summary>
    static class Updater
    {
        const string Repo = "ken-muritu/daelink";
        const string Api = "https://api.github.com/repos/" + Repo + "/releases/latest";
        public const string Downloads = "https://github.com/" + Repo + "/releases/download/";
        public const string WindowsAsset = "Daelink-win64.zip";
        public const string ApkAsset = "Daelink-companion.apk";
        const string Package = "tech.daelus.daelink";

        public static string Current => typeof(Updater).Assembly.GetName().Version.ToString(3);

        public static bool Newer(string a, string b) =>
            System.Version.TryParse((a ?? "").TrimStart('v'), out var x)
            && System.Version.TryParse((b ?? "").TrimStart('v'), out var y) && x > y;

        static WebClient Client()
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var c = new WebClient();
            c.Headers[HttpRequestHeader.UserAgent] = "Daelink/" + Current;
            return c;
        }

        /// <summary>The newest release, or null when it cannot be asked (offline, GitHub busy).</summary>
        public static Release Latest()
        {
            try
            {
                using (var c = Client())
                using (var s = new MemoryStream(c.DownloadData(Api)))
                {
                    var r = (Release)new DataContractJsonSerializer(typeof(Release)).ReadObject(s);
                    return r?.Tag == null ? null : r;
                }
            }
            catch (Exception ex) when (ex is WebException || ex is SerializationException) { return null; }
        }

        static string Download(Release release, string name, string folder)
        {
            var asset = release.Find(name)
                ?? throw new UpdateException("This release has no " + name + " yet. Try again in a few minutes.");
            var path = Path.Combine(folder, name);
            try { using (var c = Client()) c.DownloadFile(asset.Url, path); }
            catch (WebException ex) { throw new UpdateException("The download failed: " + ex.Message); }
            string actual;
            using (var f = File.OpenRead(path))
            using (var sha = SHA256.Create())
                actual = BitConverter.ToString(sha.ComputeHash(f)).Replace("-", "");
            if (!string.Equals(actual, asset.Digest.Substring(7), StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(path);
                throw new UpdateException("The download did not match its checksum, so it was not installed. Try again.");
            }
            return path;
        }

        static string WorkFolder()
        {
            var dir = Path.Combine(Path.GetTempPath(), "daelink-update-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        // Waits for Daelink to exit, keeps a copy of the old files, copies the new ones over them, and starts it again.
        const string Swap = @"
param([int]$old, [string]$new, [string]$app, [string]$work)
Wait-Process -Id $old -Timeout 60 -ErrorAction SilentlyContinue
Get-Process adb, scrcpy -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($app) } | Stop-Process -Force
# Screen sharing and open screens run from the same file, which cannot be replaced while they do.
$exe = Join-Path $app 'Daelink.exe'
$others = @(Get-CimInstance Win32_Process -Filter ""Name='Daelink.exe'"" | Where-Object { $_.ExecutablePath -eq $exe })
$shared = [bool]($others | Where-Object { $_.CommandLine -match '--share\s*$' })
$keys = $others | ForEach-Object { if ($_.CommandLine -match '--keys .+$') { $Matches[0] } } | Select-Object -First 1
$others | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
Start-Sleep -Seconds 1
$backup = Join-Path $work 'previous'
Copy-Item -LiteralPath $app -Destination $backup -Recurse -Force
try {
    Get-ChildItem -LiteralPath $new -Force | Copy-Item -Destination $app -Recurse -Force -ErrorAction Stop
} catch {
    Get-ChildItem -LiteralPath $backup -Force | Copy-Item -Destination $app -Recurse -Force -ErrorAction SilentlyContinue
    Add-Type -AssemblyName System.Windows.Forms
    [System.Windows.Forms.MessageBox]::Show(""The update could not be installed, so the old version was kept.`n$_"", 'Daelink') | Out-Null
}
if ($shared) { Start-Process -FilePath $exe -ArgumentList '--share' }
if ($keys) { Start-Process -FilePath $exe -ArgumentList $keys }
Start-Process -FilePath $exe
";

        /// <summary>Downloads and unpacks the new version and hands over to a script. The caller must quit straight after.</summary>
        public static void InstallPc(Release release)
        {
            var app = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
            try
            {
                var probe = Path.Combine(app, ".daelink-write-test");
                File.WriteAllText(probe, "");
                File.Delete(probe);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException)
            {
                throw new UpdateException("Daelink cannot write to its own folder. Download the new version from the website.");
            }
            try
            {
                var work = WorkFolder();
                var zip = Download(release, WindowsAsset, work);
                var unpacked = Path.Combine(work, "new");
                ZipFile.ExtractToDirectory(zip, unpacked);
                if (!File.Exists(Path.Combine(unpacked, "Daelink.exe")))
                    throw new UpdateException("The download is not a Daelink package, so nothing was changed.");
                var script = Path.Combine(work, "swap.ps1");
                File.WriteAllText(script, Swap);
                Process.Start(new ProcessStartInfo("powershell.exe",
                    "-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File \"" + script + "\" "
                    + Process.GetCurrentProcess().Id + " \"" + unpacked + "\" \"" + app + "\" \"" + work + "\"")
                { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = work });
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is System.ComponentModel.Win32Exception)
            {
                throw new UpdateException("The update could not be installed: " + ex.Message);
            }
        }

        /// <summary>The companion app's version on that phone, or null when it is not installed.</summary>
        public static string PhoneVersion(string serial)
        {
            var m = Regex.Match(Adb.Run("-s", serial, "shell", "dumpsys package " + Package), @"versionName=([\d.]+)");
            return m.Success ? m.Groups[1].Value : null;
        }

        /// <summary>Installs the release's companion app over the one on the phone, keeping its settings.</summary>
        public static void UpdatePhone(string serial, Release release)
        {
            var work = WorkFolder();
            try
            {
                var apk = Download(release, ApkAsset, work);
                var output = Adb.RunWait(180000, "-s", serial, "install", "-r", apk);
                if (!output.Contains("Success"))
                {
                    var reason = output.Trim().Split('\n').Last().Trim();
                    throw new UpdateException("The phone did not accept the update: "
                        + (reason == "" ? "no answer from the phone" : reason));
                }
            }
            finally
            {
                try { Directory.Delete(work, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }
}
