namespace Sharpy.Unity.Editor
{
    // Usings are inside the namespace so BCL names (Path, List, Math, ...) win
    // over same-named Sharpy.* root types from the referenced Sharpy.Core.dll.
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Text;
    using UnityEditor;
    using UnityEditor.Compilation;
    using UnityEngine;

    /// <summary>
    /// The one compile path. Every .spy under Assets/ is compiled as a single
    /// sharpyc project into a staging folder under Library/, and only a
    /// successful build is synced into the generated folder, so a failed build
    /// never touches Assets/.
    /// </summary>
    public static class SharpyProjectCompiler
    {
        // Project-relative. sharpyc also writes bin/ and obj/ here.
        internal const string LibraryFolder = "Library/Sharpy";
        internal const string ProjectFileName = "unity.spyproj";
        internal const string StagingFolderName = "emit";

        // Copies of all sources, used only with SharpyExternalSources.
        internal const string SourceCopyFolderName = "src";
        internal const string FingerprintFileName = "fingerprint";

        // The generated folder of the last successful sync.
        internal const string OutputPathFileName = "output-path";

        // Relative to the .spyproj's folder.
        internal const string SourceGlob = "../../Assets/**/*.spy";
        internal const string SourceRoot = "../../Assets";

        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

        private static bool compiling;
        private static bool compileRequested;

        /// <summary>
        /// Compiles every .spy and syncs the generated folder. Returns true when
        /// the generated folder is up to date: synced now, or already matching
        /// the stored fingerprint (skipped unless <paramref name="force"/>).
        /// False when nothing was synced (compile errors, no compiler, a
        /// compile already running).
        /// </summary>
        public static bool Compile(bool force = false)
        {
            return Compile(force, false);
        }

        // skipKnownFailure: the load/focus path, which must not re-run (and
        // re-log) a build that already failed on exactly these inputs.
        private static bool Compile(bool force, bool skipKnownFailure)
        {
            // The Refresh at the end imports the generated scripts, which runs
            // the asset postprocessor again inside this call. A .spy picked up
            // by that import is compiled once this pass is done.
            if (compiling)
            {
                compileRequested = true;
                return false;
            }

            compiling = true;

            try
            {
                bool result;
                int passes = 0;

                do
                {
                    compileRequested = false;
                    result = CompileAndSync(force, skipKnownFailure);
                }
                while (compileRequested && ++passes < 3);

                return result;
            }
            finally
            {
                compiling = false;
                EditorUtility.ClearProgressBar();
            }
        }

        private const string LastFailedFingerprintKey = "Sharpy.LastFailedFingerprint";

        // Whether this domain has logged the last failure's errors, or its skipping.
        private static bool failureReported;

        internal enum CompileDecision
        {
            Compile,
            UpToDate,
            KnownFailure,
        }

        /// <summary>
        /// Whether to run sharpyc. <paramref name="force"/> always compiles. The
        /// load/focus path (<paramref name="skipKnownFailure"/>) also skips
        /// inputs whose build already failed this session; any change to them
        /// (see <see cref="FailureKey"/>) means a new attempt.
        /// </summary>
        internal static CompileDecision Decide(
            bool force, bool upToDate, bool skipKnownFailure, string failureKey, string lastFailureKey)
        {
            if (force)
            {
                return CompileDecision.Compile;
            }

            if (upToDate)
            {
                return CompileDecision.UpToDate;
            }

            return skipKnownFailure && failureKey == lastFailureKey
                ? CompileDecision.KnownFailure
                : CompileDecision.Compile;
        }

        /// <summary>
        /// What a failed build is remembered by: its fingerprint (sources,
        /// settings, references, and the compiler, including whether it is
        /// installed); the timeout, which can turn a timeout into a success
        /// without any other input changing; and the assembly the generated C#
        /// compiles into, which the fingerprint leaves out (see
        /// <see cref="SharpyReferenceProvider.TakeOwnIdentity"/>) but whose
        /// hand-written C# a .spy can be waiting for.
        /// </summary>
        internal static string FailureKey(string fingerprint, int timeoutSeconds, string ownAssemblyIdentity)
        {
            return fingerprint + "|timeout=" + timeoutSeconds + "|own=" + ownAssemblyIdentity;
        }

