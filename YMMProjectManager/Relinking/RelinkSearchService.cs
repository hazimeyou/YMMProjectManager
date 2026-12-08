using System.IO;

namespace YMMProjectManager.Infrastructure.Relink;

//CSJ,class=RelinkSearchService,再リンク候補の検索
public sealed class RelinkSearchService
{
    //CSJ,field=logger,ロガー
    private readonly FileLogger logger;

    public RelinkSearchService(FileLogger logger)
    {
        this.logger = logger;
    }

    //CSJ,method=ExecuteAsync,実行する（非同期）
    public async Task<RelinkSearchExecutionResult> ExecuteAsync(
        //CSJ,parameter=rows,行一覧
        IReadOnlyList<RelinkSearchInputRow> rows,
        //CSJ,parameter=searchFolders,検索フォルダー一覧
        IReadOnlyList<string> searchFolders,
        CancellationToken token,
        //CSJ,parameter=progress,進捗
        IProgress<RelinkSearchProgressInfo>? progress = null)
    {
        //CSJ,variable=summary,概要
        var summary = new RelinkResult
        {
            ScannedFilePathCount = rows.Count,
            MissingCount = rows.Count(x => x.CurrentStatus is RelinkStatus.Missing or RelinkStatus.Ambiguous or RelinkStatus.NotFound),
            SkippedCount = rows.Count(x => x.CurrentStatus == RelinkStatus.Existing),
        };
        var updates = new List<RelinkRowUpdate>(rows.Count);

        try
        {
            logger.Info($"Relink.SearchService start. rows={rows.Count}, folders={searchFolders.Count}");
            //CSJ,variable=normalizedFolders,正規化済みフォルダー一覧
            var normalizedFolders = searchFolders
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var targets = rows.Where(x => x.CurrentStatus is RelinkStatus.Missing or RelinkStatus.Ambiguous or RelinkStatus.NotFound).ToList();
            //CSJ,variable=candidateIndex,候補インデックス
            var candidateIndex = await BuildCandidateIndexAsync(normalizedFolders, summary, token, progress).ConfigureAwait(false);

            for (var i = 0; i < targets.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var row = targets[i];
                progress?.Report(new RelinkSearchProgressInfo { Done = i + 1, Total = targets.Count, CurrentFileName = row.FileName });

                try
                {
                    candidateIndex.TryGetValue(row.FileName, out var indexedCandidates);
                    //CSJ,variable=candidates,候補一覧
                    var candidates = indexedCandidates is null
                        ? []
                        : (IReadOnlyList<string>)indexedCandidates;
                    if (candidates.Count == 0)
                    {
                        updates.Add(new RelinkRowUpdate
                        {
                            RowIndex = row.RowIndex,
                            Status = RelinkStatus.NotFound,
                            Message = "候補未発見",
                        });
                        summary.NotFoundCount++;
                        logger.Info($"NotFound: {row.OriginalPath} -> 候補未発見");
                        continue;
                    }

                    if (candidates.Count == 1)
                    {
                        updates.Add(new RelinkRowUpdate
                        {
                            RowIndex = row.RowIndex,
                            Status = RelinkStatus.Updated,
                            SelectedCandidate = candidates[0],
                            Candidates = candidates,
                            Message = "自動更新",
                        });
                        summary.UpdatedCount++;
                        logger.Info($"Updated: {row.OriginalPath} -> {candidates[0]}");
                    }
                    else
                    {
                        updates.Add(new RelinkRowUpdate
                        {
                            RowIndex = row.RowIndex,
                            Status = RelinkStatus.Ambiguous,
                            Candidates = candidates,
                            Message = $"候補複数: {candidates.Count}",
                        });
                        summary.AmbiguousCount++;
                        logger.Info($"Ambiguous: {row.OriginalPath} -> 候補複数({candidates.Count})");
                    }
                }
                catch (Exception ex)
                {
                    updates.Add(new RelinkRowUpdate
                    {
                        RowIndex = row.RowIndex,
                        Status = RelinkStatus.Failed,
                        Message = ex.Message,
                    });
                    summary.FailedCount++;
                    logger.Error(ex, $"Failed: {row.OriginalPath} -> {ex.Message}");
                }
            }

            logger.Info($"Search completed. scannedFilePathCount={summary.ScannedFilePathCount}, missingCount={summary.MissingCount}, updatedCount={summary.UpdatedCount}, ambiguousCount={summary.AmbiguousCount}, notFoundCount={summary.NotFoundCount}, skippedCount={summary.SkippedCount}, failedCount={summary.FailedCount}");
            logger.Flush();
            return new RelinkSearchExecutionResult { Summary = summary, Updates = updates };
        }
        catch (OperationCanceledException)
        {
            logger.Info("Relink.SearchService canceled.");
            logger.Flush();
            throw;
        }
        catch (Exception ex)
        {
            logger.Error(ex, "Relink.SearchService failed.");
            summary.ErrorMessage = "探索中にエラーが発生しました。";
            return new RelinkSearchExecutionResult { Summary = summary, Updates = updates };
        }
    }

    //CSJ,method=BuildCandidateIndexAsync,候補インデックスを構築する（非同期）
    private async Task<Dictionary<string, List<string>>> BuildCandidateIndexAsync(
        //CSJ,parameter=searchFolders,検索フォルダー一覧
        IReadOnlyList<string> searchFolders,
        //CSJ,parameter=summary,概要
        RelinkResult summary,
        CancellationToken token,
        //CSJ,parameter=progress,進捗
        IProgress<RelinkSearchProgressInfo>? progress)
    {
        return await Task.Run(() =>
        {
            //CSJ,variable=index,インデックス
            var index = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var scanned = 0;
            //CSJ,variable=folder,フォルダー
            foreach (var folder in searchFolders)
            {
                token.ThrowIfCancellationRequested();
                if (!Directory.Exists(folder))
                {
                    continue;
                }

                //CSJ,variable=file,ファイル
                foreach (var file in EnumerateFilesSafe(folder, summary, token))
                {
                    token.ThrowIfCancellationRequested();
                    //CSJ,variable=fileName,ファイル名
                    var fileName = Path.GetFileName(file);
                    if (string.IsNullOrWhiteSpace(fileName))
                    {
                        continue;
                    }

                    if (!index.TryGetValue(fileName, out var list))
                    {
                        list = [];
                        index[fileName] = list;
                    }

                    list.Add(file);
                    scanned++;
                    if (scanned % 2000 == 0)
                    {
                        progress?.Report(new RelinkSearchProgressInfo
                        {
                            Done = scanned,
                            Total = 0,
                            CurrentFileName = $"索引作成中: {fileName}",
                        });
                    }
                }
            }
            return index;
        }, token).ConfigureAwait(false);
    }

    //CSJ,method=EnumerateFilesSafe,ファイル一覧安全を列挙する
    private IEnumerable<string> EnumerateFilesSafe(string root, RelinkResult summary, CancellationToken token)
    {
        var stack = new Stack<string>();
        stack.Push(Path.GetFullPath(root));
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };

        while (stack.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var dir = stack.Pop();
            var files = new List<string>();
            try
            {
                using var fence = OwnedFilePublication.DirectoryFence.Open(dir, enforceShare: true);
                foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos("*", options))
                {
                    token.ThrowIfCancellationRequested();
                    if (entry is DirectoryInfo)
                        stack.Push(entry.FullName);
                    else
                        files.Add(entry.FullName);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                summary.FailedCount++;
                logger.Error($"Enumerating the relink directory failed: {dir}", ex);
                continue;
            }

            foreach (var file in files) yield return file;
        }
    }
}
