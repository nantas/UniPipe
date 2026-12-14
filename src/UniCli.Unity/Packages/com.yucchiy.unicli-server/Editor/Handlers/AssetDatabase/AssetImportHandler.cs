using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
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
            var preResults = new AssetImportResult[count];
            var normalizedPaths = new string[count];
            var isFolderFlags = new bool[count];
            var queuedFlags = new bool[count];
            var loggedErrors = new List<string>();

            void OnLogMessage(string condition, string stackTrace, LogType type)
            {
                if (type == LogType.Error || type == LogType.Exception)
                    loggedErrors.Add(string.IsNullOrWhiteSpace(condition) ? "(empty error log)" : condition);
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
                            preResults[i] = new AssetImportResult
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
                            preResults[i] = new AssetImportResult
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
                            queuedFlags[i] = true;
                        }
                        catch (Exception ex)
                        {
                            preResults[i] = new AssetImportResult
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

            var response = ResolveBatchResults(
                request.paths,
                normalizedPaths,
                isFolderFlags,
                queuedFlags,
                preResults,
                loggedErrors,
                VerifyAssetInDatabase);

            if (response.failedCount > 0)
            {
                throw new CommandFailedException(
                    $"Batch import completed with {response.failedCount} failure(s) ({response.importedCount} succeeded)",
                    response);
            }

            return response;
        }

        internal static AssetImportResponse ResolveBatchResults(
            string[] rawPaths,
            string[] normalizedPaths,
            bool[] isFolderFlags,
            bool[] queuedFlags,
            AssetImportResult[] preResults,
            IReadOnlyList<string> loggedErrors,
            Func<string, bool, string> verifyAssetFn)
        {
            var count = rawPaths.Length;
            var results = new AssetImportResult[count];
            var attributedLogIndices = new HashSet<int>();

            for (var i = 0; i < count; i++)
            {
                if (preResults[i] != null)
                {
                    results[i] = preResults[i];
                    continue;
                }

                if (!queuedFlags[i])
                {
                    results[i] = new AssetImportResult
                    {
                        path = rawPaths[i] ?? "",
                        success = false,
                        error = "Asset was not queued for import"
                    };
                    continue;
                }

                var rawPath = rawPaths[i];
                var normalized = normalizedPaths[i];
                string matchedLogError = null;

                for (var e = 0; e < loggedErrors.Count; e++)
                {
                    if (LogMentionsAssetPath(loggedErrors[e], normalized))
                    {
                        attributedLogIndices.Add(e);
                        matchedLogError ??= loggedErrors[e];
                    }
                }

                if (matchedLogError != null)
                {
                    results[i] = new AssetImportResult
                    {
                        path = rawPath,
                        success = false,
                        error = matchedLogError
                    };
                    continue;
                }

                var dbError = verifyAssetFn(normalized, isFolderFlags[i]);
                if (!string.IsNullOrEmpty(dbError))
                {
                    results[i] = new AssetImportResult
                    {
                        path = rawPath,
                        success = false,
                        error = dbError
                    };
                    continue;
                }

                results[i] = new AssetImportResult
                {
                    path = rawPath,
                    success = true,
                    error = ""
                };
            }

            string unattributedError = null;
            for (var e = 0; e < loggedErrors.Count; e++)
            {
                if (!attributedLogIndices.Contains(e))
                {
                    unattributedError = string.IsNullOrWhiteSpace(loggedErrors[e])
                        ? "(empty error log)"
                        : loggedErrors[e];
                    break;
                }
            }

            if (unattributedError != null)
            {
                for (var i = 0; i < count; i++)
                {
                    if (queuedFlags[i] && results[i].success)
                    {
                        results[i] = new AssetImportResult
                        {
                            path = results[i].path,
                            success = false,
                            error = $"Unattributed import error during batch: {unattributedError}"
                        };
                    }
                }
            }

            var importedPaths = new List<string>(count);
            var importedCount = 0;
            var failedCount = 0;

            for (var i = 0; i < count; i++)
            {
                if (results[i].success)
                {
                    importedPaths.Add(results[i].path);
                    importedCount++;
                }
                else
                {
                    failedCount++;
                }
            }

            return new AssetImportResponse
            {
                path = "",
                paths = importedPaths.ToArray(),
                importedCount = importedCount,
                failedCount = failedCount,
                results = results,
                refreshed = importedCount > 0
            };
        }

        internal static bool LogMentionsAssetPath(string logMessage, string normalizedPath)
        {
            if (string.IsNullOrEmpty(logMessage) || string.IsNullOrEmpty(normalizedPath))
                return false;

            var normalizedLog = logMessage.Replace('\\', '/');
            var quotedRanges = new List<(int start, int end)>();

            var i = 0;
            while (i < normalizedLog.Length)
            {
                var q = normalizedLog[i];
                if (q == '\'' || q == '"')
                {
                    var close = normalizedLog.IndexOf(q, i + 1);
                    if (close > i)
                    {
                        quotedRanges.Add((i, close));
                        var inner = normalizedLog.Substring(i + 1, close - i - 1);
                        if (string.Equals(inner, normalizedPath, StringComparison.OrdinalIgnoreCase))
                            return true;
                        i = close + 1;
                        continue;
                    }
                }
                i++;
            }

            var searchFrom = 0;
            while (searchFrom <= normalizedLog.Length - normalizedPath.Length)
            {
                var idx = normalizedLog.IndexOf(normalizedPath, searchFrom, StringComparison.OrdinalIgnoreCase);
                if (idx < 0)
                    return false;

                var end = idx + normalizedPath.Length;
                if (!IsInsideAnyRange(idx, end, quotedRanges)
                    && IsValidUnquotedLeadingBoundary(normalizedLog, idx)
                    && IsValidUnquotedTrailingBoundary(normalizedLog, end))
                {
                    return true;
                }

                searchFrom = idx + 1;
            }

            return false;
        }

        private static bool IsInsideAnyRange(int start, int end, List<(int start, int end)> ranges)
        {
            for (var i = 0; i < ranges.Count; i++)
            {
                if (start >= ranges[i].start && end <= ranges[i].end + 1)
                    return true;
            }
            return false;
        }

        private static bool IsValidUnquotedLeadingBoundary(string s, int idx)
        {
            if (idx == 0)
                return true;
            var prev = s[idx - 1];
            return char.IsWhiteSpace(prev) || prev == ':' || prev == '(' || prev == '[' || prev == ',' || prev == ';';
        }

        private static bool IsValidUnquotedTrailingBoundary(string s, int end)
        {
            if (end == s.Length || s[end] == '\r' || s[end] == '\n')
                return true;

            if (s[end] == ':')
                return end + 1 == s.Length || char.IsWhiteSpace(s[end + 1]);

            if (s[end] == '(')
            {
                var p = end + 1;
                var lineDigits = 0;
                while (p < s.Length && s[p] >= '0' && s[p] <= '9') { p++; lineDigits++; }
                if (lineDigits == 0 || p >= s.Length || s[p] != ',')
                    return false;
                p++;

                var colDigits = 0;
                while (p < s.Length && s[p] >= '0' && s[p] <= '9') { p++; colDigits++; }
                if (colDigits == 0 || p >= s.Length || s[p] != ')')
                    return false;
                p++;

                return p == s.Length || s[p] == ':' || char.IsWhiteSpace(s[p]);
            }

            return false;
        }

        internal static bool TryValidateAssetPath(string normalizedPath, out bool isFolder, out string error)
        {
            isFolder = false;

            if (string.IsNullOrWhiteSpace(normalizedPath))
            {
                error = "Path is empty";
                return false;
            }

            for (var c = 0; c < normalizedPath.Length; c++)
            {
                if (char.IsControl(normalizedPath[c]))
                {
                    error = $"Path contains invalid control character: {normalizedPath}";
                    return false;
                }
            }

            var segments = normalizedPath.Split('/');
            foreach (var segment in segments)
            {
                if (segment == "." || segment == "..")
                {
                    error = $"Path traversal segment is not allowed: {normalizedPath}";
                    return false;
                }
            }

            if (normalizedPath == "Assets" || normalizedPath.StartsWith("Assets/", StringComparison.Ordinal))
            {
                if (!IsPathWithinRoot(normalizedPath, "Assets"))
                {
                    error = $"Path escapes Assets root: {normalizedPath}";
                    return false;
                }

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
                if (!IsPathWithinRoot(normalizedPath, "Packages"))
                {
                    error = $"Path escapes Packages root: {normalizedPath}";
                    return false;
                }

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
                        if (!IsPathWithinRoot(physicalPath, packageInfo.resolvedPath))
                        {
                            error = $"Path escapes package root: {normalizedPath}";
                            return false;
                        }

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

        private static bool IsPathWithinRoot(string candidatePath, string rootPath)
        {
            try
            {
                var fullRoot = Path.GetFullPath(rootPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var fullCandidate = Path.GetFullPath(candidatePath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                return fullCandidate.Equals(fullRoot, StringComparison.Ordinal)
                    || fullCandidate.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static string VerifyAssetInDatabase(string normalizedPath, bool isFolder)
        {
            var guid = AssetDatabase.AssetPathToGUID(normalizedPath);
            if (string.IsNullOrEmpty(guid))
                return $"Asset not registered in AssetDatabase after import: {normalizedPath}";

            if (isFolder)
            {
                if (!AssetDatabase.IsValidFolder(normalizedPath))
                    return $"Folder not valid in AssetDatabase after import: {normalizedPath}";
                return "";
            }

            if (AssetImporter.GetAtPath(normalizedPath) == null)
                return $"AssetImporter not found after import: {normalizedPath}";

            return "";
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
                    var decoded = ReadJsonString(json, ref i);

                    if (depth == 1)
                    {
                        var j = i;
                        while (j < len && char.IsWhiteSpace(json[j])) j++;
                        if (j < len && json[j] == ':')
                        {
                            if (string.Equals(decoded, targetKey, StringComparison.Ordinal))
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

        private static string ReadJsonString(string json, ref int index)
        {
            var sb = new StringBuilder();
            var len = json.Length;
            index++; // skip opening quote

            while (index < len)
            {
                var ch = json[index++];
                if (ch == '"')
                    return sb.ToString();

                if (ch != '\\')
                {
                    sb.Append(ch);
                    continue;
                }

                if (index >= len)
                    break;

                var esc = json[index++];
                switch (esc)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u':
                        if (index + 4 <= len && TryParseHex4(json, index, out var codeUnit))
                        {
                            sb.Append((char)codeUnit);
                            index += 4;
                        }
                        else
                        {
                            sb.Append("\\u");
                        }
                        break;
                    default:
                        sb.Append(esc);
                        break;
                }
            }

            return sb.ToString();
        }

        private static bool TryParseHex4(string s, int offset, out int value)
        {
            value = 0;
            for (var i = 0; i < 4; i++)
            {
                var c = s[offset + i];
                int digit;
                if (c >= '0' && c <= '9') digit = c - '0';
                else if (c >= 'a' && c <= 'f') digit = 10 + (c - 'a');
                else if (c >= 'A' && c <= 'F') digit = 10 + (c - 'A');
                else return false;
                value = (value << 4) | digit;
            }
            return true;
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
