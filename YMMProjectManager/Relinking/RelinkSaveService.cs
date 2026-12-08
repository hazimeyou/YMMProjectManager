using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace YMMProjectManager.Infrastructure.Relink;

//CSJ,class=RelinkSaveService,再リンク結果の保存
public sealed class RelinkSaveService
{
    //CSJ,field=logger,ロガー
    private readonly FileLogger logger;
    //CSJ,field=write,書き込み
    private readonly Func<Stream, byte[], CancellationToken, Task> write;
    private readonly Action<FileStream> flush;
    //CSJ,field=beforeCommit,再リンク結果の保存確定前の処理
    private readonly Action? beforeCommit;

    public RelinkSaveService(FileLogger logger) : this(logger, null, null, null) { }
    internal RelinkSaveService(FileLogger logger, Func<Stream, byte[], CancellationToken, Task>? write,
        Action<FileStream>? flush, Action? beforeCommit)
    {
        this.logger = logger;
        this.write = write ?? ((stream, bytes, token) => stream.WriteAsync(bytes, token).AsTask());
        this.flush = flush ?? (stream => stream.Flush(flushToDisk: true));
        this.beforeCommit = beforeCommit;
    }

    //CSJ,method=SaveAsAsync,別名で保存する（非同期）
    public Task<(bool Success, string? ErrorMessage)> SaveAsAsync(RelinkDocumentContext context, string destination, CancellationToken token) =>
        SaveAsCoreAsync(context, destination, null, null, token);

    //CSJ,method=StagePreparedAsync,準備済みを準備領域に置く（非同期）
    internal Task<(bool Success, string? ErrorMessage)> StagePreparedAsync(RelinkDocumentContext context, string destination,
        //CSJ,parameter=stage,作業段階
        string stage, Func<FileStream, CancellationToken, Task> persistPublication, CancellationToken token) =>
        SaveAsCoreAsync(context, destination, stage, persistPublication, token);

