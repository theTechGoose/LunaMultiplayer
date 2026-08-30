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
    }

    /// <summary>
    /// Manifest of all the files the server can distribute to clients.
    /// Serialized as XML both for persistence on the server and for the /modpack/manifest endpoint
    /// so the client can read it with LunaXmlSerializer
    /// </summary>
    public class ModpackManifest
    {
        public List<ModpackFile> Files { get; set; } = new List<ModpackFile>();
    }
}
