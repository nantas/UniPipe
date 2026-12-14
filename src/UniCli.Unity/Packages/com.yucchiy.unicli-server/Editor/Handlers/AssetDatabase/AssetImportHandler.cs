using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace UniCli.Server.Editor.Handlers
{
    [Module("Assets")]
    public sealed class AssetImportHandler : CommandHandler<AssetImportRequest, AssetImportResponse>
    {
        public override string CommandName => "AssetDatabase.Import";
        public override string Description => "Reimport an asset, batch of assets, or refresh the AssetDatabase";

        protected override ValueTask<AssetImportResponse> ExecuteAsync(AssetImportRequest request, CancellationToken cancellationToken)
        {
            var hasExplicitPaths = RawRequestData != null
                ? HasTopLevelJsonKey(RawRequestData, "paths")
                : request.paths != null;

            var hasPathsItems = request.paths != null && request.paths.Length > 0;
            var hasSinglePath = !string.IsNullOrEmpty(request.path);

            if (hasExplicitPaths && !hasPathsItems)
            {
                var emptyBatchResponse = new AssetImportResponse
                {
                    path = "",
                    paths = Array.Empty<string>(),
                    importedCount = 0,
                    failedCount = 0,
                    results = Array.Empty<AssetImportResult>(),
                    refreshed = false
                };
                throw new CommandFailedException("paths must not be empty when specified", emptyBatchResponse);
            }

            if (hasExplicitPaths && hasSinglePath)
            {
                var conflictResponse = new AssetImportResponse
                {
                    path = "",
                    paths = Array.Empty<string>(),
                    importedCount = 0,
                    failedCount = 0,
                    results = Array.Empty<AssetImportResult>(),
                    refreshed = false
                };
                throw new CommandFailedException("Cannot specify both 'path' and 'paths' in AssetDatabase.Import", conflictResponse);
            }

            if (hasPathsItems)
            {
                return new ValueTask<AssetImportResponse>(ExecuteBatchImport(request, cancellationToken));
            }

            if (!hasSinglePath)
            {
                AssetDatabase.Refresh();
                return new ValueTask<AssetImportResponse>(new AssetImportResponse
                {
                    path = "",
                    refreshed = true
                });
            }

            var options = request.forceUpdate
                ? ImportAssetOptions.ForceUpdate
                : ImportAssetOptions.Default;

            AssetDatabase.ImportAsset(request.path, options);

            return new ValueTask<AssetImportResponse>(new AssetImportResponse
            {
                path = request.path,
                importedCount = 1,
                refreshed = true
            });
        }

        private static AssetImportResponse ExecuteBatchImport(AssetImportRequest request, CancellationToken cancellationToken)
        {
            var batchOptions = request.forceUpdate
                ? ImportAssetOptions.ForceUpdate
                : ImportAssetOptions.Default;

            var count = request.paths.Length;
            var results = new AssetImportResult[count];
            var normalizedPaths = new string[count];
            var isFolderFlags = new bool[count];
            var queuedIndices = new List<int>(count);
            var loggedErrors = new List<string>();

            void OnLogMessage(string condition, string stackTrace, LogType type)
            {
                if (type == LogType.Error || type == LogType.Exception)
                    loggedErrors.Add(condition ?? "");
            }

            Application.logMessageReceived += OnLogMessage;
            try
            {
                AssetDatabase.StartAssetEditing();
                try
                {
                    for (var i = 0; i < count; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        var rawPath = request.paths[i];
                        if (string.IsNullOrWhiteSpace(rawPath))
                        {
                            results[i] = new AssetImportResult
                            {
                                path = rawPath ?? "",
                                success = false,
                                error = "Path is empty"
                            };
                            continue;
                        }

                        var normalized = rawPath.Replace('\\', '/');
                        normalizedPaths[i] = normalized;

                        if (!TryValidateAssetPath(normalized, out var isFolder, out var validationError))
                        {
                            results[i] = new AssetImportResult
                            {
                                path = rawPath,
                                success = false,
                                error = validationError
                            };
                            continue;
                        }

                        isFolderFlags[i] = isFolder;

                        try
                        {
                            AssetDatabase.ImportAsset(normalized, batchOptions);
                            queuedIndices.Add(i);
                        }
                        catch (Exception ex)
                        {
                            results[i] = new AssetImportResult
                            {
                                path = rawPath,
                                success = false,
                                error = ex.Message
                            };
                        }
                    }
                }
                finally
                {
                    AssetDatabase.StopAssetEditing();
                }
            }
            finally
            {
                Application.logMessageReceived -= OnLogMessage;
            }

            var importedPaths = new List<string>(queuedIndices.Count);
            var importedCount = 0;
            var failedCount = 0;

            for (var i = 0; i < count; i++)
            {
                if (results[i] != null)
                {
                    if (!results[i].success)
                        failedCount++;
                    continue;
                }

                var rawPath = request.paths[i];
                var normalized = normalizedPaths[i];
                var verified = VerifyImportedAsset(normalized, isFolderFlags[i], queuedIndices.Count, loggedErrors, out var verifyError);

                if (verified)
                {
                    importedPaths.Add(rawPath);
                    importedCount++;
                    results[i] = new AssetImportResult
                    {
                        path = rawPath,
                        success = true,
                        error = ""
                    };
                }
                else
                {
                    failedCount++;
                    results[i] = new AssetImportResult
                    {
                        path = rawPath,
                        success = false,
                        error = verifyError
                    };
                }
            }

            var response = new AssetImportResponse
            {
                path = "",
                paths = importedPaths.ToArray(),
                importedCount = importedCount,
                failedCount = failedCount,
                results = results,
                refreshed = importedCount > 0
            };

            if (failedCount > 0)
            {
                throw new CommandFailedException(
                    $"Batch import completed with {failedCount} failure(s) ({importedCount} succeeded)",
                    response);
            }

            return response;
        }

        internal static bool TryValidateAssetPath(string normalizedPath, out bool isFolder, out string error)
        {
            isFolder = false;

            if (normalizedPath == "Assets" || normalizedPath.StartsWith("Assets/", StringComparison.Ordinal))
            {
                if (Directory.Exists(normalizedPath))
                {
                    isFolder = true;
                    error = "";
                    return true;
                }

                if (File.Exists(normalizedPath))
                {
                    error = "";
                    return true;
                }

                error = $"Asset path not found: {normalizedPath}";
                return false;
            }

            if (normalizedPath == "Packages" || normalizedPath.StartsWith("Packages/", StringComparison.Ordinal))
            {
                if (Directory.Exists(normalizedPath))
                {
                    isFolder = true;
                    error = "";
                    return true;
                }

                if (File.Exists(normalizedPath))
                {
                    error = "";
                    return true;
                }

                var packageInfo = UnityEditor.PackageManager.PackageInfo.FindForAssetPath(normalizedPath);
                if (packageInfo != null && !string.IsNullOrEmpty(packageInfo.resolvedPath))
                {
                    var parts = normalizedPath.Split(new[] { '/' }, 3);
                    if (parts.Length == 2 && Directory.Exists(packageInfo.resolvedPath))
                    {
                        isFolder = true;
                        error = "";
                        return true;
                    }

                    if (parts.Length == 3)
                    {
                        var physicalPath = Path.Combine(packageInfo.resolvedPath, parts[2]);
                        if (Directory.Exists(physicalPath))
                        {
                            isFolder = true;
                            error = "";
                            return true;
                        }

                        if (File.Exists(physicalPath))
                        {
                            error = "";
                            return true;
                        }
                    }
                }

                error = $"Package asset path not found: {normalizedPath}";
                return false;
            }

            error = $"Unsupported asset path root (must start with Assets/ or Packages/): {normalizedPath}";
            return false;
        }

        private static bool VerifyImportedAsset(
            string normalizedPath,
            bool isFolder,
            int queuedCount,
            List<string> loggedErrors,
            out string error)
        {
            foreach (var logError in loggedErrors)
            {
                if (!string.IsNullOrEmpty(logError) && logError.IndexOf(normalizedPath, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    error = logError;
                    return false;
                }
            }

            if (queuedCount == 1 && loggedErrors.Count > 0)
            {
                error = loggedErrors[0];
                return false;
            }

            var guid = AssetDatabase.AssetPathToGUID(normalizedPath);
            if (string.IsNullOrEmpty(guid))
            {
                error = $"Asset not registered in AssetDatabase after import: {normalizedPath}";
                return false;
            }

            if (isFolder)
            {
                if (!AssetDatabase.IsValidFolder(normalizedPath))
                {
                    error = $"Folder not valid in AssetDatabase after import: {normalizedPath}";
                    return false;
                }

                error = "";
                return true;
            }

            if (AssetImporter.GetAtPath(normalizedPath) == null)
            {
                error = $"AssetImporter not found after import: {normalizedPath}";
                return false;
            }

            error = "";
            return true;
        }

        internal static bool HasTopLevelJsonKey(string json, string targetKey)
        {
            if (string.IsNullOrWhiteSpace(json) || string.IsNullOrEmpty(targetKey))
                return false;

            var depth = 0;
            var i = 0;
            var len = json.Length;

            while (i < len)
            {
                var c = json[i];
                if (c == '"')
                {
                    var start = i + 1;
                    i++;
                    var escaped = false;
                    while (i < len)
                    {
                        var ch = json[i];
                        if (escaped)
                        {
                            escaped = false;
                        }
                        else if (ch == '\\')
                        {
                            escaped = true;
                        }
                        else if (ch == '"')
                        {
                            break;
                        }
                        i++;
                    }

                    var end = i;
                    i++; // skip closing quote

                    if (depth == 1)
                    {
                        var j = i;
                        while (j < len && char.IsWhiteSpace(json[j])) j++;
                        if (j < len && json[j] == ':')
                        {
                            var key = json.Substring(start, end - start);
                            if (string.Equals(key, targetKey, StringComparison.Ordinal))
                                return true;
                        }
                    }

                    continue;
                }

                if (c == '{') depth++;
                else if (c == '}') depth--;
                i++;
            }

            return false;
        }
    }

    [Serializable]
    public class AssetImportRequest
    {
        public string path = "";
        public string[] paths;
        public bool forceUpdate;
    }

    [Serializable]
    public class AssetImportResponse
    {
        public string path;
        public string[] paths;
        public int importedCount;
        public int failedCount;
        public AssetImportResult[] results;
        public bool refreshed;
    }

    [Serializable]
    public class AssetImportResult
    {
        public string path;
        public bool success;
        public string error;
    }
}
