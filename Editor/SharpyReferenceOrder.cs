namespace Sharpy.Unity.Editor
{
    // Usings are inside the namespace so BCL names (Path, List, Math, ...) win
    // over same-named Sharpy.* root types from the referenced Sharpy.Core.dll.
    using System;
    using System.Collections.Generic;
    using System.IO;

    /// <summary>
    /// Orders references so each comes after the assemblies it references.
    /// sharpyc loads them in the order given, and one loaded before its
    /// dependency breaks the compile (sharpy#2322, seen with sharpyc 0.26.0):
    /// UnityEngine.IMGUIModule before UnityEngine.TextRenderingModule gives
    /// SPY0220 "Cannot assign type 'Font' to 'Font'", and a script assembly
    /// before a module its public API uses gives SPY0909.
    /// </summary>
    internal static class SharpyReferenceOrder
    {
        // By path, for as long as the file stays the same: a compile check runs
        // on every editor focus, and the modules add up to about 10 MB.
        private static readonly Dictionary<string, (DateTime Written, long Length, List<string> Names)> Cache =
            new Dictionary<string, (DateTime Written, long Length, List<string> Names)>(StringComparer.Ordinal);

        /// <summary>
        /// <paramref name="paths"/> with dependencies first. Deterministic, and
        /// otherwise in the given order, so the .spyproj text only changes when
        /// the references do.
        /// </summary>
        /// <param name="dependenciesOf">
        /// The simple names of the assemblies the one at a path references;
        /// names outside <paramref name="paths"/> are ignored.
        /// </param>
        public static List<string> Sort(IReadOnlyList<string> paths, Func<string, IEnumerable<string>> dependenciesOf)
        {
            var positions = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < paths.Count; i++)
            {
                positions.TryAdd(Path.GetFileNameWithoutExtension(paths[i]), i);
            }

            var visited = new HashSet<string>(StringComparer.Ordinal);
            var result = new List<string>();

            void Visit(string path)
            {
                // Also ends a cycle, which then keeps the order it was entered in.
                if (!visited.Add(path))
                {
                    return;
                }

                // In the given order, not the DLL's: a C# compiler lists
                // references by first use, so moving a member reorders them.
                var dependencies = new SortedSet<int>();

                foreach (string name in dependenciesOf(path))
                {
                    if (positions.TryGetValue(name, out int position))
                    {
                        dependencies.Add(position);
                    }
                }

                foreach (int position in dependencies)
                {
                    Visit(paths[position]);
                }

                result.Add(path);
            }

            foreach (string path in paths)
            {
                Visit(path);
            }

            return result;
        }

        /// <summary>
        /// The names a DLL on disk references; none for a file that is missing,
        /// locked or not a managed DLL, which then keeps its place.
        /// </summary>
        public static List<string> DependenciesOnDisk(string path)
        {
            try
            {
                var file = new FileInfo(path);

                if (!Cache.TryGetValue(path, out var entry)
                    || entry.Written != file.LastWriteTimeUtc
                    || entry.Length != file.Length)
                {
                    entry = (file.LastWriteTimeUtc, file.Length,
                        SharpyAssemblyMetadata.ReferencedAssemblies(File.ReadAllBytes(path)));
                    Cache[path] = entry;
                }

                return entry.Names;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return new List<string>();
            }
        }
    }
}
