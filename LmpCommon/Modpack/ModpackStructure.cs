using System.Collections.Generic;

namespace LmpCommon.Modpack
{
    /// <summary>
    /// A single file distributed by the server's mod store.
    /// FilePath is relative to GameData, uses forward slashes and preserves the original case
    /// (comparisons must be done case-insensitively as the client lowercases its own lists)
    /// </summary>
    public class ModpackFile
    {
        public string FilePath { get; set; }
        /// <summary>Sha256 in the same dash separated format as Common.CalculateSha256FileHash</summary>
        public string Sha { get; set; }
        public long Size { get; set; }
        /// <summary>
        /// Catalog mod(s) this file belongs to, separated by '|' when a shared dependency serves
        /// several mods. The file is distributed when ANY of them is enabled. Empty = loose file,
        /// always distributed
        /// </summary>
        public string Mod { get; set; } = "";
    }

    /// <summary>
    /// A named mod in the server's catalog. The admin flips Enabled on/off; when enabled, all the
    /// files tagged with this Name are distributed to clients and required by the mod control file
    /// </summary>
    public class ModpackCatalogEntry
    {
        public string Name { get; set; }
        public bool Enabled { get; set; }
        /// <summary>Optional one line description / attribution shown in the admin app</summary>
        public string Description { get; set; } = "";
        /// <summary>
        /// Space separated CKAN "identifier=version" tokens. When set, clients install this mod by
        /// running ckan against their own game instance (downloading from the mod's official source)
        /// instead of downloading the files from this server. Empty = server distributes the files
        /// </summary>
        public string CkanIdentifiers { get; set; } = "";
        /// <summary>
        /// Space separated GameData relative paths that clients DELETE before installing this mod,
        /// for replacing conflicting mods (e.g. volumetric clouds replacing the stock EVE configs)
        /// </summary>
        public string RemovePaths { get; set; } = "";
    }

    /// <summary>
    /// Manifest of all the files the server can distribute to clients, plus the catalog of named mods.
    /// Serialized as XML both for persistence on the server and for the /modpack/manifest endpoint
    /// so the client can read it with LunaXmlSerializer
    /// </summary>
    public class ModpackManifest
    {
        public List<ModpackFile> Files { get; set; } = new List<ModpackFile>();
        public List<ModpackCatalogEntry> Catalog { get; set; } = new List<ModpackCatalogEntry>();
    }

    /// <summary>
    /// Work order the in-game client writes for the external installer script: the game quits,
    /// the installer runs ckan and downloads the server-distributed files, then relaunches KSP
    /// </summary>
    public class ModpackInstallOrder
    {
        public string BaseUrl { get; set; }
        public string GameDir { get; set; }
        public string KspExe { get; set; }
        public string CkanExeUrl { get; set; }
        /// <summary>Space separated "identifier=version" tokens for ckan install</summary>
        public string CkanTokens { get; set; } = "";
        /// <summary>GameData relative paths to delete before installing (conflicting mod cleanup)</summary>
        public List<string> RemovePaths { get; set; } = new List<string>();
        /// <summary>Files served directly by the game server (non-CKAN mods)</summary>
        public List<ModpackFile> Files { get; set; } = new List<ModpackFile>();
    }
}