        /// <summary>
        /// The compiler as the fingerprint sees it. The managed install is the
        /// pinned version by construction, once it is there. A custom compiler
        /// is asked for its version (<paramref name="askVersion"/>) when it exists.
        /// </summary>
        internal static string CompilerIdentity(
            string customCompilerPath, string compilerPath, bool exists, Func<string> askVersion)
        {
            if (string.IsNullOrWhiteSpace(customCompilerPath))
            {
                return "managed " + SharpyToolchain.Version + (exists ? "" : " (not installed)");
            }

            return exists ? askVersion() : "missing " + compilerPath;
        }

        private static bool CompileAndSync(bool force, bool skipKnownFailure)
        {
            SharpySettings.RefreshFromDiskIfChanged();
            var settings = SharpySettings.instance;

            string root = ProjectRoot();
            string generatedFolder = NormalizeFolder(settings.GeneratedOutputPath);
            List<string> spyAssets = FindSpyAssets(root);

            string folderProblem = SharpyGeneratedOwnership.Prepare(root, settings.GeneratedOutputPath, spyAssets);

            if (folderProblem != null)
            {
                Debug.LogError("[Sharpy] " + folderProblem);
                return false;
            }

            Dictionary<string, string> spyGuids = ResolveSpyGuids(root, spyAssets);

            // The sources outside Assets/ go by stand-in asset paths.
            List<string> modulePaths = ToAbsolute(root, settings.AdditionalModulePaths);
            SharpyExternalSources external = SharpyExternalSources.Find(root, modulePaths, spyAssets);
            var allSources = new List<string>(spyAssets);

            foreach (string asset in external.Assets)
            {
                allSources.Add(asset);
                spyGuids[asset] = ExternalGuid(external.FullPath(asset), asset, spyGuids.Values);
            }

            Func<string, string> latestBuild = LatestBuild(root);
            List<string> references = ToAbsolute(root, SharpyReferenceProvider.GetReferences(settings, latestBuild));

            string sourceCopy = root + "/" + LibraryFolder + "/" + SourceCopyFolderName;
            string ProjectText(List<string> referencePaths) => SharpyProjectFile.Build(
                settings.RootNamespace,
                new[] { external.Any ? SourceCopyFolderName + "/**/*.spy" : SourceGlob },
                external.Any ? external.ModulePathsInCopy.ConvertAll(path => sourceCopy + "/" + path) : modulePaths,
                referencePaths,
                external.Any ? SourceCopyFolderName : SourceRoot);

            string fingerprintPath = root + "/" + LibraryFolder + "/" + FingerprintFileName;
            string generatedDir = root + "/" + generatedFolder;
            Dictionary<string, string> referenceIdentities = SharpyReferenceProvider.Identities(
                references,
                EditorApplication.applicationContentsPath,
                Application.unityVersion,
                path => SharpyAssemblyMetadata.IdentityOnDisk(latestBuild(path)));
            string ownAssemblyIdentity = SharpyReferenceProvider.TakeOwnIdentity(
                referenceIdentities, OwnAssembly(generatedFolder));
            // With the references' usual paths: the assembly Unity publishes
            // after this compile is the one it read, so nothing is stale then.
            string fingerprint = SharpyFingerprint.Compute(
                ProjectText(references),
                CompilerVersion(settings),
                SyncSettings(settings, external),
                referenceIdentities,
                HashSources(external, allSources, spyGuids));

            bool upToDate = !force && SharpyFingerprint.IsUpToDate(
                File.Exists(fingerprintPath) ? File.ReadAllText(fingerprintPath) : null,
                fingerprint,
                path => File.Exists(generatedDir + "/" + path));

            string failureKey = FailureKey(fingerprint, settings.CompilerTimeoutSeconds, ownAssemblyIdentity);

            switch (Decide(force, upToDate, skipKnownFailure, failureKey, SessionState.GetString(LastFailedFingerprintKey, "")))
            {
                case CompileDecision.UpToDate:
                    return true;
                case CompileDecision.KnownFailure:
                    // Once per domain reload: Unity can have cleared the
                    // Console since the errors were logged.
                    if (!failureReported)
                    {
                        failureReported = true;
                        Debug.LogWarning(
                            "[Sharpy] The last compile of the .spy files failed, and none of the inputs Sharpy tracks "
                            + "has changed since, so it was not repeated. The generated C# is still that of the last successful "
                            + "compile. Use Assets > Sharpy > Recompile All to see the errors again.");
                    }

                    return false;
            }

            var staged = new Dictionary<string, string>();

            string projectText = ProjectText(references.ConvertAll(path => latestBuild(path)));

            if (LogUnavailable(external)
                || (NeedsCompiler(allSources) && !BuildProject(root, settings, projectText, allSources, external, staged)))
            {
                // Includes a missing compiler or a timeout (-1): retrying those
                // on every focus would block the editor each time. Installing
                // the compiler or changing the timeout changes the key.
                SessionState.SetString(LastFailedFingerprintKey, failureKey);
                failureReported = true;
                return false;
            }

            SessionState.EraseString(LastFailedFingerprintKey);

            var warnings = MissingOutputWarnings(allSources, staged.Keys);
            Dictionary<string, string> scriptClasses = SharpyScriptClasses.Find(staged, IsUnityObjectType, warnings);
            Dictionary<string, string> paths = SharpyGeneratedFolderManager.GeneratedRelativePaths(
                staged.Keys, scriptClasses, warnings);

            foreach (string warning in warnings)
            {
                Debug.LogWarning(external.NameOriginals(warning));
            }

            var files = new List<SharpyGeneratedFile>();

            foreach (KeyValuePair<string, string> entry in staged)
            {
                spyGuids.TryGetValue(entry.Key, out string spyGuid);

                files.Add(new SharpyGeneratedFile
                {
                    RelativePath = paths[entry.Key],
                    // Paths stay absolute: Unity resolves a relative #line path
                    // against the generated .cs's own folder, in its error
                    // messages and in stack traces alike. It shows absolute
                    // paths inside the project as Assets/... anyway.
                    Content = external.ToOriginal(
                        SharpyLineDirectives.Rewrite(entry.Value, null, settings.SourceMappedErrors), sourceCopy, root + "/"),
                    // Tied to the .spy, not to the script's path or name, so
                    // scene references survive a regenerate, a fresh clone, a
                    // move or a class rename.
                    MetaGuid = spyGuid == null ? null : SharpyGeneratedMeta.GuidFor(spyGuid),
                });
            }

            string outputPathFile = root + "/" + LibraryFolder + "/" + OutputPathFileName;
            string previousFolder = File.Exists(outputPathFile) ? File.ReadAllText(outputPathFile).Trim() : null;
            bool retired = false;

            // The same Refresh that imports the new folder's scripts removes the
            // old folder's, so no compile sees both.
            if (IsOutputFolderChange(previousFolder, generatedFolder)
                && SharpyGeneratedOwnership.CheckPath(root, previousFolder, spyAssets) == null)
            {
                retired = SharpyGeneratedOwnership.Retire(SharpyGeneratedOwnership.FullPath(root, previousFolder));
            }

            SharpySyncResult sync = SharpyGeneratedSync.Sync(generatedDir, files);

            // Only after a successful sync: a failed compile keeps the old
            // fingerprint (or none), so the next check tries again.
            Directory.CreateDirectory(root + "/" + LibraryFolder);
            File.WriteAllText(outputPathFile, generatedFolder + "\n", Utf8NoBom);
            File.WriteAllText(
                fingerprintPath,
                SharpyFingerprint.Format(fingerprint, files.ConvertAll(file => file.RelativePath)),
                Utf8NoBom);

            bool stdlibInstalled = IsStdlibInstalled(CompilationPipeline.GetPrecompiledAssemblyPaths(
                CompilationPipeline.PrecompiledAssemblySources.UserAssembly));

            foreach (string warning in StdlibWarnings(staged, stdlibInstalled))
            {
                Debug.LogWarning(external.NameOriginals(warning));
            }

            if (sync.Changed || retired)
            {
                AssetDatabase.Refresh();
            }

            return true;
        }

