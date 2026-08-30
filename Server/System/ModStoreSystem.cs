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
                        Manifest.Files = Manifest.Files ?? new List<ModpackFile>();
                    }
                    catch (Exception e)
                    {
                        LunaLog.Error($"Could not read mod store manifest, starting empty. Details: {e.Message}");
                        Manifest = new ModpackManifest();
                    }
                }

                //A manifest entry without local bytes is legal (slim store): the sha/size still feed
                //the mod control file, only downloads for that file would 404. CKAN-delivered mods
                //never get downloaded from here, so their bytes can be pruned to save disk space
                var withBytes = Manifest.Files.Count(f => File.Exists(GetStorePath(f.Sha)));
                LunaLog.Normal($"Mod store loaded. {Manifest.Files.Count} file/s known, {withBytes} with local bytes");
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
        /// Bulk import of local files (used by import tooling on the server machine). Same rules as
        /// AddFile but the manifest is saved once at the end instead of per file. Returns the number
        /// of imported files and the list of rejected paths
        /// </summary>
        public static (int Imported, List<string> Rejected) ImportLocalFiles(IEnumerable<(string RelativePath, string SourcePath, string Mod)> files)
        {
            var imported = 0;
            var rejected = new List<string>();

            lock (StoreLock)
            {
                foreach (var (relativePath, sourcePath, mod) in files)
                {
                    var sanitizedPath = SanitizeRelativePath(relativePath);
                    if (sanitizedPath == null || !File.Exists(sourcePath))
                    {
                        rejected.Add(relativePath);
                        continue;
                    }

                    var data = File.ReadAllBytes(sourcePath);
                    if (data.Length == 0)
                    {
                        rejected.Add(relativePath);
                        continue;
                    }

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
                        existing.Mod = mod ?? "";
                        RemoveOrphanedStoreFile(oldSha);
                    }
                    else
                    {
                        Manifest.Files.Add(new ModpackFile { FilePath = sanitizedPath, Sha = sha, Size = data.Length, Mod = mod ?? "" });
                    }

                    imported++;
                }

                SaveManifest();
            }

            return (imported, rejected);
        }

        /// <summary>
        /// Creates the catalog entry for a mod if it doesn't exist yet (default disabled).
        /// ckanIdentifiers (space separated "id=version" tokens) marks the mod as CKAN-installable:
        /// clients then run ckan for it instead of downloading the files from this server
        /// </summary>
        public static void EnsureCatalogEntry(string name, string description = "", string ckanIdentifiers = null, string removePaths = null)
        {
            if (string.IsNullOrWhiteSpace(name)) return;
            lock (StoreLock)
            {
                var entry = Manifest.Catalog.FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
                if (entry == null)
                {
                    entry = new ModpackCatalogEntry { Name = name, Enabled = false, Description = description ?? "" };
                    Manifest.Catalog.Add(entry);
                }
                else if (!string.IsNullOrEmpty(description))
                {
                    entry.Description = description;
                }

                if (ckanIdentifiers != null)
                    entry.CkanIdentifiers = ckanIdentifiers;

                if (removePaths != null)
                    entry.RemovePaths = removePaths;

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
        /// Enables or disables every catalog mod at once, then regenerates the mod control
        /// </summary>
        public static void SetAllModsEnabled(bool enabled)
        {
            lock (StoreLock)
            {
                foreach (var entry in Manifest.Catalog)
                    entry.Enabled = enabled;
                SaveManifest();
            }

            RegenerateModControl();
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

                //Files exclusively owned by this mod are removed; shared dependency files just
                //lose this mod from their tag list
                var files = Manifest.Files.Where(f => FileModNames(f).Contains(name, StringComparer.OrdinalIgnoreCase)).ToList();
                foreach (var file in files)
                {
                    var remaining = FileModNames(file).Where(m => !string.Equals(m, name, StringComparison.OrdinalIgnoreCase)).ToArray();
                    if (remaining.Length > 0)
                    {
                        file.Mod = string.Join("|", remaining);
                    }
                    else
                    {
                        Manifest.Files.Remove(file);
                        RemoveOrphanedStoreFile(file.Sha);
                    }
                }
                Manifest.Catalog.Remove(entry);
                SaveManifest();
            }

            RegenerateModControl();
            return true;
        }

        /// <summary>
        /// The catalog mods a file belongs to ('|' separated for shared dependencies)
        /// </summary>
        private static string[] FileModNames(ModpackFile file)
        {
            return string.IsNullOrEmpty(file.Mod)
                ? Array.Empty<string>()
                : file.Mod.Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries);
        }

        /// <summary>
        /// A file is distributed to clients when it is loose (no mod) or when ANY of the catalog
        /// mods it belongs to is enabled (shared dependencies serve several mods)
        /// </summary>
        private static bool IsFileDistributed(ModpackFile file)
        {
            var mods = FileModNames(file);
            if (mods.Length == 0) return true;

            return mods.Any(name =>
            {
                var entry = Manifest.Catalog.FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
                return entry != null && entry.Enabled;
            });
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
        /// Rewrites LMPModControl.xml so every dll in the store is a mandatory plugin with a pinned sha,
        /// extends the allowed parts/resources lists with everything the distributed cfg files define
        /// (or launches with modded parts would be blocked), and reloads it for future handshakes
        /// </summary>
        public static void RegenerateModControl()
        {
            lock (StoreLock)
            {
                var modControl = ModFileSystem.ModControl ?? new ModControlStructure();

                var distributedFiles = Manifest.Files.Where(IsFileDistributed).ToList();

                modControl.MandatoryPlugins = distributedFiles
                    .Where(f => Path.GetExtension(f.FilePath).Equals(".dll", StringComparison.OrdinalIgnoreCase))
                    .Select(f => new DllFile
                    {
                        FilePath = f.FilePath.ToLowerInvariant(),
                        Sha = f.Sha,
                        Text = Path.GetFileNameWithoutExtension(f.FilePath),
                        Link = string.Empty
                    })
                    .ToList();

                //Start from the stock lists and add everything the distributed mods define. Over-allowing
                //is harmless; under-allowing blocks vessels from launching with a "banned parts" dialog
                var defaults = new ModControlStructure();
                defaults.SetDefaultAllowedParts();
                defaults.SetDefaultAllowedResources();

                var parts = new HashSet<string>(defaults.AllowedParts, StringComparer.Ordinal);
                var resources = new HashSet<string>(defaults.AllowedResources, StringComparer.Ordinal);
                ParseCfgDefinitions(distributedFiles, parts, resources);

                modControl.AllowedParts = parts.ToList();
                modControl.AllowedResources = resources.ToList();

                modControl.ModpackPort = WebsiteSettings.SettingsStore.EnableWebsite ? WebsiteSettings.SettingsStore.Port : 0;

                LunaXmlSerializer.WriteToXmlFile(modControl, ServerContext.ModFilePath);
                ModFileSystem.LoadModFile();

                LunaLog.Normal($"Mod control file regenerated. {modControl.MandatoryPlugins.Count} mandatory dll/s, " +
                               $"{modControl.AllowedParts.Count} allowed parts, {modControl.AllowedResources.Count} allowed resources");
            }
        }

        /// <summary>
        /// Cache of parse results per content sha, so toggling mods doesn't re-read thousands of
        /// cfg files on every regeneration (only files never seen before are parsed)
        /// </summary>
        private static readonly Dictionary<string, (string[] Parts, string[] Resources)> CfgParseCache =
            new Dictionary<string, (string[], string[])>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Scans the distributed .cfg files for PART and RESOURCE_DEFINITION nodes and collects their
        /// names. Handles ModuleManager copy prefixes (+/$/%) and KSP's underscore-to-dot conversion
        /// of part names. A rough parser on purpose: it errs on collecting too many names, never too few
        /// </summary>
        private static void ParseCfgDefinitions(List<ModpackFile> distributedFiles, HashSet<string> parts, HashSet<string> resources)
        {
            foreach (var file in distributedFiles.Where(f => Path.GetExtension(f.FilePath).Equals(".cfg", StringComparison.OrdinalIgnoreCase)))
            {
                try
                {
                    if (CfgParseCache.TryGetValue(file.Sha, out var cached))
                    {
                        foreach (var p in cached.Parts) parts.Add(p);
                        foreach (var r in cached.Resources) resources.Add(r);
                        continue;
                    }

                    var storePath = GetStorePath(file.Sha);
                    if (!File.Exists(storePath)) continue;

                    var fileParts = new HashSet<string>();
                    var fileResources = new HashSet<string>();
                    ParseCfgText(File.ReadLines(storePath), fileParts, fileResources);

                    CfgParseCache[file.Sha] = (fileParts.ToArray(), fileResources.ToArray());
                    foreach (var p in fileParts) parts.Add(p);
                    foreach (var r in fileResources) resources.Add(r);
                }
                catch (Exception e)
                {
                    LunaLog.Warning($"Could not parse cfg {file.FilePath}: {e.Message}");
                }
            }
        }

        /// <summary>
        /// Parses one cfg file's lines for PART / RESOURCE_DEFINITION names. Public for testing.
        /// Lines are normalized so braces become their own tokens, which makes one-line nodes
        /// like "PART { name = x }" parse the same as multi-line ones
        /// </summary>
        public static void ParseCfgText(IEnumerable<string> cfgLines, HashSet<string> parts, HashSet<string> resources)
        {
            string currentNode = null;
            var depth = 0;
            var nodeDepth = -1;

            foreach (var token in TokenizeCfg(cfgLines))
            {
                if (token == "{")
                {
                    depth++;
                    continue;
                }
                if (token == "}")
                {
                    depth--;
                    if (currentNode != null && depth <= nodeDepth)
                    {
                        currentNode = null;
                        nodeDepth = -1;
                    }
                    continue;
                }

                var header = token.TrimStart('+', '$', '%', '@');
                if (currentNode == null && (header.StartsWith("PART", StringComparison.OrdinalIgnoreCase) && (header.Length == 4 || !char.IsLetterOrDigit(header[4])) ||
                                            header.StartsWith("RESOURCE_DEFINITION", StringComparison.OrdinalIgnoreCase)))
                {
                    currentNode = header.StartsWith("PART", StringComparison.OrdinalIgnoreCase) ? "PART" : "RESOURCE_DEFINITION";
                    nodeDepth = depth;
                    continue;
                }

                //Only direct children of the node count: a MODULE { name = ... } inside a
                //PART must not be mistaken for the part's name
                if (currentNode != null && depth == nodeDepth + 1)
                {
                    var nameLine = token.TrimStart('@', '%');
                    var eq = nameLine.IndexOf('=');
                    if (eq > 0 && nameLine.Substring(0, eq).Trim().Equals("name", StringComparison.OrdinalIgnoreCase))
                    {
                        var value = nameLine.Substring(eq + 1).Trim();
                        if (value.Length > 0)
                        {
                            if (currentNode == "PART") parts.Add(value.Replace('_', '.'));
                            else resources.Add(value);
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Splits cfg lines into trimmed tokens where every brace is its own token and
        /// comments/empty segments are dropped
        /// </summary>
        private static IEnumerable<string> TokenizeCfg(IEnumerable<string> cfgLines)
        {
            foreach (var rawLine in cfgLines)
            {
                var line = rawLine;
                var comment = line.IndexOf("//", StringComparison.Ordinal);
                if (comment >= 0) line = line.Substring(0, comment);

                var start = 0;
                for (var i = 0; i < line.Length; i++)
                {
                    if (line[i] == '{' || line[i] == '}')
                    {
                        var segment = line.Substring(start, i - start).Trim();
                        if (segment.Length > 0) yield return segment;
                        yield return line[i] == '{' ? "{" : "}";
                        start = i + 1;
                    }
                }

                var tail = line.Substring(start).Trim();
                if (tail.Length > 0) yield return tail;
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
        /// Full admin view: every catalog mod with its enabled state, delivery mechanism and file/byte counts
        /// </summary>
        public static List<(string Name, bool Enabled, string Description, string CkanIdentifiers, int FileCount, long TotalBytes)> GetCatalogSummary()
        {
            lock (StoreLock)
            {
                return Manifest.Catalog
                    .OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(m =>
                    {
                        var files = Manifest.Files.Where(f => FileModNames(f).Contains(m.Name, StringComparer.OrdinalIgnoreCase)).ToList();
                        return (m.Name, m.Enabled, m.Description, m.CkanIdentifiers ?? "", files.Count, files.Sum(f => f.Size));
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
