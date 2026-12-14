using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;

namespace UniCli.Server.Editor
{
    /// <summary>
    /// Subscribes the event stream to the editor transitions a client would otherwise poll for.
    ///
    /// Registered from <c>[InitializeOnLoad]</c> rather than from the server, so the record is
    /// complete even across the window where the server is being rebuilt — a domain reload is
    /// precisely when a client is most in the dark, and it is also when the server is not there to
    /// notice anything.
    /// </summary>
    [InitializeOnLoad]
    internal static class EditorEventSources
    {
        static EditorEventSources()
        {
            // Import workers load every editor assembly too. Nothing here would leak out of one --
            // SessionState is per process -- but a worker would spend its life recording events
            // nobody can read, and subscribing to its log stream besides. The bootstrap already
            // stands down in workers for the same reason; this is the fork's other entry point.
            if (AssetDatabase.IsAssetImportWorkerProcess())
                return;

            CompilationPipeline.compilationStarted -= OnCompilationStarted;
            CompilationPipeline.compilationStarted += OnCompilationStarted;
            CompilationPipeline.compilationFinished -= OnCompilationFinished;
            CompilationPipeline.compilationFinished += OnCompilationFinished;
            CompilationPipeline.assemblyCompilationFinished -= OnAssemblyCompilationFinished;
            CompilationPipeline.assemblyCompilationFinished += OnAssemblyCompilationFinished;

            AssemblyReloadEvents.beforeAssemblyReload -= OnBeforeAssemblyReload;
            AssemblyReloadEvents.beforeAssemblyReload += OnBeforeAssemblyReload;

            EditorApplication.playModeStateChanged -= OnPlayModeStateChanged;
            EditorApplication.playModeStateChanged += OnPlayModeStateChanged;

            Application.logMessageReceivedThreaded -= OnLogMessage;
            Application.logMessageReceivedThreaded += OnLogMessage;

            // Reaching the static constructor after a reload *is* the "reloaded" event: the domain
            // that would have raised afterAssemblyReload no longer exists to do it.
            if (SessionState.GetBool(ReloadPendingKey, false))
            {
                SessionState.SetBool(ReloadPendingKey, false);
                EditorEventStream.Publish("domain.reloaded", "Assemblies reloaded; the editor is running new code.");
            }
        }

        private const string ReloadPendingKey = "UniCli.EditorEventSources.ReloadPending";
        internal const int MaxCompileFinishedErrors = 50;

        private static readonly object s_CompileLock = new();
        private static readonly List<CompileFinishedError> s_CompileErrors = new();
        private static readonly List<string> s_FailedAssemblies = new();
        private static int s_TotalErrorCount;
        private static int s_TotalWarningCount;

        private static void OnCompilationStarted(object _)
        {
            ResetCompileCycle();
            EditorEventStream.Publish("compile.started", "Script compilation started.");
        }

        private static void OnCompilationFinished(object _)
        {
            var dataJson = SnapshotAndResetCompileCycleJson();
            EditorEventStream.Publish("compile.finished", "Script compilation finished.", dataJson);
        }

        private static void OnAssemblyCompilationFinished(string assemblyPath, CompilerMessage[] messages)
        {
            var assembly = System.IO.Path.GetFileNameWithoutExtension(assemblyPath);
            RecordAssemblyMessages(assembly, messages, out var errors, out var firstError);

            if (errors == 0)
                return;

            // Only failures: a client wants to know an assembly did not build, not that the other
            // forty did. The compile.finished event still marks the end of the whole run.
            EditorEventStream.Publish(
                "compile.failed",
                $"{assembly} failed to compile with {errors} error(s).",
                EditorEventStream.Json(("assembly", assembly), ("errors", errors.ToString()), ("first", firstError)));
        }

        internal static void ResetCompileCycle()
        {
            lock (s_CompileLock)
            {
                s_CompileErrors.Clear();
                s_FailedAssemblies.Clear();
                s_TotalErrorCount = 0;
                s_TotalWarningCount = 0;
            }
        }

        internal static void RecordAssemblyMessages(
            string assembly,
            CompilerMessage[] messages,
            out int assemblyErrors,
            out string firstError)
        {
            assemblyErrors = 0;
            firstError = "";
            var assemblyWarnings = 0;

            lock (s_CompileLock)
            {
                foreach (var message in messages ?? Array.Empty<CompilerMessage>())
                {
                    if (message.type == CompilerMessageType.Error)
                    {
                        assemblyErrors++;
                        s_TotalErrorCount++;
                        if (assemblyErrors == 1)
                            firstError = message.message ?? "";

                        if (s_CompileErrors.Count < MaxCompileFinishedErrors)
                        {
                            s_CompileErrors.Add(new CompileFinishedError
                            {
                                assembly = assembly ?? "",
                                file = message.file ?? "",
                                line = message.line,
                                column = message.column,
                                message = message.message ?? ""
                            });
                        }
                    }
                    else if (message.type == CompilerMessageType.Warning)
                    {
                        assemblyWarnings++;
                        s_TotalWarningCount++;
                    }
                }

                if (assemblyErrors > 0 && !string.IsNullOrEmpty(assembly) && !s_FailedAssemblies.Contains(assembly))
                    s_FailedAssemblies.Add(assembly);
            }
        }

        internal static string SnapshotAndResetCompileCycleJson()
        {
            CompileFinishedData payload;
            lock (s_CompileLock)
            {
                payload = new CompileFinishedData
                {
                    errorCount = s_TotalErrorCount,
                    warningCount = s_TotalWarningCount,
                    truncated = s_TotalErrorCount > MaxCompileFinishedErrors,
                    failedAssemblies = s_FailedAssemblies.ToArray(),
                    errors = s_CompileErrors.ToArray()
                };

                s_CompileErrors.Clear();
                s_FailedAssemblies.Clear();
                s_TotalErrorCount = 0;
                s_TotalWarningCount = 0;
            }

            return JsonUtility.ToJson(payload);
        }

        private static void OnBeforeAssemblyReload()
        {
            SessionState.SetBool(ReloadPendingKey, true);
            EditorEventStream.Publish("domain.reloading",
                "Assemblies are about to reload; in-memory state is being discarded.");
        }

        private static void OnPlayModeStateChanged(PlayModeStateChange change)
            => EditorEventStream.Publish("playmode.changed", $"Play mode: {change}.",
                EditorEventStream.Json(("change", change.ToString())));

        private static void OnLogMessage(string condition, string stackTrace, LogType type)
        {
            // Errors only. Ordinary logs would evict the state transitions this stream exists for,
            // and Console.GetLog already serves the full record.
            if (type != LogType.Error && type != LogType.Exception && type != LogType.Assert)
                return;

            EditorEventStream.Publish("log.error", condition ?? "",
                EditorEventStream.Json(("type", type.ToString())));
        }
    }

    [Serializable]
    internal sealed class CompileFinishedError
    {
        public string assembly;
        public string file;
        public int line;
        public int column;
        public string message;
    }

    [Serializable]
    internal sealed class CompileFinishedData
    {
        public int errorCount;
        public int warningCount;
        public bool truncated;
        public string[] failedAssemblies;
        public CompileFinishedError[] errors;
    }
}
