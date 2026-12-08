using System.IO;
using System.Text;
using System.Text.Json.Nodes;

namespace YMMProjectManager.Infrastructure.Relink;

//CSJ,class=RelinkScanService,素材リンクの調査
public sealed class RelinkScanService
{
    //CSJ,field=logger,ロガー
    private readonly FileLogger logger;

    public RelinkScanService(FileLogger logger)
    {
        this.logger = logger;
    }

    //CSJ,method=ScanAsync,走査する（非同期）
    public Task<(RelinkDocumentContext? Context, RelinkResult Result)> ScanAsync(string ymmpPath, CancellationToken token) =>
        ScanCoreAsync(ymmpPath, probeOriginalPath: true, token);

    // A received project can contain paths to unapproved drives, shares, or devices.
    //CSJ,method=ScanForStrictRelinkAsync,厳密な再リンク候補を探索する（非同期）
    public Task<(RelinkDocumentContext? Context, RelinkResult Result)> ScanForStrictRelinkAsync(string ymmpPath, CancellationToken token) =>
        ScanCoreAsync(ymmpPath, probeOriginalPath: false, token);

    //CSJ,method=ScanCoreAsync,中核を走査する（非同期）
    private async Task<(RelinkDocumentContext? Context, RelinkResult Result)> ScanCoreAsync(string ymmpPath,
        //CSJ,parameter=probeOriginalPath,調査元のパス
        bool probeOriginalPath, CancellationToken token)
    {
        var result = new RelinkResult();
        try
        {
            logger.Info($"Relink.Scan start. ymmp={ymmpPath}");
            if (!File.Exists(ymmpPath))
            {
                result.ErrorMessage = ".ymmp が見つかりません。";
                return (null, result);
            }

            //CSJ,variable=bytes,バイト列
            var bytes = probeOriginalPath
                ? await File.ReadAllBytesAsync(ymmpPath, token).ConfigureAwait(false)
                : await ReadSelectedProjectAsync(ymmpPath, token).ConfigureAwait(false);
            //CSJ,variable=offset,オフセット
            var offset = bytes.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf }) ? 3 : 0;
            //CSJ,variable=text,テキスト
            var text = new UTF8Encoding(false, true).GetString(bytes, offset, bytes.Length - offset);
            //CSJ,variable=root,ルート
            var root = JsonNode.Parse(text);
            if (root is null)
            {
                result.ErrorMessage = ".ymmp のJSON読み込みに失敗しました。";
                return (null, result);
            }

            //CSJ,variable=nodes,ノード一覧
            var nodes = new List<FilePathNode>();
            CollectFilePathNodes(root, false, null, nodes);
            result.ScannedFilePathCount = nodes.Count;
            var writable = !probeOriginalPath
                ? RelinkJsonUpdate.GetWritableRows(bytes, nodes.Select(node => node.Path).ToArray()) : null;

            //CSJ,variable=rows,行一覧
            var rows = new List<RelinkRow>(nodes.Count);
            for (var i = 0; i < nodes.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                //CSJ,variable=node,ノード
                var node = nodes[i];
                var typeHint = node.TypeHint ?? string.Empty;
                var unsupported = writable is null ? null : !writable[i] ? "未対応の階層にある参照は保持します。" :
                    RelinkJsonUpdate.UnsupportedReference(node.Path, typeHint);
                var row = new RelinkRow
                {
                    RowIndex = i,
                    TypeHint = typeHint,
                    OriginalPath = node.Path,
                    FileName = node.FileName,
                    Extension = node.Extension,
                    CanRewrite = unsupported is null,
                };

                try
                {
                    if (!row.CanRewrite)
                    {
                        row.Status = RelinkStatus.Failed;
                        row.Message = unsupported!;
                        result.SkippedCount++;
                    }
                    else if (!probeOriginalPath)
                    {
                        row.Status = RelinkStatus.Missing;
                        row.Message = "元の参照先は未確認";
                        result.MissingCount++;
                    }
                    else if (File.Exists(node.Path))
                    {
                        row.Status = RelinkStatus.Existing;
                        row.Message = "既存パス";
                        result.SkippedCount++;
                    }
                    else
                    {
                        row.Status = RelinkStatus.Missing;
                        row.Message = "リンク切れ";
                        result.MissingCount++;
                    }
                }
                catch (Exception ex)
                {
                    row.Status = RelinkStatus.Failed;
                    row.Message = ex.Message;
                    result.FailedCount++;
                    logger.Error($"Scan failed: {node.Path}", ex);
                }

                rows.Add(row);
            }

