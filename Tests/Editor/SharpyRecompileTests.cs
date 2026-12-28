namespace Sharpy.Unity.Editor.Tests
{
    // Usings are inside the namespace so BCL names (Path, List, Math, ...) win
    // over same-named Sharpy.* root types from the referenced Sharpy.Core.dll.
    using System;
    using System.Collections;
    using System.IO;
    using NUnit.Framework;
    using UnityEditor;
    using UnityEngine;
    using UnityEngine.TestTools;

    /// <summary>
    /// The whole loop with the real sharpyc and Unity's own script builds:
    /// writes C#, .spy and settings into the open project, so batch mode only.
    /// A test's locals and fields do not survive a domain reload.
    /// </summary>
    public class SharpyRecompileTests
    {
        private const string Folder = "Assets/SharpyRecompileTests";
        private const string SharedFolder = "SharpyRecompileTestsShared";
        private const string Generated = "Assets/SharpyGenerated/SharpyRecompileTests/probe_user.cs";
        private const string SnapshotKey = "Sharpy.RecompileTests.Settings";

        private static void WriteNative(string parameters, string result)
        {
            Directory.CreateDirectory(Folder + "/Native");
            // Unity lists asmdefs as references only once Assembly-CSharp exists.
            File.WriteAllText(Folder + "/Anchor.cs", "internal static class SharpyProbeAnchor { }\n");
            File.WriteAllText(
                Folder + "/Native/SharpyProbeNative.asmdef", "{ \"name\": \"SharpyProbeNative\", \"autoReferenced\": true }");
            File.WriteAllText(
                Folder + "/Native/ProbeHelper.cs",
                "namespace SharpyProbeNative { public static class ProbeHelper { "
                + "public static int Twice(" + parameters + ") { return " + result + "; } } }\n");
        }

        private static void WriteSpy(string arguments)
        {
            File.WriteAllText(
                Folder + "/probe_user.spy",
                "from sharpy_probe_native import ProbeHelper\nfrom probe_shared.offsets import offset\n\n"
                + "def run() -> int:\n    return ProbeHelper.twice(" + arguments + ") + offset()\n");
        }

        // probe_user's result in the assembly Unity has loaded.
        private static object Run()
        {
            foreach (System.Reflection.Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (assembly.GetName().Name != "Assembly-CSharp")
                {
                    continue;
                }

                foreach (Type type in assembly.GetTypes())
                {
                    if (type.Name == "ProbeUserModule")
                    {
                        return type.GetMethod("Run").Invoke(null, null);
                    }
                }
            }

            return null;
        }

        private static string Describe()
        {
            string text = "failed=" + EditorUtility.scriptCompilationFailed + " compiling=" + EditorApplication.isCompiling;

            foreach (string file in Directory.GetFiles("Library", "SharpyProbeNative.dll", SearchOption.AllDirectories))
            {
                text += "\n" + file + " " + File.GetLastWriteTimeUtc(file).ToString("HH:mm:ss.fff")
                    + " " + SharpyAssemblyMetadata.IdentityOnDisk(file);
            }

            return text + "\n" + (File.Exists(Generated) ? File.ReadAllText(Generated) : "no " + Generated);
        }

        [UnityTearDown]
        public IEnumerator TearDown()
        {
            LogAssert.ignoreFailingMessages = true;
            string snapshot = SessionState.GetString(SnapshotKey, "");

            if (snapshot.Length == 0)
            {
                yield break;
            }

            EditorJsonUtility.FromJsonOverwrite(snapshot, SharpySettings.instance);
            SessionState.EraseString(SnapshotKey);
            AssetDatabase.DeleteAsset(Folder);

            if (Directory.Exists(SharedFolder))
            {
                Directory.Delete(SharedFolder, true);
            }

            SharpyProjectCompiler.Compile(force: true);
            AssetDatabase.Refresh();
            yield return new WaitForDomainReload();
        }

        // #14: the C# generated from the last good .spy still makes the old
        // call, so Unity's build fails, and without a domain reload nothing
        // else checks the .spy against the rebuilt assembly.
        [UnityTest]
        [Timeout(300000)]
        public IEnumerator ChangedSignatureAndCaller_InOneStep_CompileByThemselves()
        {
            if (!Application.isBatchMode)
            {
                Assert.Ignore("Writes scripts into the open project; runs in batch mode only.");
            }

            LogAssert.ignoreFailingMessages = true;
            Assert.IsTrue(SharpyBinaryDownloader.IsCompilerInstalled(), "the pinned sharpyc is installed");
            SessionState.SetString(SnapshotKey, EditorJsonUtility.ToJson(SharpySettings.instance));
            SharpySettings.instance.AdditionalModulePaths.Add(SharedFolder);
            Directory.CreateDirectory(SharedFolder + "/probe_shared");
            File.WriteAllText(SharedFolder + "/probe_shared/offsets.spy", "def offset() -> int:\n    return 100\n");
            WriteNative("int n", "n * 2");
            WriteSpy("4");

            // The .spy fails: SharpyProbeNative.dll does not exist yet.
            AssetDatabase.Refresh();
            yield return new WaitForDomainReload();

            LogAssert.ignoreFailingMessages = true;
            Debug.Log("[probe] first build: " + Describe());
            SharpyProjectCompiler.CompileIfStale();
            Assert.IsTrue(File.Exists(Generated), Describe());
            yield return new WaitForDomainReload();

            LogAssert.ignoreFailingMessages = true;
            Debug.Log("[probe] working state: " + Describe());
            Assert.AreEqual(108, Run(), Describe());

            // The editor does this on load, except in batch mode.
            SharpySettingsReloader.CheckAfterFailedBuilds();
            WriteNative("int n, int more", "n * 2 + more");
            WriteSpy("4, 1");
            AssetDatabase.Refresh();

            // The test framework holds this lock, and Unity does not start a
            // script build under it. WaitForDomainReload releases it too, but
            // throws when the build fails.
            EditorApplication.UnlockReloadAssemblies();

            while (EditorApplication.isCompiling && !EditorUtility.scriptCompilationFailed)
            {
                yield return null;
            }

            EditorApplication.LockReloadAssemblies();

            Debug.Log("[probe] after the change: " + Describe());
            Assert.IsTrue(EditorUtility.scriptCompilationFailed, "the old generated call breaks the build. " + Describe());

            double start = EditorApplication.timeSinceStartup;
            int frames = 0;

            while (!File.ReadAllText(Generated).Contains("4, 1") && EditorApplication.timeSinceStartup - start < 30)
            {
                frames++;
                yield return null;
            }

            Debug.Log($"[probe] after the check: {frames} frames, {EditorApplication.timeSinceStartup - start:F3} s, " + Describe());
            StringAssert.Contains("4, 1", File.ReadAllText(Generated), "the check started by itself");
            yield return new WaitForDomainReload();

            LogAssert.ignoreFailingMessages = true;
            Assert.IsFalse(EditorUtility.scriptCompilationFailed, Describe());
            Assert.AreEqual(109, Run(), Describe());
        }
    }
}
