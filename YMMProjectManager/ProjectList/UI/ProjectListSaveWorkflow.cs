using System.IO;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using YMMProjectManager.Application;
using YMMProjectManager.Domain;
using YMMProjectManager.Infrastructure;
using YMMProjectManager.Infrastructure.Packaging;

namespace YMMProjectManager.Presentation.ViewModels;

public sealed partial class ProjectListViewModel
{
    private readonly ProjectListSaveSession saveSession;
    //CSJ,field=projectListRevision,プロジェクト一覧版
    private ProjectListRevision? projectListRevision;
    //CSJ,field=lastSavedFingerprint,最後保存済みフィンガープリント
    private string? lastSavedFingerprint;
    //CSJ,field=savedBaseline,保存済み基準
    private ProjectStore? savedBaseline;
    private ProjectStore? retainedRecoverySnapshot;
    private ProjectStore? retainedScreenSnapshot;
    private readonly Dictionary<string, (Guid Id, string Hash)> pendingAdditionEvidence = new(StringComparer.OrdinalIgnoreCase);
    private (Guid Id, string Path, ProjectFileIdentity Identity)? pendingExtractedProject;
    private bool isProjectListLossless;
    private bool hasUnsavedProjectList;

    //CSJ,property=HasUnsavedProjectList,プロジェクト一覧に未保存の変更があるか
    public bool HasUnsavedProjectList
    {
        get => hasUnsavedProjectList;
        private set
        {
            if (SetProperty(ref hasUnsavedProjectList, value))
                CommandManager.InvalidateRequerySuggested();
        }
    }

    private ProjectStore SnapshotCurrentList() => ProjectListMerge.Snapshot(new ProjectStore
    {
        Projects = Projects.ToList(),
        Folders = folders.ToList(),
        Revision = projectListRevision,
        IsRecoverySafe = isProjectListLossless,
    });

    //CSJ,method=CurrentStoreFingerprint,現在の保管先フィンガープリント
    private string CurrentStoreFingerprint() => ProjectListRecovery.Fingerprint(new ProjectStore { Projects = Projects.ToList(), Folders = folders.ToList() });

    //CSJ,method=SaveAsync,保存する（非同期）
    private async Task SaveAsync()
    {
        if (!isInitialized)
        {
            throw new InvalidOperationException("プロジェクト一覧を読み込めなかったため保存できません。");
        }

        try
        {
            if (!isProjectListLossless) throw new InvalidDataException("一覧に安全に保存できない項目があります。元ファイルを保護するため保存を中止しました。");
            //CSJ,variable=store,保管先
            var store = SnapshotCurrentList();
            //CSJ,variable=expectedFingerprint,期待値フィンガープリント
            var expectedFingerprint = ProjectListRecovery.Fingerprint(store);
            var extracted = pendingExtractedProject;
            if (extracted is { } pending)
            {
                var registration = store.Projects.SingleOrDefault(project => project.ProjectId == pending.Id);
                if (registration is null)
                    extracted = null; // The user removed the pending registration.
                else if (registration.FullPath != pending.Path || registration.FileIdentity != pending.Identity)
                    throw new IOException("展開したPFの一覧項目が変更されたため、登録できません。");
            }
            //CSJ,variable=directory,ディレクトリ
            using var directory = extracted is { } destination
                ? OwnedFilePublication.DirectoryFence.Open(Path.GetDirectoryName(destination.Path)!, enforceShare: true) : null;
            //CSJ,variable=file,ファイル
            await using var file = extracted is { } source ? YmmpxTransfer.OpenOrdinaryRead(source.Path) : null;
            if (extracted is { } original && await ProjectFileEvidence.ReadAsync(file!) != original.Identity)
                throw new IOException("展開したPFが変更されたため、一覧に登録できません。");
            using var retryFiles = HasUnsavedProjectList && savedBaseline is not null
                ? await ProjectListRecoveryFiles.OpenForRetryAsync(store, savedBaseline, extracted?.Id, pendingAdditionEvidence)
                : null;
            await saveSession.SaveEditsAsync(savedBaseline, store, pendingAdditionEvidence);
            projectListRevision = store.Revision;
            isProjectListLossless = store.IsRecoverySafe;
            lastSavedFingerprint = CurrentStoreFingerprint() == expectedFingerprint ? expectedFingerprint : null;
            savedBaseline = store;
            pendingIdentity = null;
            pendingAdditionEvidence.Clear();
            pendingExtractedProject = null;
            HasUnsavedProjectList = lastSavedFingerprint is null;
        }
        catch
        {
            HasUnsavedProjectList = true;
            if (repository is JsonProjectRepository json && json.HasInterruptedPublication)
                ProjectListPublicationStatus = "中断された一覧保存があります。「中断された一覧保存を確認」を使ってください。";
            throw;
        }
    }

