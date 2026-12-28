namespace Sharpy.Unity.Editor
{
    // Usings are inside the namespace so BCL names (Path, List, Math, ...) win
    // over same-named Sharpy.* root types from the referenced Sharpy.Core.dll.
    using System;
    using System.Globalization;
    using System.IO;
    using System.Text.RegularExpressions;

    /// <summary>
    /// Finds the newest build of a script assembly. Unity compiles into
    /// <c>Library/Bee/artifacts/&lt;target&gt;&lt;hash&gt;E[Dev][Dbg].dag/</c> and
    /// copies the result to <c>Library/ScriptAssemblies/</c>, where the
    /// references point. When a script fails to compile, an assembly that did
    /// compile can be left in the first place only. That script can be the C#
    /// generated from a .spy, still calling the old version of a method; then
    /// sharpyc has to see the new assembly to replace it (#14). File system only.
    /// </summary>
    internal static class SharpyLatestBuild
    {
        internal const string ScriptAssembliesFolder = "Library/ScriptAssemblies";
        internal const string ArtifactsFolder = "Library/Bee/artifacts";

        // The build target's number, then "00b0aE.dag" or "00b0aEDbg.dag";
        // a player build has P for E.
        private static readonly Regex EditorBuildFolder = new Regex(
            @"^(-?\d+)[0-9a-f]{5}E(?:Dev)?(Dbg)?\.dag$",
            RegexOptions.CultureInvariant);

        /// <summary>
        /// The full path of the newest build of the script assembly at
        /// <paramref name="path"/>: <paramref name="path"/> itself unless Unity
        /// has a newer one it has not copied there. Any other path is returned
        /// as it is.
        /// </summary>
        /// <param name="root">Unity project root.</param>
        /// <param name="buildTarget">The active build target's number: another target's build can differ.</param>
        /// <param name="debug">Whether Unity builds scripts for debugging, which also has its own folder.</param>
        public static string Find(string root, string path, int buildTarget, bool debug)
        {
            string published = Path.GetFullPath(Path.Combine(root, path)).Replace('\\', '/');
            string artifacts = root + "/" + ArtifactsFolder;

            if (!SharpyProjectCompiler.IsUnderFolder(published, root + "/" + ScriptAssembliesFolder)
                || !Directory.Exists(artifacts))
            {
                return path;
            }

            string name = Path.GetFileName(published);
            string newest = path;
            DateTime newestTime = File.Exists(published) ? File.GetLastWriteTimeUtc(published) : DateTime.MinValue;

            foreach (string folder in Directory.GetDirectories(artifacts))
            {
                Match match = EditorBuildFolder.Match(Path.GetFileName(folder));

                if (!match.Success
                    || match.Groups[1].Value != buildTarget.ToString(CultureInfo.InvariantCulture)
                    || match.Groups[2].Success != debug)
                {
                    continue;
                }

                // Unity copies the post-processed one when there is one. It is
                // written after the compiler's, so it is also the newer.
                foreach (string candidate in new[] { folder + "/" + name, folder + "/post-processed/" + name })
                {
                    if (File.Exists(candidate) && File.GetLastWriteTimeUtc(candidate) > newestTime)
                    {
                        newest = candidate;
                        newestTime = File.GetLastWriteTimeUtc(candidate);
                    }
                }
            }

            return newest;
        }
    }
}
