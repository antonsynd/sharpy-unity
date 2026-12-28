namespace Sharpy.Unity.Editor.Tests
{
    // Usings are inside the namespace so BCL names (Path, List, Math, ...) win
    // over same-named Sharpy.* root types from the referenced Sharpy.Core.dll.
    using System;
    using System.Collections.Generic;
    using System.IO;
    using NUnit.Framework;

    public class SharpyExternalSourcesTests
    {
        private string tempDir;
        private string root;

        [SetUp]
        public void SetUp()
        {
            tempDir = Path.Combine(Path.GetTempPath(), "SharpyExternalSourcesTests_" + Guid.NewGuid().ToString("N"))
                .Replace('\\', '/');
            root = tempDir + "/Project";
            Directory.CreateDirectory(root + "/Assets");
        }

        [TearDown]
        public void TearDown()
        {
            Directory.Delete(tempDir, true);
        }

        private void Put(string path, string content = "")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(tempDir + "/" + path));
            File.WriteAllText(tempDir + "/" + path, content);
        }

        private SharpyExternalSources Find(string[] modulePaths, params string[] spyAssets)
        {
            return SharpyExternalSources.Find(root, Array.ConvertAll(modulePaths, path => tempDir + "/" + path), spyAssets);
        }

        [Test]
        public void Find_FileOutsideAssets_IsNamedAsIfInAssets()
        {
            Put("Shared/pkg/helper.spy");
            Put("Shared/pkg/notes.txt");

            SharpyExternalSources sources = Find(new[] { "Shared/" }, "Assets/a.spy");

            CollectionAssert.AreEqual(new[] { "Assets/pkg/helper.spy" }, sources.Assets);
            Assert.AreEqual(tempDir + "/Shared/pkg/helper.spy", sources.FullPath("Assets/pkg/helper.spy"));
            Assert.AreEqual(root + "/Assets/a.spy", sources.FullPath("Assets/a.spy"));
        }

        [Test]
        public void Find_AssetsThenTheFirstModulePathWin()
        {
            Put("One/a.spy");
            Put("One/b.spy");
            Put("Two/b.spy");
            Put("Two/c.spy");

            SharpyExternalSources sources = Find(new[] { "One", "Two" }, "Assets/A.spy");

            CollectionAssert.AreEqual(new[] { "Assets/b.spy", "Assets/c.spy" }, sources.Assets);
            Assert.AreEqual(tempDir + "/One/b.spy", sources.FullPath("Assets/b.spy"));
        }

        [Test]
        public void Find_ModulePathInAssetsOrMissing_AddsNothing()
        {
            Put("Project/Assets/Lib/helper.spy");

            SharpyExternalSources sources = Find(
                new[] { "Project/Assets", "Project/Assets/Lib", "Missing" }, "Assets/Lib/helper.spy");

            Assert.IsFalse(sources.Any);
        }

        [Test]
        public void Find_ModulePathAroundTheProject_LeavesOutAssetsAndLibrary()
        {
            Put("Project/Assets/a.spy");
            Put("Project/Library/Sharpy/src/a.spy");
            Put("Shared/helper.spy");

            CollectionAssert.AreEqual(new[] { "Assets/Shared/helper.spy" }, Find(new[] { "" }, "Assets/a.spy").Assets);
        }

        [Test]
        public void Find_ModulePathInLibrary_IsUsed()
        {
            Put("Project/Library/PackageCache/com.x/helper.spy");

            CollectionAssert.AreEqual(
                new[] { "Assets/helper.spy" }, Find(new[] { "Project/Library/PackageCache/com.x" }).Assets);
        }

        [Test]
        public void CopyAll_MergesTheSourcesAndDropsTheOldCopy()
        {
            Put("Project/Assets/Scripts/a.spy", "a");
            Put("Shared/pkg/helper.spy", "helper");
            Put("Project/Library/Sharpy/src/old.spy", "old");
            File.SetAttributes(tempDir + "/Shared/pkg/helper.spy", FileAttributes.ReadOnly);
            string copy = root + "/Library/Sharpy/src";
            SharpyExternalSources sources = Find(new[] { "Shared" }, "Assets/Scripts/a.spy");
            string[] all = { "Assets/Scripts/a.spy", "Assets/pkg/helper.spy" };

            sources.CopyAll(copy, all);
            sources.CopyAll(copy, all);

            Assert.AreEqual(2, Directory.GetFiles(copy, "*", SearchOption.AllDirectories).Length);
            Assert.AreEqual("a", File.ReadAllText(copy + "/Scripts/a.spy"));
            Assert.AreEqual("helper", File.ReadAllText(copy + "/pkg/helper.spy"));
            Assert.AreEqual((FileAttributes)0, File.GetAttributes(copy + "/pkg/helper.spy") & FileAttributes.ReadOnly);
            File.SetAttributes(tempDir + "/Shared/pkg/helper.spy", FileAttributes.Normal);
        }

        [Test]
        public void ModulePathsInCopy_OnlyThoseInAssets_Moved()
        {
            CollectionAssert.AreEqual(
                new[] { "/copy/Lib", "/copy" },
                Find(new string[0]).ModulePathsInCopy(
                    "/copy", new[] { root + "/Assets/Lib/", tempDir + "/Shared", root + "/Assets" }));
        }

        [Test]
        public void ToOriginal_PathsInTheCopy_NameTheOriginals()
        {
            Put("Shared/pkg/helper.spy");
            SharpyExternalSources sources = Find(new[] { "Shared" });

            Assert.AreEqual(
                "#line 2 \"" + tempDir + "/Shared/pkg/helper.spy\"\n#line 3 \"/p/Assets/Scripts/a.spy\"\n#line 4 \"/other/b.spy\"",
                sources.ToOriginal(
                    "#line 2 \"/p/src/pkg/helper.spy\"\n#line 3 \"/p/src/Scripts/a.spy\"\n#line 4 \"/other/b.spy\"",
                    "/p/src",
                    "/p/"));
        }

        [Test]
        public void PointAtOriginal_MapsTheLocationAndTheMessage()
        {
            Put("Shared/pkg/helper.spy");
            SharpyExternalSources sources = Find(new[] { "Shared" });
            var inHelper = new SharpyDiagnostic
            {
                FilePath = "Library/Sharpy/src/PKG/helper.spy",
                Message = "Module resolves to '" + root + "/Library/Sharpy/src/a.spy'",
            };
            var inAssets = new SharpyDiagnostic { FilePath = "Library/Sharpy/src/a.spy", Message = "m" };

            sources.PointAtOriginal(inHelper, root, "Library/Sharpy/src");
            sources.PointAtOriginal(inAssets, root, "Library/Sharpy/src");

            Assert.AreEqual(tempDir + "/Shared/pkg/helper.spy", inHelper.FilePath);
            Assert.AreEqual("Module resolves to '" + root + "/Assets/a.spy'", inHelper.Message);
            Assert.AreEqual("Assets/a.spy", inAssets.FilePath);
        }

        [Test]
        public void NameOriginals_ReplacesTheStandInPath()
        {
            Put("Shared/pkg/helper.spy");

            Assert.AreEqual(
                "[Sharpy] " + tempDir + "/Shared/pkg/helper.spy and Assets/a.spy",
                Find(new[] { "Shared" }).NameOriginals("[Sharpy] Assets/pkg/helper.spy and Assets/a.spy"));
        }

        [Test]
        public void GuidSource_DependsOnTheImportPathOnly()
        {
            Assert.AreEqual("module-path:pkg/helper.spy", SharpyExternalSources.GuidSource("Assets/pkg/helper.spy"));
        }
    }
}