        // A sync without the folder's sources would delete their scripts.
        private static bool LogUnavailable(SharpyExternalSources external)
        {
            foreach (string folder in external.Missing)
            {
                Debug.LogError($"[Sharpy] The Additional Module Path {folder} does not exist, so nothing was compiled. "
                    + "Restore the folder, or remove it in Project Settings > Sharpy.");
            }

            foreach (string folder in external.Unreadable)
            {
                Debug.LogError($"[Sharpy] Could not read {folder}, which is in an Additional Module Path, so nothing was compiled.");
            }

            return external.Missing.Count + external.Unreadable.Count > 0;
        }

        // The file sharpyc reads for a reference: one answer per path for the
        // whole compile, so the fingerprint is of what sharpyc is given.
        private static Func<string, string> LatestBuild(string root)
        {
            // Unity may be writing its build folder.
            if (EditorApplication.isCompiling)
            {
                return path => path;
            }

            int target = (int)EditorUserBuildSettings.activeBuildTarget;
            bool debug = CompilationPipeline.codeOptimization == CodeOptimization.Debug;

            return Remember(path =>
            {
                string name = Path.GetFileNameWithoutExtension(path);

                // An assembly that was removed can still have an old build.
                return name.StartsWith("Assembly-CSharp", StringComparison.OrdinalIgnoreCase)
                    || CompilationPipeline.GetAssemblyDefinitionFilePathFromAssemblyName(name) != null
                        ? SharpyLatestBuild.Find(root, path, target, debug)
                        : path;
            });
        }