    //CSJ,method=RetryProjectListSaveAsync,プロジェクト一覧の保存を再試行する（非同期）
    public async Task RetryProjectListSaveAsync()
    {
        if (!HasUnsavedProjectList) return;
        await ExecuteWithBusyAsync("Retry project list save", SaveAsync).ConfigureAwait(true);
    }

    //CSJ,method=RecoverProjectListAsync,プロジェクト一覧を復旧する（非同期）
    private async Task RecoverProjectListAsync()
    {
        //CSJ,variable=baseline,基準
        var baseline = savedBaseline;
        if (baseline is null || !HasUnsavedProjectList) return;
        await ExecuteWithBusyAsync("Recover project list", async () =>
        {
            //CSJ,variable=local,ローカル
            var local = SnapshotCurrentList();
            //CSJ,variable=fingerprint,フィンガープリント
            var fingerprint = ProjectListRecovery.Fingerprint(local);
            //CSJ,variable=latest,最新
            var latest = await repository.LoadAsync().ConfigureAwait(true);
            if (CurrentStoreFingerprint() != fingerprint) throw new InvalidDataException("未保存の一覧が変更されました。再確認してください。");
            //CSJ,variable=plan,計画
            var plan = MergeWithReview(baseline, local, latest);
            if (plan is null) return;
            if (plan.Conflicts.Count != 0) throw new InvalidDataException(string.Join("\n", plan.Conflicts.Take(20)) + (plan.Conflicts.Count > 20 ? "\n他にも競合があります。" : ""));
            if (plan.Changes.Count == 0) throw new InvalidDataException("再適用する変更がありません。ID 設定は専用の回復操作を使用してください。");
            if (plan.Changes.Count > 20) throw new InvalidDataException("変更が20件を超えています。すべてを表示できないため再適用を中止しました。");
            var merged = plan.Store!;
            //CSJ,variable=verifiedFiles,検証済みファイル一覧
            using var verifiedFiles = await ProjectListRecoveryFiles.OpenAsync(merged, latest,
                //CSJ,parameter=path,パス
                path => pendingAdditionEvidence.TryGetValue(path, out var evidence) ? evidence : null);
            //CSJ,variable=summary,概要
            var summary = string.Join("\n", plan.Changes);
            if (summary.Length > 12000) throw new InvalidDataException("変更内容が大きすぎて確認できないため再適用を中止しました。");
            //CSJ,variable=confirm,確認
            var confirm = MessageBox.Show($"最新一覧を保持し、次の未保存変更を再適用します。最新側の属性変更は表示されません。\n{summary}\n続行しますか？", "一覧の競合回復", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (confirm != MessageBoxResult.Yes) return;
            if (CurrentStoreFingerprint() != fingerprint) throw new InvalidDataException("未保存の一覧が変更されました。");
            await saveSession.PublishAsync(merged);
            if (CurrentStoreFingerprint() != fingerprint)
            {
                FreezePartialRecovery(local, "保存中に未保存の一覧が変わりました。");
                return;
            }
            projectListRevision = merged.Revision; isProjectListLossless = merged.IsRecoverySafe;
            if (!AdoptRecoveredStore(merged, local, null)) return;
            savedBaseline = ProjectListMerge.Snapshot(merged); pendingIdentity = null;
            pendingAdditionEvidence.Clear();
            pendingExtractedProject = null;
            lastSavedFingerprint = CurrentStoreFingerprint(); HasUnsavedProjectList = false;
            PrepareThumbnailMetadata(Projects.ToList());
            AssetStatus = "最新一覧へ未保存変更を再適用しました。";
        }).ConfigureAwait(true);
    }

    private bool AdoptRecoveredStore(ProjectStore saved, ProjectStore originalLocal, string? selectionPath)
    {
        try
        {
            var expected = ProjectListRecovery.Fingerprint(saved);
            Projects.Clear(); foreach (var item in saved.Projects) Projects.Add(item);
            folders = saved.Folders.ToList();
            SelectedProject = selectionPath is null ? null : Projects.Single(p => string.Equals(p.FullPath, selectionPath, StringComparison.OrdinalIgnoreCase));
            if (CurrentStoreFingerprint() != expected) throw new InvalidOperationException("画面更新中に一覧が変更されました。");
            return true;
        }
        catch (Exception ex)
        {
            FreezePartialRecovery(originalLocal, "画面更新中に一覧が変更されたか、更新に失敗しました。");
            logger.Error(ex, "Project list saved but UI recovery did not complete.");
            return false;
        }
    }

    private void FreezePartialRecovery(ProjectStore originalLocal, string reason)
    {
        retainedRecoverySnapshot = ProjectListMerge.Snapshot(originalLocal);
        projectListRevision = null; savedBaseline = null; pendingIdentity = null; lastSavedFingerprint = null;
        HasUnsavedProjectList = true;
        try { retainedScreenSnapshot = ProjectListMerge.Snapshot(new ProjectStore { Projects = Projects.ToList(), Folders = folders.ToList(), IsRecoverySafe = isProjectListLossless }); }
        catch (Exception ex) { retainedScreenSnapshot = null; logger.Error(ex, "Could not snapshot the changed UI state."); }
        AssetStatus = reason + (retainedScreenSnapshot is null
            ? "再適用は保存されています。回復前の一覧を保持しましたが、現在の画面状態は退避できません。画面内容を確認してください。"
            : "再適用は保存されています。回復前の未保存一覧と現在の画面状態をメモリに保持しています。各退避ボタンで別名保存し、内容を確認してください。");
        CommandManager.InvalidateRequerySuggested();
    }

    //CSJ,method=ExportRecoverySnapshotAsync,復旧スナップショットを書き出す（非同期）
    private async Task ExportRecoverySnapshotAsync()
    {
        //CSJ,variable=snapshot,スナップショット
        var snapshot = retainedRecoverySnapshot;
        if (snapshot is null) return;
        await ExportSnapshotAsync(snapshot).ConfigureAwait(true);
    }

    private async Task ExportRecoveryScreenAsync()
    {
        //CSJ,variable=snapshot,スナップショット
        var snapshot = retainedScreenSnapshot;
        if (snapshot is null) return;
        await ExportSnapshotAsync(snapshot).ConfigureAwait(true);
    }

    //CSJ,method=ExportSnapshotAsync,スナップショットを書き出す（非同期）
    private async Task ExportSnapshotAsync(ProjectStore snapshot)
    {
        //CSJ,variable=dialog,ダイアログ
        var dialog = new SaveFileDialog { Filter = "JSON (*.json)|*.json", Title = "未保存一覧を新しいファイルに退避", OverwritePrompt = false };
        if (dialog.ShowDialog() != true) return;
        await ExecuteWithBusyAsync("Export recovery snapshot", async () =>
        {
            var exporter = new JsonProjectRepository(logger, dialog.FileName);
            //CSJ,variable=copy,コピー
            var copy = ProjectListMerge.Snapshot(snapshot);
            await exporter.SaveNewCopyAsync(copy).ConfigureAwait(true);
            AssetStatus = "未保存一覧を新しいファイルへ退避しました。元の画面と一覧は変更していません。";
        }).ConfigureAwait(true);
    }
}
