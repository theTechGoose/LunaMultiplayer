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

    /// <summary>
    /// The cfg parser feeds AllowedParts/AllowedResources during mod control regeneration.
    /// Missing a part name blocks that part from launching in game, so pin the behavior
    /// </summary>
    [TestClass]
    public class ModStoreCfgParserTest
    {
        private static (System.Collections.Generic.HashSet<string> parts, System.Collections.Generic.HashSet<string> resources) Parse(params string[] lines)
        {
            var parts = new System.Collections.Generic.HashSet<string>();
            var resources = new System.Collections.Generic.HashSet<string>();
            ModStoreSystem.ParseCfgText(lines, parts, resources);
            return (parts, resources);
        }

        [TestMethod]
        public void ParsesStockStylePart()
        {
            var (parts, _) = Parse("PART", "{", "\tname = mk1-3pod", "\tmodule = Part", "\tMODULE", "\t{", "\t\tname = ModuleCommand", "\t}", "}");
            Assert.IsTrue(parts.Contains("mk1-3pod"));
            //The MODULE child's name must NOT be collected as a part
            Assert.IsFalse(parts.Contains("ModuleCommand"));
        }

        [TestMethod]
        public void ConvertsUnderscoresToDots()
        {
            var (parts, _) = Parse("PART", "{", "name = my_cool_part", "}");
            Assert.IsTrue(parts.Contains("my.cool.part"));
        }

        [TestMethod]
        public void ParsesBraceOnSameLine()
        {
            var (parts, _) = Parse("PART {", "name = samelinepart", "}");
            Assert.IsTrue(parts.Contains("samelinepart"));
        }

        [TestMethod]
        public void ParsesModuleManagerCopyWithRename()
        {
            var (parts, _) = Parse("+PART[oldPart]", "{", "@name = clonedPart", "}");
            Assert.IsTrue(parts.Contains("clonedPart"));
        }

        [TestMethod]
        public void ParsesResourceDefinitions()
        {
            var (_, resources) = Parse("RESOURCE_DEFINITION", "{", "name = LqdHydrogen", "density = 0.00007085", "}");
            Assert.IsTrue(resources.Contains("LqdHydrogen"));
        }

        [TestMethod]
        public void IgnoresPartUpgradeNodes()
        {
            var (parts, _) = Parse("PARTUPGRADE", "{", "name = notAPart", "}");
            Assert.IsFalse(parts.Contains("notAPart"));
        }

        [TestMethod]
        public void ParsesMultipleNodesInOneFile()
        {
            var (parts, resources) = Parse(
                "PART", "{", "name = partA", "}",
                "// a comment",
                "PART { name = partB }",
                "RESOURCE_DEFINITION", "{", "name = ResX", "}");
            Assert.IsTrue(parts.Contains("partA"));
            Assert.IsTrue(parts.Contains("partB"));
            Assert.IsTrue(resources.Contains("ResX"));
        }
    }
}
