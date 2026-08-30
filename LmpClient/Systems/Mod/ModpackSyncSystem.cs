using LmpClient.Network;
using LmpClient.Utilities;
using LmpCommon;
using LmpCommon.Modpack;
using LmpCommon.Xml;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace LmpClient.Systems.Mod
{
    public enum ModpackSyncState
    {
        Idle,
        CheckingManifest,
        PreparingCkan,
        RunningCkan,
        Downloading,
        Installing,
        Done,
        Failed
    }

    /// <summary>
    /// Installs the mods the server requires, without the server shipping the mod bytes:
    /// - Catalog mods that carry CKAN identifiers are installed by running ckan.exe against THIS
    ///   game instance, so the files come from each mod's official download source. Versions are
    ///   pinned by the server so both players end up with identical files.
    /// - Catalog mods without CKAN identifiers (e.g. paid or unindexed mods the host staged
    ///   manually) are downloaded from the server's mod store over http, sha-verified in a staging
    ///   folder and then installed into GameData.
    /// A KSP restart is required afterwards as new dlls only load during startup
    /// </summary>
    public static class ModpackSyncSystem
    {
        private const string CkanDownloadUrl = "https://github.com/KSP-CKAN/CKAN/releases/latest/download/ckan.exe";

        public static volatile ModpackSyncState State = ModpackSyncState.Idle;
        public static volatile string StatusText = string.Empty;
        public static volatile int FilesDone;
        public static volatile int FilesTotal;

        private static readonly object SyncLock = new object();

        /// <summary>
        /// True when the server offers a mod store and we know the address to reach it
        /// </summary>
        public static bool SyncAvailable()
        {
            return ModSystem.Singleton.ModControlData != null &&
                   ModSystem.Singleton.ModControlData.ModpackPort > 0 &&
                   NetworkConnection.LastConnectedEndpoint != null;
        }

        public static void StartSync()
        {
            lock (SyncLock)
            {
                if (State != ModpackSyncState.Idle && State != ModpackSyncState.Done && State != ModpackSyncState.Failed)
                    return;

                State = ModpackSyncState.CheckingManifest;
                StatusText = "Requesting manifest from server...";
                FilesDone = 0;
                FilesTotal = 0;

                new Thread(RunSync) { IsBackground = true, Name = "LMP-ModpackSync" }.Start();
            }
        }

        private static void RunSync()
        {
            try
            {
                var baseUrl = GetBaseUrl();
                if (baseUrl == null)
                {
                    Fail("Server address unknown. Connect to the server once first.");
                    return;
                }

                ModpackManifest manifest;
                using (var webClient = new WebClient())
                {
                    var manifestXml = webClient.DownloadString($"{baseUrl}/modpack/manifest");
                    manifest = LunaXmlSerializer.ReadXmlFromString<ModpackManifest>(manifestXml);
                }

                if (manifest == null || (manifest.Catalog == null || manifest.Catalog.Count == 0) && (manifest.Files == null || manifest.Files.Count == 0))
                {
                    Fail("The server mod store is empty.");
                    return;
                }

                var enabledCkanMods = (manifest.Catalog ?? new List<ModpackCatalogEntry>())
                    .Where(c => c.Enabled && !string.IsNullOrEmpty(c.CkanIdentifiers))
                    .ToList();

                var fileServedModNames = new HashSet<string>(
                    (manifest.Catalog ?? new List<ModpackCatalogEntry>())
                        .Where(c => c.Enabled && string.IsNullOrEmpty(c.CkanIdentifiers))
                        .Select(c => c.Name),
                    StringComparer.OrdinalIgnoreCase);

                var okCkan = true;
                if (enabledCkanMods.Count > 0)
                    okCkan = RunCkanInstall(enabledCkanMods);

                //Direct file distribution for the mods the host staged manually (not on CKAN).
                //A file's Mod tag can list several catalog mods separated by '|'
                var filesToSync = (manifest.Files ?? new List<ModpackFile>())
                    .Where(f => !string.IsNullOrEmpty(f.Mod) &&
                                f.Mod.Split('|').Any(m => fileServedModNames.Contains(m)))
                    .ToList();

                var okFiles = SyncServerFiles(baseUrl, filesToSync);

                if (okCkan && okFiles)
                {
                    State = ModpackSyncState.Done;
                    StatusText = "Mods installed. RESTART KSP and reconnect to finish.";
                    LunaLog.Log("[LMP]: Modpack sync finished. Restart required.");
                }
            }
            catch (Exception e)
            {
                Fail($"Sync failed: {e.Message}");
                LunaLog.LogError($"[LMP]: Modpack sync error: {e}");
            }
        }

        #region CKAN

        private static bool RunCkanInstall(List<ModpackCatalogEntry> mods)
        {
            State = ModpackSyncState.PreparingCkan;

            var ckanDir = CommonUtil.CombinePaths(MainSystem.KspPath, "LMPModpack");
            var ckanExe = Path.Combine(ckanDir, "ckan.exe");
            Directory.CreateDirectory(ckanDir);

            if (!File.Exists(ckanExe))
            {
                StatusText = "Downloading ckan.exe (one time, from the official CKAN GitHub)...";
                using (var webClient = new WebClient())
                {
                    webClient.Headers.Add("User-Agent", "LunaMultiplayer-ModpackSync");
                    webClient.DownloadFile(CkanDownloadUrl, ckanExe);
                }
            }

            //--gamedir points ckan straight at this KSP install, no instance registration needed
            var gameDir = MainSystem.KspPath.TrimEnd('\\', '/');

            StatusText = "Updating the CKAN registry...";
            if (RunCkan(ckanExe, $"update --gamedir \"{gameDir}\" --headless", out var updateOutput) != 0)
            {
                Fail($"ckan update failed: {LastLines(updateOutput)}");
                return false;
            }

            State = ModpackSyncState.RunningCkan;
            var tokens = string.Join(" ", mods.Select(m => m.CkanIdentifiers));
            StatusText = $"Installing {mods.Count} mod/s through CKAN (downloads come from each mod's official source)...";
            LunaLog.Log($"[LMP]: ckan install order: {tokens}");

            //Also drop a bat file so the install can be re-run with KSP closed if files are locked
            WriteFallbackBat(ckanExe, gameDir, tokens);

            var exitCode = RunCkan(ckanExe, $"install --gamedir \"{gameDir}\" --headless --no-recommends {tokens}", out var output,
                line => StatusText = Shorten(line));

            if (exitCode != 0)
            {
                Fail($"CKAN could not install (KSP may be locking files). Close KSP and run LMP-CkanSync.bat in your KSP folder. Details: {LastLines(output)}");
                return false;
            }

            return true;
        }

        private static int RunCkan(string ckanExe, string arguments, out string output, Action<string> onLine = null, bool ignoreErrors = false)
        {
            var sb = new StringBuilder();
            using (var process = new Process())
            {
                process.StartInfo = new ProcessStartInfo
                {
                    FileName = ckanExe,
                    Arguments = arguments,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                process.OutputDataReceived += (_, e) =>
                {
                    if (string.IsNullOrEmpty(e.Data)) return;
                    sb.AppendLine(e.Data);
                    onLine?.Invoke(e.Data);
                };
                process.ErrorDataReceived += (_, e) =>
                {
                    if (string.IsNullOrEmpty(e.Data)) return;
                    sb.AppendLine(e.Data);
                };

                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                process.WaitForExit();

                output = sb.ToString();
                if (!ignoreErrors && process.ExitCode != 0)
                    LunaLog.LogError($"[LMP]: ckan {arguments} exited {process.ExitCode}: {LastLines(output)}");

                return process.ExitCode;
            }
        }

        private static void WriteFallbackBat(string ckanExe, string gameDir, string tokens)
        {
            try
            {
                var bat = CommonUtil.CombinePaths(MainSystem.KspPath, "LMP-CkanSync.bat");
                File.WriteAllText(bat,
                    "@echo off\r\n" +
                    "echo Installing the mods required by the LMP server through CKAN...\r\n" +
                    $"\"{ckanExe}\" update --gamedir \"{gameDir}\" --headless\r\n" +
                    $"\"{ckanExe}\" install --gamedir \"{gameDir}\" --headless --no-recommends {tokens}\r\n" +
                    "pause\r\n");
            }
            catch (Exception e)
            {
                LunaLog.LogWarning($"[LMP]: Could not write LMP-CkanSync.bat: {e.Message}");
            }
        }

        #endregion

        #region Server file distribution (non-CKAN mods)

        private static bool SyncServerFiles(string baseUrl, List<ModpackFile> files)
        {
            if (files.Count == 0) return true;

            var gameDataPath = CommonUtil.CombinePaths(MainSystem.KspPath, "GameData");
            var toDownload = new List<ModpackFile>();

            foreach (var file in files)
            {
                var safeRelative = SanitizeRelativePath(file.FilePath);
                if (safeRelative == null)
                {
                    LunaLog.LogWarning($"[LMP]: Modpack sync ignored illegal path from server: {file.FilePath}");
                    continue;
                }

                var localPath = Path.Combine(gameDataPath, safeRelative.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(localPath) || Common.CalculateSha256FileHash(localPath) != file.Sha)
                    toDownload.Add(file);
            }

            if (toDownload.Count == 0) return true;

            var stagingPath = CommonUtil.CombinePaths(MainSystem.KspPath, "LMPModpackStaging");
            Directory.CreateDirectory(stagingPath);

            State = ModpackSyncState.Downloading;
            FilesTotal = toDownload.Count;
            FilesDone = 0;

            var staged = new List<KeyValuePair<ModpackFile, string>>();
            using (var webClient = new WebClient())
            {
                foreach (var file in toDownload)
                {
                    StatusText = $"Downloading {file.FilePath}";
                    var stagedFile = Path.Combine(stagingPath, file.Sha.Replace("-", string.Empty));
                    webClient.DownloadFile($"{baseUrl}/modpack/file/{Uri.EscapeDataString(file.Sha)}", stagedFile);

                    if (Common.CalculateSha256FileHash(stagedFile) != file.Sha)
                    {
                        Fail($"Hash mismatch on {file.FilePath}. Aborted, nothing was installed.");
                        TryDeleteDirectory(stagingPath);
                        return false;
                    }

                    staged.Add(new KeyValuePair<ModpackFile, string>(file, stagedFile));
                    FilesDone++;
                }
            }

            State = ModpackSyncState.Installing;
            StatusText = "Installing server-distributed files into GameData...";

            foreach (var pair in staged)
            {
                var safeRelative = SanitizeRelativePath(pair.Key.FilePath);
                var destination = Path.Combine(gameDataPath, safeRelative.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(destination));
                File.Copy(pair.Value, destination, true);
            }

            TryDeleteDirectory(stagingPath);
            return true;
        }

        #endregion

        #region Helpers

        private static string GetBaseUrl()
        {
            var endpoint = NetworkConnection.LastConnectedEndpoint;
            var modControl = ModSystem.Singleton.ModControlData;
            if (endpoint == null || modControl == null || modControl.ModpackPort <= 0)
                return null;

            var host = endpoint.Address.AddressFamily == AddressFamily.InterNetworkV6
                ? $"[{endpoint.Address}]"
                : endpoint.Address.ToString();

            return $"http://{host}:{modControl.ModpackPort}";
        }

        /// <summary>
        /// The manifest comes from the network so paths are validated again on this side.
        /// Rejects escapes and any write into the stock or LMP folders
        /// </summary>
        private static string SanitizeRelativePath(string relativePath)
        {
            if (string.IsNullOrEmpty(relativePath)) return null;

            var normalized = relativePath.Replace('\\', '/');
            //Reject absolute paths outright (mirror of the server side ModStoreSystem.SanitizeRelativePath)
            if (normalized.StartsWith("/") || normalized.Contains("..") || normalized.Contains(":"))
                return null;

            var root = normalized.Split('/')[0].ToLowerInvariant();
            if (root == "squad" || root == "squadexpansion" || root == "lunamultiplayer" || root == "000_harmony")
                return null;

            return normalized;
        }

        private static void Fail(string reason)
        {
            State = ModpackSyncState.Failed;
            StatusText = reason;
        }

        private static string Shorten(string line) => line.Length > 120 ? line.Substring(0, 120) : line;

        private static string LastLines(string output)
        {
            var lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            return string.Join(" | ", lines.Skip(Math.Max(0, lines.Length - 3)));
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path)) Directory.Delete(path, true);
            }
            catch (Exception)
            {
                //Staging leftovers are outside GameData so they are harmless
            }
        }

        #endregion
    }
}
