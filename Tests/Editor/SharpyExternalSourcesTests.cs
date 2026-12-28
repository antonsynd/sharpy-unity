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
        public void Find_FileOutsideAssets_IsNamedInAnExternalFolder()
        {
            Put("Shared/pkg/helper.spy");
            Put("Shared/pkg/notes.txt");

            SharpyExternalSources sources = Find(new[] { "Shared/" }, "Assets/a.spy");

            CollectionAssert.AreEqual(new[] { "Assets/External/Shared/pkg/helper.spy" }, sources.Assets);
            CollectionAssert.AreEqual(new[] { "External/Shared" }, sources.ModulePathsInCopy);
            Assert.AreEqual(tempDir + "/Shared/pkg/helper.spy", sources.FullPath("Assets/External/Shared/pkg/helper.spy"));
            Assert.AreEqual(root + "/Assets/a.spy", sources.FullPath("Assets/a.spy"));
        }

        // sharpyc searches them in this order.
        [Test]
        public void Find_ModulePathsInAndOutsideAssets_KeepTheirOrder()
        {
            Put("Project/Assets/Lib/util.spy");
            Put("Shared/util.spy");

            SharpyExternalSources sources = Find(
                new[] { "Project/Assets/Lib/", "Shared", "Project/Assets" }, "Assets/Lib/util.spy");

            CollectionAssert.AreEqual(new[] { "Lib", "External/Shared", "" }, sources.ModulePathsInCopy);
            CollectionAssert.AreEqual(new[] { "Assets/External/Shared/util.spy" }, sources.Assets);
        }

        [Test]
        public void Find_FolderNameTaken_GetsANumber()
        {
            Put("One/Shared/a.spy");
            Put("Two/shared/a.spy");

            CollectionAssert.AreEqual(
                new[] { "External/Shared_2", "External/shared_3" },
                Find(new[] { "One/Shared", "Two/shared" }, "Assets/external/SHARED/a.spy").ModulePathsInCopy);
        }

        [Test]
        public void Find_ModulePathInsideAnother_CompilesItsFilesOnce()
        {
            Put("Shared/pkg/helper.spy");

            SharpyExternalSources sources = Find(new[] { "Shared/pkg", "Shared", "Shared" });

            CollectionAssert.AreEqual(new[] { "Assets/External/Shared/pkg/helper.spy" }, sources.Assets);
            CollectionAssert.AreEqual(
                new[] { "External/Shared/pkg", "External/Shared", "External/Shared" }, sources.ModulePathsInCopy);
        }

        [Test]
        public void Find_ModulePathsInAssetsOnly_NoCopyNeeded()
        {
            Put("Project/Assets/Lib/helper.spy");

            SharpyExternalSources sources = Find(
                new[] { "Project/Assets", "Project/Assets/Lib", "Project/Assets/Gone" }, "Assets/Lib/helper.spy");

            Assert.IsFalse(sources.Any);
            Assert.IsEmpty(sources.Missing);
        }

        [Test]
        public void Find_NoSuchFolderOutsideAssets_IsMissing()
        {
            Put("Shared/helper.spy");

            SharpyExternalSources sources = Find(new[] { "Gone", "Shared" });

            CollectionAssert.AreEqual(new[] { tempDir + "/Gone" }, sources.Missing);
            CollectionAssert.AreEqual(new[] { "External/Shared" }, sources.ModulePathsInCopy);
        }

        [Test]
        public void Find_ModulePathAroundUnityProjects_LeavesOutAssetsAndLibraries()
        {
            Put("Project/Assets/a.spy");
            Put("Project/Library/Sharpy/src/a.spy");
            Put("Other/ProjectSettings/ProjectVersion.txt");
            Put("Other/Library/Sharpy/src/b.spy");
            Put("Other/Assets/b.spy");
            Put("Shared/Library/helper.spy");
            string name = "Assets/External/" + Path.GetFileName(tempDir);

            CollectionAssert.AreEqual(
                new[] { name + "/Other/Assets/b.spy", name + "/Shared/Library/helper.spy" },
                Find(new[] { "" }, "Assets/a.spy").Assets);
        }

        [Test]
        public void Find_HiddenFilesAndFolders_LeftOut()
        {
            Put("Shared/helper.spy");
            Put("Shared/._helper.spy");
            Put("Shared/.venv/other.spy");

            CollectionAssert.AreEqual(new[] { "Assets/External/Shared/helper.spy" }, Find(new[] { "Shared" }).Assets);
        }

        [Test]
        public void FolderName_LastPartOrRoot()
        {
            Assert.AreEqual("Shared", SharpyExternalSources.FolderName("C:/work/Shared"));
            Assert.AreEqual("share", SharpyExternalSources.FolderName("//server/share"));
            Assert.AreEqual("Root", SharpyExternalSources.FolderName("C:"));
        }

        [Test]
        public void Find_ModulePathInLibrary_IsUsed()
        {
            Put("Project/Library/PackageCache/com.x/helper.spy");
            string name = "External/" + Path.GetFileName(tempDir);

            SharpyExternalSources sources = Find(new[] { "", "Project/Library/PackageCache/com.x" });

            CollectionAssert.AreEqual(new[] { "Assets/External/com.x/helper.spy" }, sources.Assets);
            CollectionAssert.AreEqual(new[] { name, "External/com.x" }, sources.ModulePathsInCopy);
        }

        [Test]
        public void CopyAll_CopiesTheSourcesAndDropsTheOldCopy()
        {
            Put("Project/Assets/Scripts/a.spy", "a");
            Put("Shared/pkg/helper.spy", "helper");
            Put("Project/Library/Sharpy/src/old.spy", "old");
            File.SetAttributes(tempDir + "/Shared/pkg/helper.spy", FileAttributes.ReadOnly);
            string copy = root + "/Library/Sharpy/src";
            SharpyExternalSources sources = Find(new[] { "Shared" }, "Assets/Scripts/a.spy");
            string[] all = { "Assets/Scripts/a.spy", "Assets/External/Shared/pkg/helper.spy" };

            sources.CopyAll(copy, all);

            string helper = copy + "/External/Shared/pkg/helper.spy";
            Assert.AreEqual(2, Directory.GetFiles(copy, "*", SearchOption.AllDirectories).Length);
            Assert.AreEqual("a", File.ReadAllText(copy + "/Scripts/a.spy"));
            Assert.AreEqual("helper", File.ReadAllText(helper));
            Assert.AreEqual((FileAttributes)0, File.GetAttributes(helper) & FileAttributes.ReadOnly);
            File.SetAttributes(tempDir + "/Shared/pkg/helper.spy", FileAttributes.Normal);
        }

        [Test]
        public void ToOriginal_PathsInTheCopy_NameTheOriginals()
        {
            Put("Shared/pkg/helper.spy");
            SharpyExternalSources sources = Find(new[] { "Shared" });

            Assert.AreEqual(
                "#line 2 \"" + tempDir + "/Shared/pkg/helper.spy\"\n#line 3 \"/p/Assets/Scripts/a.spy\"\n#line 4 \"/other/b.spy\"",
                sources.ToOriginal(
                    "#line 2 \"/p/src/External/Shared/pkg/helper.spy\"\n#line 3 \"/p/src/Scripts/a.spy\"\n#line 4 \"/other/b.spy\"",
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
                FilePath = "Library/Sharpy/src/external/shared/pkg/helper.spy",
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
                Find(new[] { "Shared" }).NameOriginals("[Sharpy] Assets/External/Shared/pkg/helper.spy and Assets/a.spy"));
        }

        [Test]
        public void ExternalGuid_FromTheMetaUnlessMissingOrTaken()
        {
            const string guid = "9f2c4e1a7b3d4c5e8f60718293a4b5c6";
            const string standIn = "Assets/External/Shared/helper.spy";
            Put("Shared/helper.spy");
            string path = tempDir + "/Shared/helper.spy";

            Assert.AreEqual("module-path:Shared/helper.spy", SharpyProjectCompiler.ExternalGuid(path, standIn, new string[0]));

            Put("Shared/helper.spy.meta", "fileFormatVersion: 2\nguid: " + guid + "\n");

            Assert.AreEqual(guid, SharpyProjectCompiler.ExternalGuid(path, standIn, new string[0]));
            Assert.AreEqual("module-path:Shared/helper.spy", SharpyProjectCompiler.ExternalGuid(path, standIn, new[] { guid }));
        }
    }
}