    private async Task<(bool Success, string? ErrorMessage)> SaveAsCoreAsync(RelinkDocumentContext context, string destination,
        //CSJ,parameter=stage,作業段階
        string? stage, Func<FileStream, CancellationToken, Task>? persistPublication, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            //CSJ,variable=rows,行一覧
            var rows = RelinkCandidateVerifier.SnapshotRows(context.Rows.Where(row => row.Status == RelinkStatus.Updated)).ToArray();
            if (rows.Length == 0) return (false, "更新対象はありません。");
            var original = context.OriginalBytes?.ToArray();
            if (original is null || rows.Any(row => string.IsNullOrWhiteSpace(row.SelectedCandidate)))
                return (false, "再リンク対象を確認できません。");
            var source = Path.GetFullPath(context.YmmpPath);
            var output = Path.GetFullPath(destination);
            if (!string.Equals(Path.GetDirectoryName(source), Path.GetDirectoryName(output), StringComparison.Ordinal))
                return (false, "相対素材パスを保護するため、元のプロジェクトと同じフォルダーに別名保存してください。");
            if (File.Exists(output) || Directory.Exists(output)) return (false, "既存ファイルは上書きできません。別名を選択してください。");
            //CSJ,variable=directory,ディレクトリ
            using var directory = OwnedFilePublication.DirectoryFence.Open(Path.GetDirectoryName(source)!, enforceShare: true);
            var expected = SHA256.HashData(original);
            //CSJ,variable=initial,初期
            using (var initial = new FileStream(OwnedFilePublication.OpenOrdinaryPath(source, expectDirectory: false, allowRename: false), FileAccess.Read))
            {
                //CSJ,variable=initialHash,初期ハッシュ
                var initialHash = await SHA256.HashDataAsync(initial, token).ConfigureAwait(false);
                if (!expected.SequenceEqual(initialHash))
                    return (false, "プロジェクトが外部で変更されました。再読み込みしてください。");
            }
            //CSJ,variable=updated,更新済み
            var updated = RelinkJsonUpdate.Apply(original, rows);
            using (JsonDocument.Parse(updated.AsMemory(updated.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf }) ? 3 : 0))) { }
            if (persistPublication is not null)
            {
                await WritePreparedStageAsync(stage!, updated, persistPublication, token).ConfigureAwait(false);
                return (true, null);
            }
            var candidate = Path.Combine(Path.GetDirectoryName(output)!, $".ymmpm-relink.tmp-{Guid.NewGuid():N}");
            //CSJ,variable=stream,ストリーム
            await using var stream = OwnedFilePublication.CreateOwnedOutputFile(candidate, readBack: true);
            //CSJ,variable=published,確定済み
            var published = false;
            try
            {
                await write(stream, updated, token).ConfigureAwait(false);
                await stream.FlushAsync(token).ConfigureAwait(false);
                flush(stream);
                stream.Position = 0;
                //CSJ,variable=stagedHash,準備済みのハッシュ
                var stagedHash = await SHA256.HashDataAsync(stream, token).ConfigureAwait(false);
                if (!SHA256.HashData(updated).SequenceEqual(stagedHash))
                    return (false, "書き込んだ再リンク結果を検証できません。");
                beforeCommit?.Invoke();
                token.ThrowIfCancellationRequested();
                using var current = new FileStream(OwnedFilePublication.OpenOrdinaryPath(source, expectDirectory: false, allowRename: false), FileAccess.Read);
                //CSJ,variable=currentHash,現在のハッシュ
                var currentHash = await SHA256.HashDataAsync(current, token).ConfigureAwait(false);
                if (!expected.SequenceEqual(currentHash))
                    return (false, "プロジェクトが外部で変更されました。再読み込みしてください。");
                token.ThrowIfCancellationRequested();
                OwnedFilePublication.RenameOpenedPath(stream.SafeFileHandle, output);
                published = true;
                return (true, null);
            }
            finally { if (!published) OwnedFilePublication.TryDeleteOpenedPath(stream.SafeFileHandle); }
        }
        catch (OperationCanceledException) { throw; }
        catch (InvalidDataException ex) { return (false, ex.Message); }
        catch (Exception ex)
        {
            logger.Error(ex, "Relink save-as failed.");
            return (false, "別名保存に失敗しました。出力先とログを確認してください。");
        }
    }

    //CSJ,method=WritePreparedStageAsync,準備済み作業段階を書き込む（非同期）
    private async Task WritePreparedStageAsync(string stage, byte[] updated,
        Func<FileStream, CancellationToken, Task> persistPublication, CancellationToken token)
    {
        //CSJ,variable=stream,ストリーム
        await using var stream = OwnedFilePublication.CreateOwnedOutputFile(stage, readBack: true);
        var durable = false;
        try
        {
            await write(stream, updated, token).ConfigureAwait(false);
            await stream.FlushAsync(token).ConfigureAwait(false);
            flush(stream);
            token.ThrowIfCancellationRequested();
            stream.Position = 0;
            await persistPublication(stream, token).ConfigureAwait(false);
            durable = true;
            beforeCommit?.Invoke();
            token.ThrowIfCancellationRequested();
        }
        finally
        {
            // The metadata writer verifies the branch and publishes this exact stage. Keep its proof for retry.
            if (!durable) OwnedFilePublication.TryDeleteOpenedPath(stream.SafeFileHandle);
        }
    }

    // In-place replacement cannot prevent a concurrent external write between comparison and replace.
    // Existing callers must choose a new destination through SaveAsAsync instead.
    //CSJ,method=SaveAsync,保存する（非同期）
    public Task<(bool Success, string? ErrorMessage, string? BackupPath)> SaveAsync(RelinkDocumentContext context, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult<(bool, string?, string?)>((false, "元ファイルへの上書きは無効です。別名保存してください。", null));
    }

}