        internal static Func<string, string> Remember(Func<string, string> find)
        {
            var known = new Dictionary<string, string>(StringComparer.Ordinal);

            return path =>
            {
                if (!known.TryGetValue(path, out string result))
                {
                    result = find(path);
                    known[path] = result;
                }

                return result;
            };
        }

        /// <summary>
        /// What the GUID of a generated script derives from for a .spy outside
        /// Assets/: the GUID in its .meta (a package in Packages/, another Unity
        /// project), or its stand-in path when it has none, or one that
        /// another source has too (a folder copied with its .meta files).
        /// </summary>
        internal static string ExternalGuid(string path, string standInAsset, ICollection<string> taken)
        {
            return File.Exists(path + ".meta")
                && SharpyGeneratedMeta.TryReadGuid(File.ReadAllText(path + ".meta"), out string guid)
                && !taken.Contains(guid)
                    ? guid
                    : SharpyExternalSources.GuidSource(standInAsset);
        }

        // Writes the .spyproj, runs sharpyc into a clean staging folder, logs
        // its diagnostics, and on success reads the staged C# keyed by .spy asset.
        private static bool BuildProject(
            string root,
            SharpySettings settings,
            string projectText,
            ICollection<string> spyAssets,
            SharpyExternalSources external,
            Dictionary<string, string> staged)
        {
            SharpyBinaryDownloader.EnsureVersionChecked();
            SharpyCompilerBridge.WarnOnNamespaceCollision(settings.RootNamespace);

            // Absolute and spelled from `root`: sharpyc prints diagnostic paths
            // as it was given them, and the parser strips exactly this prefix.
            string libraryDir = root + "/" + LibraryFolder;
            string projectFile = libraryDir + "/" + ProjectFileName;
            string stagingDir = libraryDir + "/" + StagingFolderName;

            Directory.CreateDirectory(libraryDir);
            WriteIfChanged(projectFile, projectText);

            // A failed build (exit 2) can leave files behind.
            if (Directory.Exists(stagingDir))
            {
                Directory.Delete(stagingDir, true);
            }

            if (external.Any)
            {
                external.CopyAll(libraryDir + "/" + SourceCopyFolderName, spyAssets);
            }

            if (!Application.isBatchMode)
            {
                EditorUtility.DisplayProgressBar("Sharpy", $"Compiling {spyAssets.Count} .spy file(s)...", 0.5f);
            }

            CompileResult result = SharpyCompilerBridge.CompileProject(projectFile, stagingDir, root);
            Dictionary<string, string> sources = SourceStems(spyAssets);

            foreach (SharpyDiagnostic diagnostic in result.Diagnostics)
            {
                external.PointAtOriginal(diagnostic, root, LibraryFolder + "/" + SourceCopyFolderName);
                SharpyDiagnosticLog.Log(diagnostic);
            }

            string hint = FailureHint(result.ExitCode, result.Stdout, result.Stderr);

            if (hint != null)
            {
                Debug.LogWarning(hint);
            }

            if (!ShouldSync(result.ExitCode))
            {
                return false;
            }

            if (!Directory.Exists(stagingDir))
            {
                return true;
            }

            foreach (string path in Directory.GetFiles(stagingDir, "*.cs", SearchOption.AllDirectories))
            {
                string stagedPath = path.Substring(stagingDir.Length + 1).Replace('\\', '/');
                string spyAsset = FindStagedSource(stagedPath, sources);

                if (spyAsset == null)
                {
                    Debug.LogError(UnmappedStagingMessage(stagedPath, spyAssets, settings.GeneratedOutputPath));
                    return false;
                }

                staged[spyAsset] = File.ReadAllText(path);
            }

            return true;
        }

