namespace Sharpy.Unity.Editor
{
    // Usings are inside the namespace so BCL names (Path, List, Math, ...) win
    // over same-named Sharpy.* root types from the referenced Sharpy.Core.dll.
    using System;
    using System.Collections.Generic;
    using System.IO;

    /// <summary>
    /// The .spy files in Additional Module Paths outside <c>Assets/</c>.
    /// sharpyc only imports a module that is a source of the project (SPY0313)
    /// and refuses sources outside the source root, so a project that has such
    /// files is compiled from a copy that merges them with <c>Assets/</c>:
    /// <c>Shared/pkg/helper.spy</c>, found through the module path
    /// <c>Shared</c>, is compiled as if it were <c>Assets/pkg/helper.spy</c>.
    /// That stand-in path is what the rest of the compile knows it by; it is
    /// imported as <c>pkg.helper</c> either way. File system only.
    /// </summary>
    internal sealed class SharpyExternalSources
    {
        private const string AssetsPrefix = "Assets/";

        private readonly string root;

        // Stand-in asset path → the file's full path, '/' separators.
        private readonly SortedDictionary<string, string> files =
            new SortedDictionary<string, string>(StringComparer.Ordinal);

        private SharpyExternalSources(string root)
        {
            this.root = root;
        }

        /// <summary>The stand-in asset paths, sorted.</summary>
        public ICollection<string> Assets => files.Keys;

        public bool Any => files.Count > 0;

        /// <summary>
        /// Every .spy under the module paths that is not already in the project.
        /// A module that <c>Assets/</c> or an earlier module path also has is
        /// left out: sharpyc searches in that order.
        /// </summary>
        /// <param name="root">Unity project root, '/' separators, no trailing one.</param>
        /// <param name="modulePaths">Absolute folders; missing ones are skipped.</param>
        /// <param name="spyAssets">The .spy files under <c>Assets/</c>, as asset paths.</param>
        public static SharpyExternalSources Find(
            string root, IEnumerable<string> modulePaths, IEnumerable<string> spyAssets)
        {
            var sources = new SharpyExternalSources(root);
            var taken = new HashSet<string>(spyAssets, StringComparer.OrdinalIgnoreCase);

            foreach (string modulePath in modulePaths)
            {
                string folder = Normalize(modulePath);

                if (!Directory.Exists(folder) || SharpyProjectCompiler.IsUnderFolder(folder + "/", root + "/Assets"))
                {
                    continue;
                }

                // A module path can contain the whole Unity project, whose
                // Library/ holds this class's own copy and other packages'
                // sources; one inside it (Library/PackageCache/...) is meant.
                bool inLibrary = SharpyProjectCompiler.IsUnderFolder(folder + "/", root + "/Library");

                string[] found = Directory.GetFiles(folder, "*.spy", SearchOption.AllDirectories);
                Array.Sort(found, StringComparer.Ordinal);

                foreach (string file in found)
                {
                    string path = Normalize(file);

                    // Windows also matches "*.spy" against longer extensions.
                    if (!path.EndsWith(".spy", StringComparison.OrdinalIgnoreCase)
                        || SharpyProjectCompiler.IsUnderFolder(path, root + "/Assets")
                        || (!inLibrary && SharpyProjectCompiler.IsUnderFolder(path, root + "/Library")))
                    {
                        continue;
                    }

                    string asset = AssetsPrefix + path.Substring(folder.TrimEnd('/').Length + 1);

                    if (taken.Add(asset))
                    {
                        sources.files[asset] = path;
                    }
                }
            }

            return sources;
        }

        public bool Contains(string spyAsset)
        {
            return files.ContainsKey(spyAsset);
        }

        /// <summary>The file behind an asset path, stand-in or real.</summary>
        public string FullPath(string spyAsset)
        {
            return files.TryGetValue(spyAsset, out string path) ? path : root + "/" + spyAsset;
        }

        /// <summary>
        /// What a generated script's GUID derives from, in place of the .spy's
        /// own GUID, which a file Unity does not import has not got. The same
        /// on every machine.
        /// </summary>
        public static string GuidSource(string standInAsset)
        {
            return "module-path:" + standInAsset.Substring(AssetsPrefix.Length);
        }

        /// <summary>
        /// Replaces <paramref name="copyDir"/> with a copy of all the sources
        /// under one root, which is laid out like <c>Assets/</c>.
        /// </summary>
        public void CopyAll(string copyDir, IEnumerable<string> spyAssets)
        {
            if (Directory.Exists(copyDir))
            {
                Directory.Delete(copyDir, true);
            }

            foreach (string asset in spyAssets)
            {
                string target = copyDir + "/" + asset.Substring(AssetsPrefix.Length);
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                // Not File.Copy: it keeps a read-only flag, and the next
                // compile could not delete the copy.
                File.WriteAllBytes(target, File.ReadAllBytes(FullPath(asset)));
            }
        }

        /// <summary>
        /// The module paths as the copy has them: a folder inside
        /// <c>Assets/</c> moves with it, and one outside is merged into the
        /// source root, which sharpyc always searches.
        /// </summary>
        public List<string> ModulePathsInCopy(string copyDir, IEnumerable<string> modulePaths)
        {
            var result = new List<string>();
            string assetsDir = root + "/" + AssetsPrefix;

            foreach (string modulePath in modulePaths)
            {
                string folder = Normalize(modulePath) + "/";

                if (folder.StartsWith(assetsDir, StringComparison.OrdinalIgnoreCase))
                {
                    result.Add((copyDir + "/" + folder.Substring(assetsDir.Length)).TrimEnd('/'));
                }
            }

            return result;
        }

        /// <summary>
        /// Text from sharpyc ('/' separators) with every path in the copy
        /// replaced by the original's. <paramref name="copyDir"/> is as it is
        /// spelled in the text, <paramref name="projectPrefix"/> what an
        /// <c>Assets/...</c> path follows there: blank, or the root and '/'.
        /// </summary>
        public string ToOriginal(string text, string copyDir, string projectPrefix)
        {
            // sharpyc lowercases whole paths in some diagnostics (SPY0302).
            if (string.IsNullOrEmpty(text) || text.IndexOf(copyDir + "/", StringComparison.OrdinalIgnoreCase) < 0)
            {
                return text;
            }

            foreach (KeyValuePair<string, string> file in files)
            {
                text = text.Replace(
                    copyDir + "/" + file.Key.Substring(AssetsPrefix.Length),
                    file.Value,
                    StringComparison.OrdinalIgnoreCase);
            }

            return text.Replace(copyDir + "/", projectPrefix + AssetsPrefix, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Makes a diagnostic about the copy one about the original. Its path
        /// is relative to the project (<see cref="SharpyDiagnosticParser"/>),
        /// its message can hold full ones.
        /// </summary>
        public void PointAtOriginal(SharpyDiagnostic diagnostic, string projectRoot, string relativeCopyDir)
        {
            diagnostic.FilePath = ToOriginal(diagnostic.FilePath, relativeCopyDir, string.Empty);
            diagnostic.Message = ToOriginal(diagnostic.Message, projectRoot + "/" + relativeCopyDir, projectRoot + "/");
        }

        /// <summary>A warning with each stand-in asset path in it replaced by the file's path.</summary>
        public string NameOriginals(string warning)
        {
            foreach (KeyValuePair<string, string> file in files)
            {
                warning = warning.Replace(file.Key, file.Value);
            }

            return warning;
        }

        private static string Normalize(string path)
        {
            return Path.GetFullPath(path).Replace('\\', '/').TrimEnd('/');
        }
    }
}
