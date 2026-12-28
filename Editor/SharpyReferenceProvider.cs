namespace Sharpy.Unity.Editor
{
    // Usings are inside the namespace so BCL names (Path, List, Math, ...) win
    // over same-named Sharpy.* root types from the referenced Sharpy.Core.dll.
    using System;
    using System.Collections.Generic;
    using System.IO;
    using UnityEditor;
    using UnityEditor.Compilation;

    /// <summary>
    /// Derives the assembly references sharpyc compiles against from Unity's
    /// own compilation setup, so nothing machine-specific is serialized.
    /// </summary>
    public static class SharpyReferenceProvider
    {
        // Assemblies sharpyc cannot load (sharpy#2182: one unloadable type
        // aborts the whole compile with ReflectionTypeLoadException), matched
        // by file name without extension. Checked against sharpyc 0.21.0 and
        // Unity 6000.3, then sharpyc 0.26.0 and Unity 6000.7:
        //   UnityEngine.TextCoreTextEngineModule — "Could not load type
        //     'UnityEngine.TextCore.Text.FontAsset' ... the format is invalid"
        //   UnityEngine.UIElementsModule, UnityEngine.UI — the same failure,
        //     through their dependency on the module above
        //   nunit.framework (com.unity.test-framework's net40 build) — "Could
        //     not load type 'System.Web.UI.ICallbackEventHandler'"
        //   UnityEngine.LocalizationRuntimeModule (Unity 6000.7, sharpyc
        //     0.26.0) — "GenericArguments[0], 'UnityEngine.AudioClip', on
        //     'Unity.Localization.LocalizedAsset`1[TObject]' violates the
        //     constraint of type parameter 'TObject'"
        //   Unity.CompilationPipeline.Common (in Managed/UnityEngine/ on 6000.7;
        //     not a player reference, but the engine-module fallback can list
        //     it) — "Could not load file or assembly 'Mono.Cecil'"
        // The core libraries are here too: sharpyc compiles against its own
        // .NET runtime, and a second System.Object makes every predefined type
        // undefined (SPY0910 for both netstandard.dll and the .NET Framework
        // profile's mscorlib.dll).
        internal static readonly string[] BuiltInDenylist =
        {
            "UnityEngine.TextCoreTextEngineModule",
            "UnityEngine.UIElementsModule",
            "UnityEngine.UI",
            "nunit.framework",
            "UnityEngine.LocalizationRuntimeModule",
            "Unity.CompilationPipeline.Common",
            "netstandard",
            "mscorlib",
        };

        // Unity's own BCL (NetStandard facades, the .NET Framework profile's
        // reference assemblies) duplicates what sharpyc's runtime already
        // provides: the .NET Framework System.dll / System.Core.dll give
        // CS0433 "type exists in both" for Uri, HashSet<T>, LinkedList<T>.
        // BCLExtensions (Unity 6000.7, in Assembly-CSharp's references) holds
        // netstandard2.1 builds of BCL packages; its
        // System.Configuration.ConfigurationManager needs
        // System.Security.Permissions, which neither Unity nor sharpyc ships,
        // and sharpyc aborts on it (SPY0909, sharpy#2182).
        private static readonly string[] BclDirectoryNames =
        {
            "NetStandard",
            "UnityReferenceAssemblies",
            "MonoBleedingEdge",
            "BCLExtensions",
        };

        /// <summary>
        /// The references for a project compile: the derived Unity references
        /// when <see cref="SharpySettings.AutoUnityReferences"/> is on, then
        /// <see cref="SharpySettings.AdditionalReferences"/>, moved where needed
        /// so each comes after the assemblies it references
        /// (<see cref="SharpyReferenceOrder"/>). Derived paths are absolute.
        /// </summary>
        public static List<string> GetReferences(SharpySettings settings)
        {
            return GetReferences(settings, path => path);
        }

        /// <param name="latestBuild">
        /// The file to read for a reference (<see cref="SharpyLatestBuild"/>);
        /// the result still holds the reference's own path.
        /// </param>
        internal static List<string> GetReferences(SharpySettings settings, Func<string, string> latestBuild)
        {
            return GetReferences(
                settings.AutoUnityReferences, settings.ReferenceDenylist, settings.AdditionalReferences, latestBuild);
        }

        internal static List<string> GetReferences(
            bool autoUnityReferences,
            IEnumerable<string> userDenylist,
            IEnumerable<string> additionalReferences,
            Func<string, string> latestBuild)
        {
            var references = autoUnityReferences
                ? DeriveUnityReferences(userDenylist, latestBuild)
                : new List<string>();

            foreach (string extra in additionalReferences)
            {
                // Trimmed here, not only by the compiler: the sort opens the file.
                if (!string.IsNullOrWhiteSpace(extra) && !references.Contains(extra.Trim()))
                {
                    references.Add(extra.Trim());
                }
            }

            return SharpyReferenceOrder.Sort(
                references, path => SharpyAssemblyMetadata.DependenciesOnDisk(latestBuild(path)));
        }

        /// <summary>
        /// What tells one build of each reference from the next, by path: the
        /// Unity version for the assemblies that ship with the editor,
        /// <paramref name="identityOf"/> for every other one. A script assembly
        /// is rebuilt at the same path (#14).
        /// </summary>
        /// <param name="editorContentsPath"><c>EditorApplication.applicationContentsPath</c>.</param>
        internal static Dictionary<string, string> Identities(
            IEnumerable<string> references,
            string editorContentsPath,
            string unityVersion,
            Func<string, string> identityOf)
        {
            var identities = new Dictionary<string, string>();

            foreach (string path in references)
            {
                identities[path] = SharpyProjectCompiler.IsUnderFolder(path, editorContentsPath)
                    ? unityVersion
                    : identityOf(path);
            }

            return identities;
        }

        /// <summary>
        /// Removes from <paramref name="identities"/> the assembly the generated
        /// C# compiles into, and returns its identity (null when it is not a
        /// reference, as Assembly-CSharp never is). With an asmdef over the
        /// generated folder it is a compile's output as well as an input: in
        /// the fingerprint, every sync would start a second compile.
        /// </summary>
        /// <param name="ownAssembly">CompilationPipeline.GetAssemblyNameFromScriptPath of a generated script.</param>
        internal static string TakeOwnIdentity(Dictionary<string, string> identities, string ownAssembly)
        {
            string ownName = StripDllExtension(ownAssembly ?? string.Empty);

            foreach (string path in identities.Keys)
            {
                if (string.Equals(StripDllExtension(Path.GetFileName(path)), ownName, StringComparison.OrdinalIgnoreCase))
                {
                    identities.Remove(path, out string identity);
                    return identity;
                }
            }

            return null;
        }

        /// <summary>
        /// Unity's references with everything sharpyc cannot use removed,
        /// regardless of <see cref="SharpySettings.AutoUnityReferences"/>.
        /// </summary>
        public static List<string> DeriveUnityReferences(IEnumerable<string> userDenylist)
        {
            return DeriveUnityReferences(userDenylist, path => path);
        }

        private static List<string> DeriveUnityReferences(
            IEnumerable<string> userDenylist, Func<string, string> latestBuild)
        {
            var editorDependent = EditorDependentAssemblyPaths();
            var usable = new List<string>();

            foreach (string path in ExcludePackageScriptAssemblies(
                Collect(), CompilationPipeline.GetAssemblyDefinitionFilePathFromAssemblyName))
            {
                if (!editorDependent.Contains(path))
                {
                    usable.Add(path);
                }
            }

            return Filter(ExistingOnly(usable, path => File.Exists(latestBuild(path))), userDenylist);
        }

        /// <summary>
        /// Drops paths with no file behind them. From sharpy 0.23.0 a missing
        /// reference fails the whole compile (SPY0305); a script assembly that
        /// Assembly-CSharp lists can be unbuilt yet (fresh clone, editor load).
        /// Additional References are not filtered: a missing one is the user's
        /// to fix, and sharpyc names it.
        /// </summary>
        internal static List<string> ExistingOnly(IEnumerable<string> paths, Func<string, bool> exists)
        {
            var result = new List<string>();

            foreach (string path in paths)
            {
                if (exists(path))
                {
                    result.Add(path);
                }
            }

            return result;
        }

        /// <summary>
        /// Unfiltered, absolute reference paths: the player
        /// <c>Assembly-CSharp</c>'s references, or, when the project has no
        /// <c>Assembly-CSharp</c> yet (only .spy scripts), Unity's engine
        /// assemblies plus the plugins imported for the active build target.
        /// </summary>
        public static List<string> Collect()
        {
            foreach (Assembly assembly in CompilationPipeline.GetAssemblies(AssembliesType.Player))
            {
                if (assembly.name == "Assembly-CSharp")
                {
                    return ToAbsolute(assembly.allReferences);
                }
            }

            // Not GetPrecompiledAssemblyPaths(UserAssembly): it lists the
            // plugins the editor loads, including editor-only ones that abort
            // sharpyc (collab-proxy's unityplastic.dll and log4netPlastic.dll,
            // com.unity.analytics' Unity.Analytics.Tracker.dll), and misses
            // player-only ones (Newtonsoft.Json's AOT build).
            var playerPlugins = new HashSet<string>();

            foreach (PluginImporter importer in PluginImporter.GetImporters(EditorUserBuildSettings.activeBuildTarget))
            {
                playerPlugins.Add(importer.assetPath);
            }

            var plugins = new List<PluginEntry>();

            foreach (PluginImporter importer in PluginImporter.GetAllImporters())
            {
                plugins.Add(new PluginEntry(
                    FileUtil.GetPhysicalPath(importer.assetPath),
                    importer.isNativePlugin,
                    playerPlugins.Contains(importer.assetPath)));
            }

            return ToAbsolute(FallbackReferences(
                CompilationPipeline.GetPrecompiledAssemblyPaths(
                    CompilationPipeline.PrecompiledAssemblySources.UnityEngine),
                plugins));
        }

        internal readonly struct PluginEntry
        {
            public readonly string Path;
            public readonly bool IsNative;
            public readonly bool ForPlayer;

            public PluginEntry(string path, bool isNative, bool forPlayer)
            {
                Path = path;
                IsNative = isNative;
                ForPlayer = forPlayer;
            }
        }

        /// <summary>
        /// The references a player script would get without an
        /// Assembly-CSharp to ask: the engine assemblies, then every managed
        /// plugin imported for the player. Editor-only plugins are left out.
        /// </summary>
        internal static List<string> FallbackReferences(
            IEnumerable<string> engineAssemblies,
            IEnumerable<PluginEntry> plugins)
        {
            var result = new List<string>(engineAssemblies);

            foreach (PluginEntry plugin in plugins)
            {
                if (plugin.ForPlayer
                    && !plugin.IsNative
                    && plugin.Path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                {
                    result.Add(plugin.Path);
                }
            }

            return result;
        }

        // Script assemblies come back as "Library/ScriptAssemblies/x.dll";
        // sharpyc resolves relative paths against the .spyproj's folder.
        // Unity's working directory is the project root.
        internal static List<string> ToAbsolute(IEnumerable<string> paths)
        {
            var result = new List<string>();

            foreach (string path in paths)
            {
                result.Add(Path.GetFullPath(path));
            }

            return result;
        }

        /// <summary>
        /// Removes the plugin's own assemblies, Assembly-CSharp itself, editor
        /// assemblies, Unity's BCL, and denylisted names; drops duplicates and
        /// keeps order. Denylist entries match the file name with or without
        /// ".dll", ignoring case.
        /// </summary>
        public static List<string> Filter(IEnumerable<string> paths, IEnumerable<string> userDenylist)
        {
            var denied = new HashSet<string>(BuiltInDenylist, StringComparer.OrdinalIgnoreCase);

            if (userDenylist != null)
            {
                foreach (string entry in userDenylist)
                {
                    if (!string.IsNullOrWhiteSpace(entry))
                    {
                        denied.Add(StripDllExtension(entry.Trim()));
                    }
                }
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var result = new List<string>();

            foreach (string path in paths)
            {
                if (string.IsNullOrWhiteSpace(path))
                {
                    continue;
                }

                string name = StripDllExtension(Path.GetFileName(path));

                // sharpyc brings its own Sharpy.Core; a second copy (and the
                // plugin's Sharpy.Unity.* assemblies) would be ambiguous.
                if (name.StartsWith("Sharpy.", StringComparison.OrdinalIgnoreCase)
                    // The generated code compiles into Assembly-CSharp itself;
                    // Assembly-CSharp-firstpass (Plugins/, Standard Assets/) is
                    // a normal dependency of it and stays.
                    || string.Equals(name, "Assembly-CSharp", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("Assembly-CSharp-Editor", StringComparison.OrdinalIgnoreCase)
                    // Player code cannot use editor assemblies; they only come
                    // from the precompiled fallback, and UnityEditor.CoreModule
                    // crashes sharpyc ("Access is denied", sharpy#2182).
                    || name.StartsWith("UnityEditor.", StringComparison.OrdinalIgnoreCase)
                    || denied.Contains(name)
                    || IsInBclDirectory(path)
                    || !seen.Add(path))
                {
                    continue;
                }

                result.Add(path);
            }

            return result;
        }

        /// <summary>
        /// Drops script assemblies built from an asmdef under <c>Packages/</c>
        /// (UnityEngine.UI, Unity.InputSystem, the Purchasing and Services
        /// assemblies, ...). sharpyc cannot bind their UnityEngine.* references
        /// outside Unity's Managed folder (sharpy#2182): with Unity's default
        /// 6000.3 packages, UnityEngine.SpatialTracking,
        /// UnityEngine.Purchasing.Codeless/.Stores,
        /// Unity.Services.Core.Components and Unity.Analytics.DataPrivacy fail
        /// with "Could not load file or assembly 'UnityEngine.CoreModule'" and
        /// Unity.Multiplayer.Center.Common with SPY0909, so every compile after
        /// Assembly-CSharp first exists would fail. Project asmdefs (under
        /// Assets/) stay. Precompiled plugins have no asmdef and are not
        /// touched. A package API is still usable by naming its DLL in
        /// Additional References, which is not filtered.
        /// </summary>
        /// <param name="asmdefPathForAssemblyName">
        /// CompilationPipeline.GetAssemblyDefinitionFilePathFromAssemblyName,
        /// or null-returning for an assembly with no asmdef.
        /// </param>
        internal static List<string> ExcludePackageScriptAssemblies(
            IEnumerable<string> paths,
            Func<string, string> asmdefPathForAssemblyName)
        {
            var result = new List<string>();

            foreach (string path in paths)
            {
                string asmdef = asmdefPathForAssemblyName(Path.GetFileNameWithoutExtension(path));

                if (asmdef == null
                    || !asmdef.Replace('\\', '/').StartsWith("Packages/", StringComparison.OrdinalIgnoreCase))
                {
                    result.Add(path);
                }
            }

            return result;
        }

        /// <summary>
        /// A hint for a failed compile whose output shows sharpyc could not
        /// load a referenced assembly (sharpy#2182), or null. The failing
        /// assembly is not named reliably (the message names the dependency it
        /// could not resolve), so the hint says where to remove it.
        /// </summary>
        public static string HintFor(string compilerOutput)
        {
            if (string.IsNullOrEmpty(compilerOutput))
            {
                return null;
            }

            bool typeLoadFailure = compilerOutput.Contains("Unable to load one or more of the requested types");

            // SPY0909 is any internal compiler error; only an assembly-load one is ours.
            bool loadIce = compilerOutput.Contains("SPY0909")
                && (compilerOutput.Contains("Could not load file or assembly")
                    || compilerOutput.Contains("Could not load type"));

            if (!typeLoadFailure && !loadIce)
            {
                return null;
            }

            return "[Sharpy] sharpyc could not load one of the referenced assemblies (sharpy#2182). "
                + "If you added it under Project Settings > Sharpy > Additional References, remove it; "
                + "if it is a derived reference, add its name to the Reference Denylist there.";
        }

        /// <summary>
        /// Full paths of the assemblies loaded in this editor that reference a
        /// UnityEditor assembly. Package assemblies under
        /// <c>Library/ScriptAssemblies</c> are their editor builds even in the
        /// player reference list; one that needs UnityEditor.CoreModule
        /// (Unity.InputSystem, Unity.TextMeshPro, ...) aborts sharpyc, which
        /// cannot load UnityEditor.CoreModule either (sharpy#2182).
        /// </summary>
        internal static HashSet<string> EditorDependentAssemblyPaths()
        {
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (System.Reflection.Assembly loaded in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (loaded.IsDynamic || string.IsNullOrEmpty(loaded.Location))
                {
                    continue;
                }

                foreach (System.Reflection.AssemblyName reference in loaded.GetReferencedAssemblies())
                {
                    if (reference.Name.StartsWith("UnityEditor", StringComparison.Ordinal))
                    {
                        paths.Add(Path.GetFullPath(loaded.Location));
                        break;
                    }
                }
            }

            return paths;
        }

        private static bool IsInBclDirectory(string path)
        {
            string[] segments = path.Split('/', '\\');

            // The last segment is the file name.
            for (int i = 0; i < segments.Length - 1; i++)
            {
                foreach (string bcl in BclDirectoryNames)
                {
                    if (string.Equals(segments[i], bcl, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static string StripDllExtension(string fileName)
        {
            return fileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                ? fileName.Substring(0, fileName.Length - 4)
                : fileName;
        }
    }
}
