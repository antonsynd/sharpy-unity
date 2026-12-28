namespace Sharpy.Unity.Editor
{
    // Usings are inside the namespace so BCL names (Path, List, Math, ...) win
    // over same-named Sharpy.* root types from the referenced Sharpy.Core.dll.
    using UnityEditor;
    using UnityEditor.Compilation;
    using UnityEngine;

    /// <summary>
    /// Picks up edits made outside the editor (#12): when the editor loads or
    /// regains focus, re-reads SharpySettings.asset and recompiles if the
    /// fingerprint of sources, settings, references and compiler changed.
    /// Checks the same after Unity failed to compile the C# scripts.
    /// </summary>
    [InitializeOnLoad]
    internal static class SharpySettingsReloader
    {
        static SharpySettingsReloader()
        {
            EditorApplication.focusChanged += OnFocusChanged;

            // Batch runs compile through imports or SharpyBatch.GenerateAll.
            if (!Application.isBatchMode)
            {
                EditorApplication.delayCall += SharpyProjectCompiler.CompileIfStale;
                CheckAfterFailedBuilds();
            }
        }

        // A successful build of the C# scripts ends in a domain reload, which
        // checks anyway. A failed one can still have rebuilt an assembly a .spy
        // calls, and wait for the C# generated from that .spy to change (#14).
        internal static void CheckAfterFailedBuilds()
        {
            CompilationPipeline.compilationFinished += _ => EditorApplication.delayCall += CompileAfterFailedBuild;
        }

        private static void CompileAfterFailedBuild()
        {
            if (EditorUtility.scriptCompilationFailed)
            {
                SharpyProjectCompiler.CompileIfStale();
            }
        }

        private static void OnFocusChanged(bool focused)
        {
            if (focused)
            {
                SharpyProjectCompiler.CompileIfStale();
            }
        }
    }
}