        /// <summary>
        /// The hint for a failed run, or null: a compiler too old for
        /// <c>--no-deps</c>, else the reference hint (see
        /// <see cref="SharpyReferenceProvider.HintFor"/>). A successful run is
        /// never hinted, whatever its output says.
        /// </summary>
        internal static string FailureHint(int exitCode, string stdout, string stderr)
        {
            if (exitCode == 0)
            {
                return null;
            }

            string output = stderr + "\n" + stdout;

            if (output.Contains("Unrecognized command or argument '--no-deps'"))
            {
                return "[Sharpy] This sharpyc is older than 0.23.0, which this package needs (`project --no-deps`). "
                    + "Point Project Settings > Sharpy > Custom Compiler Path at sharpyc 0.23.0 or newer, "
                    + "or clear it to use the managed compiler.";
            }

            return SharpyReferenceProvider.HintFor(output);
        }

        // Folder names sharpyc's source glob skips (CrashBundleWriter.NonSourceSegments).
        private static readonly string[] SkippedSegments = { "bin", "obj", ".sharpy-crash" };

        /// <summary>
        /// .spy assets by path without extension, which is how a staged .cs
        /// names its source: Greeting.SPY is staged as Greeting.cs, like greeting.spy.
        /// </summary>
        internal static Dictionary<string, string> SourceStems(IEnumerable<string> spyAssets)
        {
            var stems = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (string spy in spyAssets)
            {
                stems[Path.ChangeExtension(spy, null)] = spy;
            }

            return stems;
        }

        /// <summary>The .spy a staged .cs came from, or null.</summary>
        internal static string FindStagedSource(string stagedRelativePath, Dictionary<string, string> sourceStems)
        {
            string stem = Path.ChangeExtension(SharpyGeneratedFolderManager.StagedToSpyAsset(stagedRelativePath), null);
            return sourceStems.TryGetValue(stem, out string spy) ? spy : null;
        }

