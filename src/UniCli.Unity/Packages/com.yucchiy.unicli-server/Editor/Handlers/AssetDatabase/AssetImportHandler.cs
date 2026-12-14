using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;

namespace UniCli.Server.Editor.Handlers
{
    [Module("Assets")]
    public sealed class AssetImportHandler : CommandHandler<AssetImportRequest, AssetImportResponse>
    {
        public override string CommandName => "AssetDatabase.Import";
        public override string Description => "Reimport an asset, batch of assets, or refresh the AssetDatabase";

        protected override ValueTask<AssetImportResponse> ExecuteAsync(AssetImportRequest request, CancellationToken cancellationToken)
        {
            if (request.paths != null && request.paths.Length > 0)
            {
                var batchOptions = request.forceUpdate
                    ? ImportAssetOptions.ForceUpdate
                    : ImportAssetOptions.Default;

                var results = new List<AssetImportResult>(request.paths.Length);
                var importedPaths = new List<string>(request.paths.Length);
                var importedCount = 0;

                AssetDatabase.StartAssetEditing();
                try
                {
                    foreach (var rawPath in request.paths)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        if (string.IsNullOrWhiteSpace(rawPath))
                        {
                            results.Add(new AssetImportResult
                            {
                                path = rawPath ?? "",
                                success = false,
                                error = "Path is empty"
                            });
                            continue;
                        }

                        if ((rawPath.StartsWith("Assets/", StringComparison.Ordinal)
                             || rawPath.StartsWith("Assets\\", StringComparison.Ordinal))
                            && !File.Exists(rawPath)
                            && !Directory.Exists(rawPath))
                        {
                            results.Add(new AssetImportResult
                            {
                                path = rawPath,
                                success = false,
                                error = $"Asset path not found: {rawPath}"
                            });
                            continue;
                        }

                        try
                        {
                            AssetDatabase.ImportAsset(rawPath, batchOptions);
                            importedPaths.Add(rawPath);
                            importedCount++;
                            results.Add(new AssetImportResult
                            {
                                path = rawPath,
                                success = true,
                                error = ""
                            });
                        }
                        catch (Exception ex)
                        {
                            results.Add(new AssetImportResult
                            {
                                path = rawPath,
                                success = false,
                                error = ex.Message
                            });
                        }
                    }
                }
                finally
                {
                    AssetDatabase.StopAssetEditing();
                }

                return new ValueTask<AssetImportResponse>(new AssetImportResponse
                {
                    path = request.path ?? "",
                    paths = importedPaths.ToArray(),
                    importedCount = importedCount,
                    results = results.ToArray(),
                    refreshed = true
                });
            }

            if (string.IsNullOrEmpty(request.path))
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
