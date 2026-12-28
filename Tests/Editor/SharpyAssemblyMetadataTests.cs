namespace Sharpy.Unity.Editor.Tests
{
    // Usings are inside the namespace so BCL names (Path, List, Math, ...) win
    // over same-named Sharpy.* root types from the referenced Sharpy.Core.dll.
    using System;
    using System.IO;
    using System.Linq;
    using NUnit.Framework;

    public class SharpyAssemblyMetadataTests
    {
        // Every assembly the editor has loaded from disk, against what the
        // runtime says: small and large tables, with and without generics.
        [Test]
        public void ReferencedAssemblies_MatchesReflection()
        {
            int compared = 0;

            foreach (System.Reflection.Assembly loaded in AppDomain.CurrentDomain.GetAssemblies())
            {
                string name = loaded.GetName().Name;

                // The runtime's own answer for its core libraries can differ
                // from the file; scripts, packages and modules are what matters.
                if (loaded.IsDynamic
                    || string.IsNullOrEmpty(loaded.Location)
                    || !(name.StartsWith("Sharpy.") || name.StartsWith("UnityEngine.") || name.StartsWith("nunit.")))
                {
                    continue;
                }

                CollectionAssert.AreEquivalent(
                    loaded.GetReferencedAssemblies().Select(reference => reference.Name).ToArray(),
                    SharpyAssemblyMetadata.ReferencedAssemblies(File.ReadAllBytes(loaded.Location)),
                    name);
                compared++;
            }

            // At least the package's editor, runtime and test assemblies.
            Assert.GreaterOrEqual(compared, 3);
        }

        [Test]
        public void ReferencedAssemblies_NotAnAssembly_None()
        {
            CollectionAssert.IsEmpty(SharpyAssemblyMetadata.ReferencedAssemblies(new byte[0]));
            CollectionAssert.IsEmpty(SharpyAssemblyMetadata.ReferencedAssemblies(new byte[4096]));
        }

        [Test]
        public void ReferencedAssemblies_TruncatedAssembly_None()
        {
            byte[] image = File.ReadAllBytes(typeof(SharpyAssemblyMetadataTests).Assembly.Location);

            CollectionAssert.IsNotEmpty(SharpyAssemblyMetadata.ReferencedAssemblies(image));
            CollectionAssert.IsEmpty(SharpyAssemblyMetadata.ReferencedAssemblies(image.Take(600).ToArray()));
        }
    }
}
