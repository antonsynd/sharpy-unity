namespace Sharpy.Unity.Editor.Tests
{
    // Usings are inside the namespace so BCL names (Path, List, Math, ...) win
    // over same-named Sharpy.* root types from the referenced Sharpy.Core.dll.
    using System;
    using System.IO;
    using NUnit.Framework;

    public class SharpyLatestBuildTests
    {
        private const string Published = "Library/ScriptAssemblies/Native.dll";
        private const string Dag = "Library/Bee/artifacts/2400b0aE.dag/";

        private string root;

        [SetUp]
        public void SetUp()
        {
            root = Path.Combine(Path.GetTempPath(), "SharpyLatestBuildTests_" + Guid.NewGuid().ToString("N"))
                .Replace('\\', '/');
            Directory.CreateDirectory(root);
        }

        [TearDown]
        public void TearDown()
        {
            Directory.Delete(root, true);
        }

        private void Put(string path, int minute)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(root + "/" + path));
            File.WriteAllText(root + "/" + path, "");
            File.SetLastWriteTimeUtc(root + "/" + path, new DateTime(2026, 1, 1, 0, minute, 0, DateTimeKind.Utc));
        }

        private string Find(string path, int buildTarget = 24, bool debug = false)
        {
            return SharpyLatestBuild.Find(root, path, buildTarget, debug).Replace(root + "/", "");
        }

        [Test]
        public void Find_BuiltButNotPublished_TheNewBuild()
        {
            Put(Published, 1);
            Put(Dag + "Native.dll", 2);

            Assert.AreEqual(Dag + "Native.dll", Find(Published));
            Assert.AreEqual(Dag + "Native.dll", Find(root + "/" + Published), "absolute, as references are");
        }

        [Test]
        public void Find_NeverPublished_TheBuild()
        {
            Put(Dag + "Native.dll", 2);

            Assert.AreEqual(Dag + "Native.dll", Find(Published));
        }

        [Test]
        public void Find_PostProcessedIsNewer_ThePostProcessed()
        {
            Put(Published, 1);
            Put(Dag + "Native.dll", 2);
            Put(Dag + "post-processed/Native.dll", 3);

            Assert.AreEqual(Dag + "post-processed/Native.dll", Find(Published));
        }

        [Test]
        public void Find_PostProcessedIsOlder_TheCompilersOutput()
        {
            Put(Dag + "post-processed/Native.dll", 2);
            Put(Dag + "Native.dll", 3);

            Assert.AreEqual(Dag + "Native.dll", Find(Published));
        }

        [Test]
        public void Find_PublishedAfterTheBuildOrAtOnce_ThePublished()
        {
            Put(Dag + "Native.dll", 2);
            Put(Published, 2);
            Assert.AreEqual(Published, Find(Published));

            Put(Published, 3);
            Assert.AreEqual(Published, Find(Published));
        }

        // Each target and code optimization mode builds into its own folder.
        [Test]
        public void Find_OtherTargetOrMode_Ignored()
        {
            Put(Published, 1);
            Put(Dag + "Native.dll", 2);
            Put("Library/Bee/artifacts/2400b0aEDbg.dag/Native.dll", 3);
            Put("Library/Bee/artifacts/1300b0aE.dag/Native.dll", 4);

            Assert.AreEqual(Dag + "Native.dll", Find(Published));
            Assert.AreEqual("Library/Bee/artifacts/2400b0aEDbg.dag/Native.dll", Find(Published, debug: true));
            Assert.AreEqual("Library/Bee/artifacts/1300b0aE.dag/Native.dll", Find(Published, buildTarget: 13));
            Assert.AreEqual(Published, Find(Published, buildTarget: 2));
        }

        [Test]
        public void Find_PlayerBuild_Ignored()
        {
            Put(Published, 1);
            Put("Library/Bee/artifacts/2400b0aP.dag/Native.dll", 2);
            Put("Library/Bee/artifacts/2400b0aPDevDbg.dag/Native.dll", 2);

            Assert.AreEqual(Published, Find(Published));
        }

        [Test]
        public void Find_NotAScriptAssembly_Unchanged()
        {
            Put(Dag + "Native.dll", 2);

            Assert.AreEqual("Assets/Plugins/Native.dll", Find("Assets/Plugins/Native.dll"));
        }
    }
}