        /// <summary>
        /// The error for a staged .cs that maps to no .spy. Only a flat layout
        /// (a staged file at the top while sources sit in folders) is the
        /// 0.21.0's way of writing; anything else is not a version problem.
        /// </summary>
        internal static string UnmappedStagingMessage(string stagedPath, IEnumerable<string> spyAssets, string generatedOutputPath)
        {
            bool sourcesInFolders = false;

            foreach (string spy in spyAssets)
            {
                sourcesInFolders |= spy.Substring("Assets/".Length).IndexOf('/') >= 0;
            }

            string unchanged = $"Generated files in {generatedOutputPath} were left as they were.";

            if (stagedPath.IndexOf('/') < 0 && sourcesInFolders)
            {
                return $"[Sharpy] sharpyc wrote \"{stagedPath}\" at the top of its output instead of mirroring the "
                    + "source folders. This package needs a sharpyc whose `project --emit-cs-to` mirrors the source "
                    + "tree (0.22.0 or newer). " + unchanged;
            }

            return $"[Sharpy] sharpyc wrote \"{stagedPath}\", which matches no .spy under Assets/. " + unchanged;
        }

        /// <summary>
        /// One warning per .spy that a successful build produced no C# for.
        /// sharpyc silently skips sources under a folder named bin, obj or
        /// .sharpy-crash; the plugin counts them.
        /// </summary>
        internal static List<string> MissingOutputWarnings(IEnumerable<string> spyAssets, ICollection<string> stagedSources)
        {
            var warnings = new List<string>();

            foreach (string spy in spyAssets)
            {
                if (stagedSources.Contains(spy))
                {
                    continue;
                }

                string skipped = null;

                foreach (string segment in spy.Split('/'))
                {
                    foreach (string name in SkippedSegments)
                    {
                        if (string.Equals(segment, name, StringComparison.OrdinalIgnoreCase))
                        {
                            skipped = segment;
                        }
                    }
                }

                warnings.Add(skipped != null
                    ? $"[Sharpy] {spy} was not compiled: sharpyc skips sources under a folder named \"{skipped}\" "
                        + "(it treats bin, obj and .sharpy-crash as build output). Move it to another folder."
                    : $"[Sharpy] {spy} was not compiled: sharpyc produced no C# for it.");
            }

            return warnings;
        }

        /// <summary>sharpyc rejects a project with no source files.</summary>
        internal static bool NeedsCompiler(ICollection<string> spyAssets)
        {
            return spyAssets.Count > 0;
        }

        /// <summary>
        /// 0 is the only success. 1 (Sharpy errors), 2 (generated C# does not
        /// compile), 3 (internal compiler error) and -1 (no compiler, timeout)
        /// all leave the generated folder as it was.
        /// </summary>
        internal static bool ShouldSync(int exitCode)
        {
            return exitCode == 0;
        }