            logger.Info($"Scan completed. scannedFilePathCount={result.ScannedFilePathCount}, missingCount={result.MissingCount}, updatedCount={result.UpdatedCount}, ambiguousCount={result.AmbiguousCount}, notFoundCount={result.NotFoundCount}, skippedCount={result.SkippedCount}, failedCount={result.FailedCount}");
            logger.Flush();
            return (new RelinkDocumentContext { YmmpPath = ymmpPath, OriginalJsonText = text, OriginalBytes = bytes, Rows = rows }, result);
        }
        catch (OperationCanceledException)
        {
            logger.Info($"Relink.Scan canceled. ymmp={ymmpPath}");
            logger.Flush();
            throw;
        }
        catch (Exception ex)
        {
            logger.Error(ex, $"Relink.Scan failed. ymmp={ymmpPath}");
            result.ErrorMessage = "読み込み中にエラーが発生しました。";
            return (null, result);
        }
    }

    //CSJ,method=ReadSelectedProjectAsync,選択中のプロジェクトを読み取る（非同期）
    private static async Task<byte[]> ReadSelectedProjectAsync(string ymmpPath, CancellationToken token)
    {
        //CSJ,variable=full,絶対パス
        var full = Path.GetFullPath(ymmpPath);
        //CSJ,variable=directories,ディレクトリ一覧
        using var directories = OwnedFilePublication.DirectoryFence.Open(Path.GetDirectoryName(full)!, enforceShare: true);
        using var handle = OwnedFilePublication.OpenOrdinaryPath(full, expectDirectory: false, allowRename: false);
        //CSJ,variable=stream,ストリーム
        await using var stream = new FileStream(handle, FileAccess.Read);
        if (stream.Length > 32 * 1024 * 1024) throw new InvalidDataException("プロジェクトが大きすぎます。");
        //CSJ,variable=bytes,バイト列
        var bytes = new byte[checked((int)stream.Length)];
        await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        return bytes;
    }

    //CSJ,method=CollectFilePathNodes,ファイルパスノード一覧を収集する
    private static void CollectFilePathNodes(JsonNode node, bool insideItems, string? currentTypeHint, List<FilePathNode> target)
    {
        if (node is JsonObject obj)
        {
            var typeHint = GetTypeHint(obj, currentTypeHint);
            foreach (var kv in obj)
            {
                if (kv.Value is null)
                {
                    continue;
                }

                if (insideItems && kv.Key == "FilePath" && kv.Value is JsonValue p && p.TryGetValue<string>(out var path) && !string.IsNullOrWhiteSpace(path))
                {
                    target.Add(new FilePathNode(path, typeHint));
                    continue;
                }

                var nextInside = insideItems || kv.Key == "Items";
                CollectFilePathNodes(kv.Value, nextInside, typeHint, target);
            }
        }
        else if (node is JsonArray arr)
        {
            foreach (var child in arr)
            {
                if (child is not null)
                {
                    CollectFilePathNodes(child, insideItems, currentTypeHint, target);
                }
            }
        }
    }

    private static string? GetTypeHint(JsonObject obj, string? fallback)
    {
        //CSJ,variable=key,キー
        foreach (var key in new[] { "TypeHint", "Type", "$type", "ItemType" })
        {
            if (obj.TryGetPropertyValue(key, out var node) && node is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
            {
                return s;
            }
        }

        return fallback;
    }

    //CSJ,record=FilePathNode,ファイルパスノード
    private sealed record FilePathNode(string Path, string? TypeHint)
    {
        //CSJ,property=FileName,ファイル名
        public string FileName => System.IO.Path.GetFileName(Path) ?? string.Empty;
        //CSJ,property=Extension,拡張子
        public string Extension => System.IO.Path.GetExtension(Path) ?? string.Empty;
    }
}
