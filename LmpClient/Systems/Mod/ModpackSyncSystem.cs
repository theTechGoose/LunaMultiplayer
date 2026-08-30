using LmpClient.Network;
using LmpClient.Utilities;
using LmpCommon;
using LmpCommon.Modpack;
using LmpCommon.Xml;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace LmpClient.Systems.Mod
{
    public enum ModpackSyncState
    {
        Idle,
        CheckingManifest,
        Downloading,
        Installing,
        Done,
        Failed
    }

    /// <summary>
    /// Downloads mod files from the server mod store over http and installs them into GameData.
    /// Files are downloaded to a staging folder outside GameData, verified against the sha in the
    /// manifest and only then moved into place. A KSP restart is required afterwards as the new
    /// dlls can only be loaded during startup
    /// </summary>
    public static class ModpackSyncSystem
    {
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
                if (State == ModpackSyncState.CheckingManifest || State == ModpackSyncState.Downloading || State == ModpackSyncState.Installing)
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

                if (manifest?.Files == null || manifest.Files.Count == 0)
                {
                    Fail("The server mod store is empty.");
                    return;
                }

                var gameDataPath = CommonUtil.CombinePaths(MainSystem.KspPath, "GameData");
                var toDownload = new List<ModpackFile>();

                foreach (var file in manifest.Files)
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

                if (toDownload.Count == 0)
                {
                    State = ModpackSyncState.Done;
                    StatusText = "All mod files already match the server.";
                    return;
                }

                var stagingPath = CommonUtil.CombinePaths(MainSystem.KspPath, "LMPModpackStaging");
                Directory.CreateDirectory(stagingPath);

                State = ModpackSyncState.Downloading;
                FilesTotal = toDownload.Count;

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
                            return;
                        }

                        staged.Add(new KeyValuePair<ModpackFile, string>(file, stagedFile));
                        FilesDone++;
                    }
                }

                State = ModpackSyncState.Installing;
                StatusText = "Installing files into GameData...";

                foreach (var pair in staged)
                {
                    var safeRelative = SanitizeRelativePath(pair.Key.FilePath);
                    var destination = Path.Combine(gameDataPath, safeRelative.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(destination));
                    File.Copy(pair.Value, destination, true);
                }

                TryDeleteDirectory(stagingPath);

                State = ModpackSyncState.Done;
                StatusText = $"Installed {staged.Count} file/s. RESTART KSP and reconnect to finish.";
                LunaLog.Log($"[LMP]: Modpack sync installed {staged.Count} file/s from the server. Restart required.");
            }
            catch (Exception e)
            {
                Fail($"Sync failed: {e.Message}");
                LunaLog.LogError($"[LMP]: Modpack sync error: {e}");
            }
        }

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
    }
}