        /// <summary>Whether Sharpy.Stdlib.dll is among the project's own precompiled assemblies.</summary>
        internal static bool IsStdlibInstalled(IEnumerable<string> precompiledAssemblyPaths)
        {
            foreach (string path in precompiledAssemblyPaths)
            {
                if (string.Equals(Path.GetFileName(path), "Sharpy.Stdlib.dll", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// One warning per .spy whose generated C# needs stdlib modules, unless
        /// Sharpy.Stdlib.dll is installed. sharpyc compiles against its own
        /// copy, so without this Unity only reports CS0246/CS0234 in the
        /// generated code.
        /// </summary>
        internal static List<string> StdlibWarnings(IDictionary<string, string> generatedBySpy, bool stdlibInstalled)
        {
            var warnings = new List<string>();

            if (stdlibInstalled)
            {
                return warnings;
            }

            var spyAssets = new List<string>(generatedBySpy.Keys);
            spyAssets.Sort(StringComparer.Ordinal);

            foreach (string spy in spyAssets)
            {
                List<string> modules = SharpyStdlibDetector.FindModules(generatedBySpy[spy]);

                if (modules.Count > 0)
                {
                    warnings.Add(SharpyStdlibDetector.FormatWarning(spy, modules));
                }
            }

            return warnings;
        }

        /// <summary>
        /// Whether the generated folder moved since the last successful sync,
        /// so the old one must be emptied. Folders compare ignoring case, as
        /// Unity's asset paths do.
        /// </summary>
        internal static bool IsOutputFolderChange(string previousFolder, string currentFolder)
        {
            string previous = NormalizeFolder(previousFolder);
            return previous.Length > 0
                && !string.Equals(previous, NormalizeFolder(currentFolder), StringComparison.OrdinalIgnoreCase);
        }

        internal static string NormalizeFolder(string folder)
        {
            return (folder ?? string.Empty).Trim().Replace('\\', '/').TrimEnd('/');
        }

        /// <summary>
        /// Whether <paramref name="path"/> lies in <paramref name="folder"/>,
        /// with either slash and ignoring case, as Unity's asset paths do.
        /// </summary>
        internal static bool IsUnderFolder(string path, string folder)
        {
            return path.Replace('\\', '/').StartsWith(NormalizeFolder(folder) + "/", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// The assembly Unity compiles the generated scripts into, e.g.
        /// "Assembly-CSharp.dll", or that of an asmdef over the folder.
        /// </summary>
        internal static string OwnAssembly(string generatedFolder)
        {
            return CompilationPipeline.GetAssemblyNameFromScriptPath(generatedFolder + "/Generated.cs");
        }

        /// <summary>
        /// Compiles when anything the output depends on changed since the last
        /// successful compile: a .spy edited outside Unity while it was not
        /// focused, SharpySettings.asset edited on disk, a new compiler at the
        /// custom path, a referenced script assembly Unity has just rebuilt.
        /// Runs on editor load and when the editor regains focus.
        /// </summary>
        internal static void CompileIfStale()
        {
            SharpySettings.RefreshFromDiskIfChanged();

            // A compile ends in a script recompile and domain reload.
            if (!SharpySettings.instance.AutoCompileOnSave
                || EditorApplication.isPlayingOrWillChangePlaymode
                || EditorApplication.isCompiling
                || EditorApplication.isUpdating)
            {
                return;
            }

            Compile(force: false, skipKnownFailure: true);
        }

        private const string CompilerVersionKeyPrefix = "Sharpy.CompilerVersion:";

        // A custom compiler is asked once per session, and again when its
        // binary changes.
        private static string CompilerVersion(SharpySettings settings)
        {
            string path = SharpyCompilerBridge.GetCompilerPath();

            return CompilerIdentity(settings.CustomCompilerPath, path, File.Exists(path), () => CustomCompilerVersion(path));
        }

        private static string CustomCompilerVersion(string path)
        {
            string stamp = path + "|" + File.GetLastWriteTimeUtc(path).Ticks + "|";
            string cached = SessionState.GetString(CompilerVersionKeyPrefix + path, "");

            if (cached.StartsWith(stamp, StringComparison.Ordinal))
            {
                return cached.Substring(stamp.Length);
            }

            string version = SharpyCompilerBridge.GetCompilerVersion();
            SessionState.SetString(CompilerVersionKeyPrefix + path, stamp + version);
            return version;
        }

        // Settings the sync applies after sharpyc, which the spyproj does not hold.
        private static string SyncSettings(SharpySettings settings, SharpyExternalSources external)
        {
            string text = $"{NormalizeFolder(settings.GeneratedOutputPath)}|sourceMappedErrors={settings.SourceMappedErrors}";

            // A failed compile is tried again once the folder is there.
            foreach (string folder in external.Missing)
            {
                text += "|missing=" + folder;
            }

            foreach (string folder in external.Unreadable)
            {
                text += "|unreadable=" + folder;
            }

            return text;
        }

        // A .spy's GUID is part of its entry: a GUID that only appears after
        // this sync (the .spy was not importable yet) changes the fingerprint,
        // and the next pass writes the deterministic .meta.
        private static Dictionary<string, string> HashSources(
            SharpyExternalSources external, IEnumerable<string> spyAssets, Dictionary<string, string> spyGuids)
        {
            var hashes = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (string spy in spyAssets)
            {
                spyGuids.TryGetValue(spy, out string guid);
                string path = external.FullPath(spy);
                string content = SharpyFingerprint.Hash(File.ReadAllBytes(path));

                // The generated C# names a file outside Assets/ by its path.
                hashes[spy] = SharpyFingerprint.SourceEntry(external.Contains(spy) ? content + " " + path : content, guid);
            }

            return hashes;
        }

        // A .spy written to disk but not imported yet (a focus check that runs
        // before Unity's own refresh, a script that writes sources) has no
        // GUID; its generated script would get a random one that scenes could
        // start referencing. Importing it first gives it its .meta.
        private static Dictionary<string, string> ResolveSpyGuids(string root, IEnumerable<string> spyAssets)
        {
            var guids = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (string spy in spyAssets)
            {
                string guid = SpyGuid(root, spy);

                if (guid == null)
                {
                    AssetDatabase.ImportAsset(spy, ImportAssetOptions.ForceSynchronousImport);
                    guid = SpyGuid(root, spy);
                }

                if (guid != null)
                {
                    guids[spy] = guid;
                }
            }

            return guids;
        }

        // The AssetDatabase knows every imported .spy; the .meta on disk
        // covers one it has not imported yet (batch mode, a fresh clone).
        private static string SpyGuid(string root, string spyAsset)
        {
            string guid = AssetDatabase.AssetPathToGUID(spyAsset);

            if (!string.IsNullOrEmpty(guid))
            {
                return guid;
            }

            string metaPath = root + "/" + spyAsset + ".meta";

            return File.Exists(metaPath) && SharpyGeneratedMeta.TryReadGuid(File.ReadAllText(metaPath), out guid)
                ? guid
                : null;
        }

        // A base class from a package or plugin (e.g. a NetworkBehaviour).
        private static bool IsUnityObjectType(string fullName)
        {
            foreach (System.Reflection.Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type type = assembly.GetType(fullName, false);

                if (type != null)
                {
                    return typeof(MonoBehaviour).IsAssignableFrom(type)
                        || typeof(ScriptableObject).IsAssignableFrom(type);
                }
            }

            return false;
        }

        // Unity's working directory is the project root.
        internal static string ProjectRoot()
        {
            return Directory.GetCurrentDirectory().Replace('\\', '/').TrimEnd('/');
        }

        // Every .spy under Assets/ as a sorted, project-relative asset path:
        // the same set the spyproj's glob gives sharpyc.
        internal static List<string> FindSpyAssets(string root)
        {
            var result = new List<string>();
            string assetsDir = root + "/Assets";

            if (!Directory.Exists(assetsDir))
            {
                return result;
            }

            foreach (string path in Directory.GetFiles(assetsDir, "*.spy", SearchOption.AllDirectories))
            {
                // Windows also matches "*.spy" against longer extensions.
                if (path.EndsWith(".spy", StringComparison.OrdinalIgnoreCase))
                {
                    result.Add("Assets/" + path.Substring(assetsDir.Length + 1).Replace('\\', '/'));
                }
            }

            result.Sort(StringComparer.Ordinal);
            return result;
        }

        // sharpyc resolves relative paths against the .spyproj's folder; the
        // settings mean the project root.
        private static List<string> ToAbsolute(string root, IEnumerable<string> paths)
        {
            var result = new List<string>();

            foreach (string path in paths)
            {
                if (string.IsNullOrWhiteSpace(path))
                {
                    continue;
                }

                string trimmed = path.Trim();
                result.Add(Path.IsPathRooted(trimmed) ? trimmed : Path.GetFullPath(Path.Combine(root, trimmed)));
            }

            return result;
        }

        private static void WriteIfChanged(string path, string text)
        {
            if (File.Exists(path) && File.ReadAllText(path) == text)
            {
                return;
            }

            File.WriteAllText(path, text, Utf8NoBom);
        }
    }
}
