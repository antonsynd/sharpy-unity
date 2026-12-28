namespace Sharpy.Unity.Editor.Tests
{
    // Usings are inside the namespace so BCL names (Path, List, Math, ...) win
    // over same-named Sharpy.* root types from the referenced Sharpy.Core.dll.
    using System.Collections.Generic;
    using NUnit.Framework;

    public class SharpyReferenceOrderTests
    {
        private static List<string> Sort(string[] paths, Dictionary<string, string[]> dependencies)
        {
            return SharpyReferenceOrder.Sort(
                paths, path => dependencies.TryGetValue(path, out string[] names) ? names : new string[0]);
        }

        // The order the plugin used to pass (#15): script assemblies, then
        // Unity's modules alphabetically.
        [Test]
        public void Sort_UnityModulesAndScriptAssembly_DependenciesFirst()
        {
            var result = Sort(
                new[] { "/p/Game.dll", "/u/UnityEngine.CoreModule.dll", "/u/UnityEngine.IMGUIModule.dll", "/u/UnityEngine.TextRenderingModule.dll" },
                new Dictionary<string, string[]>
                {
                    ["/p/Game.dll"] = new[] { "netstandard", "UnityEngine.IMGUIModule" },
                    ["/u/UnityEngine.IMGUIModule.dll"] = new[] { "UnityEngine.CoreModule", "UnityEngine.TextRenderingModule" },
                    ["/u/UnityEngine.TextRenderingModule.dll"] = new[] { "UnityEngine.CoreModule" },
                });

            CollectionAssert.AreEqual(
                new[] { "/u/UnityEngine.CoreModule.dll", "/u/UnityEngine.TextRenderingModule.dll", "/u/UnityEngine.IMGUIModule.dll", "/p/Game.dll" },
                result);
        }

        [Test]
        public void Sort_NoDependenciesAmongThem_OrderKept()
        {
            var paths = new[] { "/z/B.dll", "/a/C.dll", "/m/A.dll" };

            CollectionAssert.AreEqual(
                paths,
                Sort(paths, new Dictionary<string, string[]> { ["/z/B.dll"] = new[] { "mscorlib" } }));
        }

        // Moving a member in C# reorders the DLL's reference list; the .spyproj
        // text, and with it the fingerprint, must not change.
        [Test]
        public void Sort_DllListsItsReferencesInAnotherOrder_SameResult()
        {
            var paths = new[] { "/p/Game.dll", "/u/Audio.dll", "/u/Physics.dll" };

            foreach (string[] listed in new[] { new[] { "Audio", "Physics" }, new[] { "Physics", "Audio" } })
            {
                CollectionAssert.AreEqual(
                    new[] { "/u/Audio.dll", "/u/Physics.dll", "/p/Game.dll" },
                    Sort(paths, new Dictionary<string, string[]> { ["/p/Game.dll"] = listed }));
            }
        }

        [Test]
        public void Sort_Cycle_KeepsEveryReferenceOnce()
        {
            var result = Sort(
                new[] { "/A.dll", "/B.dll" },
                new Dictionary<string, string[]> { ["/A.dll"] = new[] { "B" }, ["/B.dll"] = new[] { "A" } });

            CollectionAssert.AreEquivalent(new[] { "/A.dll", "/B.dll" }, result);
        }

        [Test]
        public void Sort_TwoFilesWithOneName_BothKept()
        {
            CollectionAssert.AreEqual(
                new[] { "/a/X.dll", "/b/X.dll" },
                Sort(new[] { "/a/X.dll", "/b/X.dll" }, new Dictionary<string, string[]>()));
        }

        [Test]
        public void DependenciesOnDisk_MissingFile_None()
        {
            CollectionAssert.IsEmpty(SharpyReferenceOrder.DependenciesOnDisk("/no/such/Assembly.dll"));
        }
    }
}
