using Microsoft.VisualStudio.TestTools.UnitTesting;
using Server.System;

namespace ServerTest
{
    /// <summary>
    /// The mod store accepts GameData relative paths from an authenticated admin, but the path is
    /// still attacker-controlled text so the sanitizer is the security boundary that keeps an
    /// upload from escaping GameData or overwriting stock/LMP files. These tests pin that behavior
    /// </summary>
    [TestClass]
    public class ModStoreSystemTest
    {
        [TestMethod]
        public void AcceptsNormalModPath()
        {
            Assert.AreEqual("MechJeb2/Plugins/MechJeb2.dll", ModStoreSystem.SanitizeRelativePath("MechJeb2/Plugins/MechJeb2.dll"));
        }

        [TestMethod]
        public void NormalizesInternalBackslashes()
        {
            Assert.AreEqual("MechJeb2/Plugins/MechJeb2.dll", ModStoreSystem.SanitizeRelativePath("MechJeb2\\Plugins\\MechJeb2.dll"));
        }

        [TestMethod]
        public void RejectsLeadingSlash()
        {
            Assert.IsNull(ModStoreSystem.SanitizeRelativePath("/MechJeb2/Plugins/MechJeb2.dll"));
            Assert.IsNull(ModStoreSystem.SanitizeRelativePath("\\MechJeb2\\Plugins\\MechJeb2.dll"));
        }

        [TestMethod]
        public void RejectsParentTraversal()
        {
            Assert.IsNull(ModStoreSystem.SanitizeRelativePath("../../evil.dll"));
            Assert.IsNull(ModStoreSystem.SanitizeRelativePath("MechJeb2/../../evil.dll"));
        }

        [TestMethod]
        public void RejectsAbsoluteAndDriveLetterPaths()
        {
            Assert.IsNull(ModStoreSystem.SanitizeRelativePath("/etc/passwd"));
            Assert.IsNull(ModStoreSystem.SanitizeRelativePath("C:\\Windows\\System32\\evil.dll"));
        }

        [TestMethod]
        public void RejectsProtectedRoots()
        {
            Assert.IsNull(ModStoreSystem.SanitizeRelativePath("Squad/Parts/x.cfg"));
            Assert.IsNull(ModStoreSystem.SanitizeRelativePath("squadexpansion/x.cfg"));
            Assert.IsNull(ModStoreSystem.SanitizeRelativePath("LunaMultiplayer/Plugins/x.dll"));
            Assert.IsNull(ModStoreSystem.SanitizeRelativePath("000_Harmony/0Harmony.dll"));
        }

        [TestMethod]
        public void RejectsExecutableExtensions()
        {
            Assert.IsNull(ModStoreSystem.SanitizeRelativePath("Mod/hack.exe"));
            Assert.IsNull(ModStoreSystem.SanitizeRelativePath("Mod/hack.bat"));
            Assert.IsNull(ModStoreSystem.SanitizeRelativePath("Mod/hack.ps1"));
        }

        [TestMethod]
        public void RejectsEmptyOrNull()
        {
            Assert.IsNull(ModStoreSystem.SanitizeRelativePath(null));
            Assert.IsNull(ModStoreSystem.SanitizeRelativePath(""));
            Assert.IsNull(ModStoreSystem.SanitizeRelativePath("   "));
        }
    }
}
