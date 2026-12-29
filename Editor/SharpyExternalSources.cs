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
    /// and refuses sources outside the source root, so a project with such a
    /// path is compiled from a copy of <c>Assets/</c> that also has each of the
    /// folders, as <c>External/&lt;folder name&gt;/</c>, and names that as the module
    /// path. The rest of the compile knows <c>Shared/pkg/helper.spy</c> by its
    /// stand-in asset path, <c>Assets/External/Shared/pkg/helper.spy</c>. File
    /// system only.
    /// </summary>
    internal sealed class SharpyExternalSources
    {
        private const string AssetsPrefix = "Assets/";
        internal const string CopiesFolder = "External/";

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

        /// <summary>Whether the project has to be compiled from the copy.</summary>
        public bool Any => files.Count > 0;

        /// <summary>The module paths, in order, relative to the copy's root.</summary>
        public List<string> ModulePathsInCopy { get; } = new List<string>();

        /// <summary>Module paths outside <c>Assets/</c> that do not exist.</summary>
        public List<string> Missing { get; } = new List<string>();

        /// <summary>Folders that exist but could not be read.</summary>
        public List<string> Unreadable { get; } = new List<string>();

        // Tools~/check.py has a port of this and of AddFiles: change both.
        /// <summary>Every .spy under the module paths outside <c>Assets/</c>.</summary>
        /// <param name="root">Unity project root, '/' separators, no trailing one.</param>
        /// <param name="modulePaths">Absolute folders.</param>
        /// <param name="spyAssets">The .spy files under <c>Assets/</c>, as asset paths.</param>
        public static SharpyExternalSources Find(
            string root, IEnumerable<string> modulePaths, IEnumerable<string> spyAssets)
        {
            var sources = new SharpyExternalSources(root);
            List<string> folders = new List<string>(modulePaths).ConvertAll(Normalize);
            var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var assets = new List<string>(spyAssets);

            foreach (string folder in folders)
            {
                if (IsIn(folder, root + "/Assets") || names.ContainsKey(folder))
                {
                    continue;
                }

                if (!Directory.Exists(folder))
                {
                    sources.Missing.Add(folder);
                }
                else if (Outermost(folder, folders, root) == folder)
                {
                    names[folder] = UnusedName(folder, names.Values, assets);
                    sources.AddFiles(folder, AssetsPrefix + names[folder]);
                }
            }

            foreach (string folder in folders)
            {
                if (IsIn(folder, root + "/Assets"))
                {
                    sources.ModulePathsInCopy.Add(folder.Substring(root.Length + "/Assets".Length).TrimStart('/'));
                    continue;
                }

                // One inside another is a second way to import the same
                // modules, not a second copy of them.
                string outermost = Outermost(folder, folders, root);

                if (names.TryGetValue(outermost, out string name))
                {
                    sources.ModulePathsInCopy.Add(name + folder.Substring(outermost.Length));
                }
            }

            return sources;
        }

        // The module path outside Assets/ that already covers the folder. One
        // around the project does not cover its Library/ (see AddFiles).
        private static string Outermost(string folder, List<string> folders, string root)
        {
            string result = folder;

            foreach (string other in folders)
            {
                if (SharpyProjectCompiler.IsUnderFolder(result, other)
                    && !IsIn(other, root + "/Assets")
                    && (IsIn(other, root + "/Library") || !IsIn(folder, root + "/Library")))
                {
                    result = other;
                }
            }

            return result;
        }

        // External/Shared, or External/Shared_2 when that is taken by another
        // module path or a folder in Assets/.
        private static string UnusedName(string folder, ICollection<string> used, List<string> assets)
        {
            string baseName = CopiesFolder + FolderName(folder);
            string name = baseName;

            for (int i = 2; IsUsed(name, used, assets); i++)
            {
                name = baseName + "_" + i;
            }

            return name;
        }

        // Not Path.GetFileName: on .NET Core it is blank for "//server/share".
        internal static string FolderName(string folder)
        {
            string name = folder.Substring(folder.LastIndexOf('/') + 1);
            return name.Length == 0 || name.EndsWith(":") ? "Root" : name;
        }

        private static bool IsUsed(string name, ICollection<string> used, List<string> assets)
        {
            foreach (string other in used)
            {
                if (string.Equals(other, name, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return assets.Exists(asset => SharpyProjectCompiler.IsUnderFolder(asset, AssetsPrefix + name));
        }

        private void AddFiles(string folder, string standInFolder)
        {
            string[] found;
            string[] subfolders;

            try
            {
                found = Directory.GetFiles(folder + "/", "*.spy");
                subfolders = Directory.GetDirectories(folder + "/");
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException)
            {
                Unreadable.Add(folder);
                return;
            }

            foreach (string file in found)
            {
                string name = Path.GetFileName(file);

                // Windows also matches "*.spy" against longer extensions.
                if (file.EndsWith(".spy", StringComparison.OrdinalIgnoreCase) && !IsHidden(name))
                {
                    files[standInFolder + "/" + name] = folder + "/" + name;
                }
            }

            // A Unity project's Library/ holds copies: packages, and this class's own.
            bool isThisProject = string.Equals(folder, root, StringComparison.OrdinalIgnoreCase);
            bool isUnityProject = isThisProject || Directory.Exists(folder + "/ProjectSettings");

            foreach (string subfolder in subfolders)
            {
                string name = Path.GetFileName(subfolder);

                if (IsHidden(name)
                    || (isUnityProject && string.Equals(name, "Library", StringComparison.OrdinalIgnoreCase))
                    || (isThisProject && string.Equals(name, "Assets", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                AddFiles(folder + "/" + name, standInFolder + "/" + name);
            }
        }

        // As in Assets/, where Unity ignores them: .git, an editor's lock file
        // (.#helper.spy), macOS's ._helper.spy.
        private static bool IsHidden(string name)
        {
            return name.StartsWith(".", StringComparison.Ordinal);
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
        /// What a generated script's GUID derives from when the .spy has no
        /// .meta file: its stand-in path, the same on every machine.
        /// </summary>
        public static string GuidSource(string standInAsset)
        {
            return "module-path:" + standInAsset.Substring((AssetsPrefix + CopiesFolder).Length);
        }

        /// <summary>
        /// Replaces <paramref name="copyDir"/> with a copy of all the sources
        /// under one root, laid out by their asset paths.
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

        private static bool IsIn(string path, string folder)
        {
            return SharpyProjectCompiler.IsUnderFolder(path + "/", folder);
        }

        private static string Normalize(string path)
        {
            return Path.GetFullPath(path).Replace('\\', '/').TrimEnd('/');
        }
    }
}
