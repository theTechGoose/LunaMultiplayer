using LmpCommon;
using LmpCommon.ModFile.Structure;
using LmpCommon.Modpack;
using LmpCommon.Xml;
using Server.Context;
using Server.Log;
using Server.Settings.Structures;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Server.System
{
    /// <summary>
    /// Content addressed store of mod files that the server distributes to clients.
    /// Files live in ModStore/Files named by their sha256 and the manifest maps them back
    /// to GameData relative paths. The store also regenerates LMPModControl.xml so that
    /// every stored dll becomes a mandatory plugin with a pinned sha
    /// </summary>
    public static class ModStoreSystem
    {
        private static readonly object StoreLock = new object();

        public static string ModStoreDirectory => Path.Combine(ServerContext.DataDirectory, "ModStore");
        public static string ModStoreFilesDirectory => Path.Combine(ModStoreDirectory, "Files");
        public static string ManifestPath => Path.Combine(ModStoreDirectory, "Manifest.xml");

        /// <summary>Extensions that are never accepted into the store</summary>
        private static readonly string[] ForbiddenExtensions = { ".exe", ".bat", ".cmd", ".ps1", ".sh", ".msi", ".com", ".scr", ".vbs", ".js" };

        /// <summary>GameData folders that clients must never have overwritten by a sync</summary>
        private static readonly string[] ProtectedRoots = { "squad", "squadexpansion", "lunamultiplayer", "000_harmony" };

        public static ModpackManifest Manifest { get; private set; } = new ModpackManifest();

        public static void LoadModStore()
        {
            lock (StoreLock)
            {
                Directory.CreateDirectory(ModStoreDirectory);
                Directory.CreateDirectory(ModStoreFilesDirectory);

                if (File.Exists(ManifestPath))
                {
                    try
                    {
                        Manifest = LunaXmlSerializer.ReadXmlFromPath<ModpackManifest>(ManifestPath);
                        Manifest.Files = Manifest.Files?.Where(f => File.Exists(GetStorePath(f.Sha))).ToList() ?? new List<ModpackFile>();
                    }
                    catch (Exception e)
                    {
                        LunaLog.Error($"Could not read mod store manifest, starting empty. Details: {e.Message}");
                        Manifest = new ModpackManifest();
                    }
                }

                LunaLog.Normal($"Mod store loaded. {Manifest.Files.Count} file/s available for distribution");
            }
        }

        /// <summary>
        /// Validates and normalizes a GameData relative path. Returns null if the path is not acceptable
        /// </summary>
        public static string SanitizeRelativePath(string relativePath)
        {
            if (string.IsNullOrWhiteSpace(relativePath)) return null;

            var normalized = relativePath.Replace('\\', '/');
            //Reject anything absolute BEFORE trimming so that "/etc/passwd" or "C:/x" are refused
            //outright instead of being silently reinterpreted as a GameData relative path
            if (normalized.StartsWith("/") || normalized.Contains("..") || normalized.Contains(":") || Path.IsPathRooted(normalized))
                return null;

            if (normalized.Length == 0)
                return null;

            var extension = Path.GetExtension(normalized).ToLowerInvariant();
            if (ForbiddenExtensions.Contains(extension))
                return null;

            var root = normalized.Split('/')[0].ToLowerInvariant();
            if (ProtectedRoots.Contains(root))
                return null;

            return normalized;
        }

        /// <summary>
        /// Adds or replaces a file in the store. Returns the manifest entry or null if rejected.
        /// modName tags the file so it can be enabled/disabled as part of a catalog mod (empty = loose)
        /// </summary>
        public static ModpackFile AddFile(string relativePath, byte[] data, string modName = "")
        {
            var sanitizedPath = SanitizeRelativePath(relativePath);
            if (sanitizedPath == null || data == null || data.Length == 0)
                return null;

            lock (StoreLock)
            {
                var sha = Common.CalculateSha256Hash(data);
                var storePath = GetStorePath(sha);
                if (!File.Exists(storePath))
                    File.WriteAllBytes(storePath, data);

                var existing = Manifest.Files.FirstOrDefault(f => string.Equals(f.FilePath, sanitizedPath, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                {
                    var oldSha = existing.Sha;
                    existing.Sha = sha;
                    existing.Size = data.Length;
                    existing.FilePath = sanitizedPath;
                    if (!string.IsNullOrEmpty(modName)) existing.Mod = modName;
                    RemoveOrphanedStoreFile(oldSha);
                }
                else
                {
                    Manifest.Files.Add(new ModpackFile { FilePath = sanitizedPath, Sha = sha, Size = data.Length, Mod = modName ?? "" });
                }

                SaveManifest();
                return Manifest.Files.First(f => string.Equals(f.FilePath, sanitizedPath, StringComparison.OrdinalIgnoreCase));
            }
        }

        /// <summary>
        /// Creates the catalog entry for a mod if it doesn't exist yet (default disabled)
        /// </summary>
        public static void EnsureCatalogEntry(string name, string description = "")
        {
            if (string.IsNullOrWhiteSpace(name)) return;
            lock (StoreLock)
            {
                var entry = Manifest.Catalog.FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
                if (entry == null)
                {
                    Manifest.Catalog.Add(new ModpackCatalogEntry { Name = name, Enabled = false, Description = description ?? "" });
                }
                else if (!string.IsNullOrEmpty(description))
                {
                    entry.Description = description;
                }
                SaveManifest();
            }
        }

        /// <summary>
        /// Enables or disables a catalog mod and regenerates the mod control so the change takes effect
        /// </summary>
        public static bool SetModEnabled(string name, bool enabled)
        {
            lock (StoreLock)
            {
                var entry = Manifest.Catalog.FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
                if (entry == null) return false;

                entry.Enabled = enabled;
                SaveManifest();
            }

            RegenerateModControl();
            return true;
        }

        /// <summary>
        /// Removes a catalog mod and every file tagged with it
        /// </summary>
        public static bool RemoveMod(string name)
        {
            lock (StoreLock)
            {
                var entry = Manifest.Catalog.FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
                if (entry == null) return false;

                var files = Manifest.Files.Where(f => string.Equals(f.Mod, name, StringComparison.OrdinalIgnoreCase)).ToList();
                foreach (var file in files)
                {
                    Manifest.Files.Remove(file);
                    RemoveOrphanedStoreFile(file.Sha);
                }
                Manifest.Catalog.Remove(entry);
                SaveManifest();
            }

            RegenerateModControl();
            return true;
        }

        /// <summary>
        /// A file is distributed to clients when it is loose (no mod) or belongs to an enabled catalog mod
        /// </summary>
        private static bool IsFileDistributed(ModpackFile file)
        {
            if (string.IsNullOrEmpty(file.Mod)) return true;
            var entry = Manifest.Catalog.FirstOrDefault(m => string.Equals(m.Name, file.Mod, StringComparison.OrdinalIgnoreCase));
            return entry != null && entry.Enabled;
        }

        public static bool RemoveFile(string relativePath)
        {
            lock (StoreLock)
            {
                var existing = Manifest.Files.FirstOrDefault(f => string.Equals(f.FilePath, relativePath, StringComparison.OrdinalIgnoreCase));
                if (existing == null) return false;

                Manifest.Files.Remove(existing);
                RemoveOrphanedStoreFile(existing.Sha);
                SaveManifest();
                return true;
            }
        }

        /// <summary>
        /// Returns the bytes of a stored file by its sha or null if it doesn't exist
        /// </summary>
        public static byte[] GetFileBySha(string sha)
        {
            if (string.IsNullOrEmpty(sha) || sha.Contains("/") || sha.Contains("\\") || sha.Contains("..")) return null;

            lock (StoreLock)
            {
                if (Manifest.Files.All(f => !string.Equals(f.Sha, sha, StringComparison.OrdinalIgnoreCase)))
                    return null;

                var storePath = GetStorePath(sha);
                return File.Exists(storePath) ? File.ReadAllBytes(storePath) : null;
            }
        }

        /// <summary>
        /// Rewrites LMPModControl.xml so every dll in the store is a mandatory plugin with a pinned sha
        /// and reloads it so future handshakes use the new file
        /// </summary>
        public static void RegenerateModControl()
        {
            lock (StoreLock)
            {
                var modControl = ModFileSystem.ModControl ?? new ModControlStructure();

                modControl.MandatoryPlugins = Manifest.Files
                    .Where(IsFileDistributed)
                    .Where(f => Path.GetExtension(f.FilePath).Equals(".dll", StringComparison.OrdinalIgnoreCase))
                    .Select(f => new DllFile
                    {
                        FilePath = f.FilePath.ToLowerInvariant(),
                        Sha = f.Sha,
                        Text = Path.GetFileNameWithoutExtension(f.FilePath),
                        Link = string.Empty
                    })
                    .ToList();

                modControl.ModpackPort = WebsiteSettings.SettingsStore.EnableWebsite ? WebsiteSettings.SettingsStore.Port : 0;

                LunaXmlSerializer.WriteToXmlFile(modControl, ServerContext.ModFilePath);
                ModFileSystem.LoadModFile();

                LunaLog.Normal($"Mod control file regenerated. {modControl.MandatoryPlugins.Count} mandatory dll/s from enabled mods");
            }
        }

        /// <summary>
        /// The manifest served to clients: only the files that are actually distributed (loose or from
        /// an enabled mod). A disabled mod's files must not appear or clients would try to install them
        /// </summary>
        public static string GetManifestXml()
        {
            lock (StoreLock)
            {
                var distributed = new ModpackManifest
                {
                    Files = Manifest.Files.Where(IsFileDistributed).ToList(),
                    Catalog = Manifest.Catalog
                };
                return LunaXmlSerializer.SerializeToXml(distributed);
            }
        }

        /// <summary>
        /// Full admin view: every catalog mod with its enabled state and file/byte counts
        /// </summary>
        public static List<(string Name, bool Enabled, string Description, int FileCount, long TotalBytes)> GetCatalogSummary()
        {
            lock (StoreLock)
            {
                return Manifest.Catalog
                    .OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(m =>
                    {
                        var files = Manifest.Files.Where(f => string.Equals(f.Mod, m.Name, StringComparison.OrdinalIgnoreCase)).ToList();
                        return (m.Name, m.Enabled, m.Description, files.Count, files.Sum(f => f.Size));
                    })
                    .ToList();
            }
        }

        private static string GetStorePath(string sha) => Path.Combine(ModStoreFilesDirectory, sha);

        private static void SaveManifest()
        {
            LunaXmlSerializer.WriteToXmlFile(Manifest, ManifestPath);
        }

        private static void RemoveOrphanedStoreFile(string sha)
        {
            if (string.IsNullOrEmpty(sha)) return;
            if (Manifest.Files.Any(f => string.Equals(f.Sha, sha, StringComparison.OrdinalIgnoreCase))) return;

            try
            {
                var path = GetStorePath(sha);
                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception e)
            {
                LunaLog.Warning($"Could not delete orphaned store file {sha}: {e.Message}");
            }
        }
    }
}
