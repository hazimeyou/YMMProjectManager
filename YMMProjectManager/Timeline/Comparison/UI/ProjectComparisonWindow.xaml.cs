using System.Collections.Immutable;
using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;
using YMMProjectManager.Application.PreviewComparison;
using YMMProjectManager.Infrastructure;
using YMMProjectManager.Infrastructure.Git;
using YMMProjectManager.Infrastructure.Output;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.UndoRedo;
using HostProject = YukkuriMovieMaker.Project.Project;

namespace YMMProjectManager.Presentation.Views;

public partial class ProjectComparisonWindow : Window
{
    private readonly ProjectComparisonWorkspace workspace;
    private readonly HostSceneComparisonPreview? host;
    private readonly ComparisonTimeRuler ruler = new();
    private readonly ComparisonNavigation navigation;
    private readonly UndoRedoManager? hostUndo;
    private CancellationTokenSource? settingsCancellation;
    private bool addingScenes;
    private bool refreshingHost;
    private bool updatingSeek;
    private bool updatingTimeInput;
    private bool pendingTimeInput;
    private bool closed;

    public ProjectComparisonWindow() : this(new ProjectComparisonWorkspace()) { }

    internal ProjectComparisonWindow(ProjectComparisonWorkspace workspace, HostSceneComparisonPreview? host = null)
    {
        this.workspace = workspace;
        this.host = host;
        InitializeComponent();
        DataContext = workspace;
        TimelineRulerHost.Child = ruler;
        ruler.SeekRequested += SetSeekPosition;
        navigation = new ComparisonNavigation(workspace, host, Dispatcher, ReadSceneSelection);
        navigation.StateChanged += UpdateControls;
        navigation.TimeChanged += () => UpdateCommonTimeInput();
        navigation.StatusChanged += status => EditStatus.Text = status;
        navigation.HostRefreshRequested += RefreshHostChoices;
        navigation.LinkRevoked += () => LinkSceneSeeks.IsChecked = false;
        if (host is not null)
        {
            hostUndo = host.GetImportTarget()?.UndoRedoManager;
            TimelineContextService.InfoChanged += OnHostChanged;
            if (hostUndo is not null)
            {
                hostUndo.Recorded += OnHostChanged;
                hostUndo.Undoed += OnHostChanged;
                hostUndo.Redoed += OnHostChanged;
            }
            OriginalFileInput.Visibility = CurrentFileInput.Visibility = Visibility.Collapsed;
            SceneInputs.Visibility = Visibility.Visible;
            LinkSceneSeeks.Visibility = Visibility.Visible;
            OriginalScenePicker.ItemsSource = CurrentScenePicker.ItemsSource = host.Choices;
            CurrentScenePicker.SelectedItem = host.Choices.FirstOrDefault(choice =>
                ReferenceEquals(choice.Scene.Timeline, TimelineContextService.Info?.Timeline));
        }
        DisconnectedNotice.Visibility = workspace.IsRendererConnected ? Visibility.Collapsed : Visibility.Visible;
        workspace.PropertyChanged += OnWorkspaceChanged;
        UpdateControls();
    }

    private void OnSelectOriginalClick(object sender, RoutedEventArgs e) => PickProject(PreviewComparisonSide.A);
    private void OnSelectCurrentClick(object sender, RoutedEventArgs e) => PickProject(PreviewComparisonSide.B);
    private void OnOriginalSceneChanged(object sender, SelectionChangedEventArgs e) =>
        SelectScene(PreviewComparisonSide.A, OriginalScenePicker.SelectedItem as HostSceneComparisonPreview.Choice);
    private void OnCurrentSceneChanged(object sender, SelectionChangedEventArgs e) =>
        SelectScene(PreviewComparisonSide.B, CurrentScenePicker.SelectedItem as HostSceneComparisonPreview.Choice);

    private void SelectScene(PreviewComparisonSide side, HostSceneComparisonPreview.Choice? scene)
    {
        navigation?.ResetSelection();
        workspace.SetScene(side, scene?.Key, scene?.Duration);
        navigation?.SelectionChanged();
        EditStatus.Text = workspace.OriginalPath is { } original && original == workspace.CurrentPath
            ? "元と現に異なるSceneを選択してください。" : "";
        navigation?.QueueSeekPreview();
    }

    private void OnOpenImageComparisonClick(object sender, RoutedEventArgs e) =>
        new ExportedFrameComparisonWindow { Owner = this }.ShowDialog();

    private async void OnImportScenesClick(object sender, RoutedEventArgs e)
    {
        if (host is null || settingsCancellation is not null || workspace.IsRendering || navigation.IsMoving) return;
        if (host.GetImportTarget() is not { } target)
        {
            EditStatus.Text = "編集中のプロジェクトが変わりました。比較画面を開き直してください。";
            return;
        }
        var previous = target.Scenes.Timelines;
        navigation.StopSeekPreview();
        var picker = new OpenFileDialog
        {
            Title = "比較元のYMM4プロジェクトを選択",
            Filter = "YMM4プロジェクト (*.ymmp)|*.ymmp",
            CheckFileExists = true,
        };
        if (picker.ShowDialog(this) != true) return;
        var cancelledByUser = false;
        await RunFileOperationAsync(async token =>
        {
            using var source = ComparisonSceneImport.OpenSource(picker.FileName);
            if (MessageBox.Show(this,
                "選んだファイルのシーンを、編集中のYMM4プロジェクトに新規追加します。元ファイルの保存は行いません。素材は元の場所を参照します。信頼できるファイルの場合のみ続けてください。\n\n" +
                $"元ファイル  {source.Path}\n追加先の編集中シーン  {target.Timeline.Name}",
                "比較元シーンの取り込み", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            {
                cancelledByUser = true;
                return;
            }
            EditStatus.Text = "比較元のシーンを読み込んでいます…";
            var project = await Task.Run(() => ComparisonSceneImport.ReadAsync(source, token), token);
            var selected = AddComparisonScenes(target, previous, project, source.Path, token);
            await ShowImportedScenesAsync(host, target.Timeline, selected);
        }, "比較元シーンを追加しました。YMM4のシーンタブにも表示されます。", "比較元シーンを取り込めませんでした。");
        if (!closed && cancelledByUser) EditStatus.Text = "取り込みを中止しました。";
    }

    internal static bool IsCurrentProject(string path) =>
        YmmProjectPathResolver.TryGetCurrentProjectPath() is { } current && Path.IsPathFullyQualified(current) &&
        string.Equals(Path.GetFullPath(path), Path.GetFullPath(current), StringComparison.Ordinal);

    internal async Task ImportGitRevisionAsync(GitRepository git, GitRepositoryIdentity identity, string projectPath, string revision, long clicked)
    {
        if (closed) return;
        if (host?.GetImportTarget() is not { } target || !IsCurrentProject(projectPath))
        {
            EditStatus.Text = "履歴の対象 .ymmp をYMM4で開いてから比較してください。";
            return;
        }
        var previous = target.Scenes.Timelines;
        var performance = new ComparisonPerformance();
        performance.Record("OpenWindow", clicked);
        if (MessageBox.Show(this, $"コミット {revision[..10]} のシーンを、編集中のプロジェクトへ新しく追加します。\n" +
            "素材はローカルにあるファイルを参照します。信頼できる履歴の場合のみ続けてください。\n\n" +
            $"対象ファイル  {projectPath}\n追加先の編集中シーン  {target.Timeline.Name}",
            "コミット比較", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        var confirmed = ComparisonPerformance.Mark();

        await RunFileOperationAsync(async token =>
        {
            EditStatus.Text = $"コミット {revision[..10]} のシーンを読み込んでいます…";
            var path = ComparisonFilePaths.GetLocalFile(projectPath);
            using var folder = OwnedFilePublication.DirectoryFence.Open(Path.GetDirectoryName(path)!, enforceShare: true);
            var started = ComparisonPerformance.Mark();
            var json = await Task.Run(() => git.ReadProjectRevisionAsync(
                path, revision, identity, ComparisonSceneImport.MaxProjectBytes, token), token);
            performance.Record("GitRead", started);
            started = ComparisonPerformance.Mark();
            var project = await Task.Run(() => ComparisonSceneImport.Parse(json, path, token), token);
            performance.Record("Deserialize", started);
            if (!IsCurrentProject(path))
                throw new InvalidOperationException("YMM4で開いているプロジェクトが変わりました。");
            started = ComparisonPerformance.Mark();
            var selected = AddComparisonScenes(target, previous, project, path, token, requireLocalAssets: true);
            performance.Record("AddScenes", started);
            started = ComparisonPerformance.Mark();
            await ShowImportedScenesAsync(host, target.Timeline, selected, performance, () =>
            {
                performance.Record("FirstPreviewReady", confirmed);
                _ = Dispatcher.InvokeAsync(() =>
                {
                    if (!token.IsCancellationRequested && workspace.OriginalImage is not null &&
                        workspace.CurrentImage is not null)
                        performance.Record("FirstPreviewUi", confirmed);
                }, DispatcherPriority.Loaded);
            });
            performance.Record("Preview", started);
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            if (!closed && workspace.DifferenceImage is not null)
            {
                performance.Record("FirstDifference", confirmed);
                performance.Write();
            }
        }, $"コミット {revision[..10]} と編集中のシーンを比較しています。", "コミットからシーンを取り込めませんでした。");
    }

    private Timeline AddComparisonScenes(TimelineToolInfo target, ImmutableList<Timeline> previous,
        HostProject project, string path, CancellationToken token, bool requireLocalAssets = false)
    {
        addingScenes = true;
        try { return ComparisonSceneImport.AddAsNewScenes(target, previous, project, path, token, requireLocalAssets); }
        finally { addingScenes = false; }
    }

    private async Task ShowImportedScenesAsync(HostSceneComparisonPreview adapter, Timeline current, Timeline original,
        ComparisonPerformance? performance = null, Action? previewReady = null)
    {
        try { adapter.RefreshChoices(); }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException("シーンは追加済みですが、比較画面を更新できませんでした。シーンタブを確認し、比較画面を開き直してください。", ex);
        }
        OriginalScenePicker.ItemsSource = CurrentScenePicker.ItemsSource = adapter.Choices;
        OriginalScenePicker.SelectedItem = adapter.Choices.FirstOrDefault(choice => ReferenceEquals(choice.Scene.Timeline, original));
        CurrentScenePicker.SelectedItem = adapter.Choices.FirstOrDefault(choice => ReferenceEquals(choice.Scene.Timeline, current));
        navigation.StopSeekPreview();
        adapter.Performance = performance;
        try { await workspace.RefreshPreviewAsync(performance, previewReady); }
        finally { adapter.Performance = null; }
    }

    private void PickProject(PreviewComparisonSide side)
    {
        var picker = new OpenFileDialog
        {
            Title = side == PreviewComparisonSide.A ? "元プロジェクトを選択" : "現プロジェクトを選択",
            Filter = "YMMプロジェクト (*.ymmp)|*.ymmp",
            CheckFileExists = true,
        };
        if (picker.ShowDialog(this) == true)
            ApplyEdit(() => workspace.SetProject(side, picker.FileName));
    }

    private void OnWorkspaceChanged(object? sender, PropertyChangedEventArgs e) => UpdateControls();

    private void OnHostChanged(object? sender, EventArgs e)
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(() => OnHostChanged(sender, e));
            return;
        }
        if (closed || host is null || addingScenes) return;
        navigation.HostChanged();
        workspace.HostChanged();
        if (refreshingHost) return;
        refreshingHost = true;
        _ = Dispatcher.InvokeAsync(RefreshHostChoices, DispatcherPriority.Background);
    }

    private void RefreshHostChoices()
    {
        refreshingHost = false;
        if (closed || host is null) return;
        if (navigation.IsWaitingForContext)
        {
            navigation.QueueSeekPreview();
            return;
        }
        if (host.GetImportTarget() is null)
        {
            EditStatus.Text = "YMM4で開いているプロジェクトが変わりました。比較画面を開き直してください。";
            OriginalScenePicker.ItemsSource = CurrentScenePicker.ItemsSource = null;
            UpdateControls();
            return;
        }
        navigation.RefreshChoices(() =>
        {
            var (original, current) = ReadSceneSelection();
            host.RefreshChoices();
            OriginalScenePicker.ItemsSource = CurrentScenePicker.ItemsSource = host.Choices;
            OriginalScenePicker.SelectedItem = host.Choices.FirstOrDefault(choice =>
                ReferenceEquals(choice.Scene.Timeline, original?.Scene.Timeline));
            CurrentScenePicker.SelectedItem = host.Choices.FirstOrDefault(choice =>
                ReferenceEquals(choice.Scene.Timeline, current?.Scene.Timeline));
        });
        navigation.QueueSeekPreview();
    }

    private void UpdateControls()
    {
        updatingSeek = true;
        try
        {
            CommonSeekBar.Maximum = workspace.SeekMaximumSeconds;
            CommonSeekBar.Value = workspace.CommonSeconds;
            ruler.Show(workspace);
            SectionList.ItemsSource = workspace.Sections;
            RefreshPreviewButton.IsEnabled = workspace.CanRender && settingsCancellation is null && navigation?.IsMoving != true;
            LinkSceneSeeks.IsEnabled = navigation?.CanLink == true;
            ImportComparisonScenesButton.IsEnabled = host?.GetImportTarget() is not null && settingsCancellation is null &&
                !workspace.IsRendering && navigation?.IsMoving != true;
            CancelPreviewButton.IsEnabled = workspace.CanCancel || navigation?.IsPreviewQueued == true || navigation?.IsMoving == true ||
                settingsCancellation is { IsCancellationRequested: false };
            UpdateSectionButtons();
        }
        finally { updatingSeek = false; }
    }

    private void OnCommonSeekChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (updatingSeek || CommonTimeInput is null) return;
        SetSeekPosition(e.NewValue);
    }

    private void SetSeekPosition(double seconds)
    {
        workspace.Seek(seconds);
        UpdateCommonTimeInput(replaceEdit: true);
        EditStatus.Text = "";
        navigation?.QueueComparisonLink();
        navigation?.QueueSeekPreview();
    }

    private void OnCommonTimeInputChanged(object sender, TextChangedEventArgs e)
    {
        if (!updatingTimeInput && IsInitialized) pendingTimeInput = true;
    }

    internal void UpdateCommonTimeInput(bool replaceEdit = false)
    {
        if (pendingTimeInput && !replaceEdit) return;
        pendingTimeInput = false;
        updatingTimeInput = true;
        try { CommonTimeInput.Text = workspace.CommonTimeLabel; }
        finally { updatingTimeInput = false; }
    }

    private (HostSceneComparisonPreview.Choice? Original, HostSceneComparisonPreview.Choice? Current) ReadSceneSelection() =>
        (OriginalScenePicker.SelectedItem as HostSceneComparisonPreview.Choice,
            CurrentScenePicker.SelectedItem as HostSceneComparisonPreview.Choice);

    private void OnLinkSceneSeeksChanged(object sender, RoutedEventArgs e) =>
        navigation?.SetLinked(LinkSceneSeeks.IsChecked == true);

    internal Task ApplyPendingLinkedSeekAsync() => navigation.ApplyPendingLinkedSeekAsync();

    private void OnApplyTimeClick(object sender, RoutedEventArgs e) =>
        ApplyEdit(() =>
        {
            workspace.SetCommonTime(ReadTime(CommonTimeInput.Text, nonnegative: true));
            UpdateCommonTimeInput(replaceEdit: true);
            navigation.QueueComparisonLink();
            navigation.QueueSeekPreview();
        });

    private void OnApplyFixedClick(object sender, RoutedEventArgs e) =>
        ApplyEdit(() =>
        {
            workspace.SetDefaultOffset(ReadTime(FixedOffsetInput.Text));
            FixedOffsetInput.Text = ProjectComparisonWorkspace.FormatTime(workspace.DefaultOffset, signed: true);
            navigation.QueueSeekPreview();
        });

    private void OnSectionSelected(object sender, SelectionChangedEventArgs e)
    {
        if (SectionList.SelectedItem is ComparisonOffset previous)
        {
            SectionStartInput.Text = ProjectComparisonWorkspace.FormatTime(previous.Start);
            SectionOffsetInput.Text = ProjectComparisonWorkspace.FormatTime(previous.Offset, signed: true);
        }
        UpdateSectionButtons();
    }

    private void UpdateSectionButtons()
    {
        if (EditSectionButton is null || RemoveSectionButton is null) return;
        EditSectionButton.IsEnabled = RemoveSectionButton.IsEnabled = SectionList.SelectedItem is ComparisonOffset;
    }

    private void OnAddSectionClick(object sender, RoutedEventArgs e) => SaveSection(null);
    private void OnEditSectionClick(object sender, RoutedEventArgs e)
    {
        if (SectionList.SelectedItem is ComparisonOffset previous) SaveSection(previous);
    }

    private void SaveSection(ComparisonOffset? previous) =>
        ApplyEdit(() =>
        {
            var section = new ComparisonOffset(ReadTime(SectionStartInput.Text, nonnegative: true),
                ReadTime(SectionOffsetInput.Text));
            workspace.SetSection(previous, section);
            SectionList.SelectedItem = section;
            navigation.QueueSeekPreview();
        });

    private void OnRemoveSectionClick(object sender, RoutedEventArgs e)
    {
        if (SectionList.SelectedItem is ComparisonOffset selected)
            ApplyEdit(() =>
            {
                workspace.RemoveSection(selected);
                navigation.QueueSeekPreview();
            });
    }

    private async void OnRefreshPreviewClick(object sender, RoutedEventArgs e) =>
        await navigation.RefreshPreviewAsync();

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        navigation.Cancel();
        settingsCancellation?.Cancel();
        UpdateControls();
    }

    private async void OnSaveTimingClick(object sender, RoutedEventArgs e)
    {
        if (settingsCancellation is not null) return;
        var picker = new SaveFileDialog
        {
            Title = "比較設定を新規ファイルに保存",
            Filter = "比較設定 (*.json)|*.json",
            DefaultExt = ".json",
            AddExtension = true,
            OverwritePrompt = false,
        };
        if (picker.ShowDialog(this) == true)
            await SaveTimingAsync(picker.FileName);
    }

    private async void OnLoadTimingClick(object sender, RoutedEventArgs e)
    {
        if (settingsCancellation is not null) return;
        var picker = new OpenFileDialog
        {
            Title = "比較設定を読み込む",
            Filter = "比較設定 (*.json)|*.json",
            CheckFileExists = true,
        };
        if (picker.ShowDialog(this) == true)
            await LoadTimingAsync(picker.FileName);
    }

    internal Task SaveTimingAsync(string path) =>
        RunFileOperationAsync(token => workspace.SaveTimingCopyAsync(path, token), "操作開始時点の比較設定を保存しました。");

    internal Task LoadTimingAsync(string path) =>
        RunFileOperationAsync(async token =>
        {
            await workspace.LoadTimingAsync(path, token);
            if (closed) return;
            FixedOffsetInput.Text = ProjectComparisonWorkspace.FormatTime(workspace.DefaultOffset, signed: true);
            navigation.QueueSeekPreview();
        }, "比較設定を読み込みました。");

    private async Task RunFileOperationAsync(Func<CancellationToken, Task> operation, string success, string? importFailure = null)
    {
        if (closed || settingsCancellation is not null || navigation.IsMoving) return;
        using var cancellation = new CancellationTokenSource();
        settingsCancellation = cancellation;
        navigation.SetFileOperationInProgress(true);
        UpdateControls();
        EditStatus.Text = "";
        try
        {
            await operation(cancellation.Token);
            if (!closed) EditStatus.Text = success;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (!closed) EditStatus.Text = "設定の操作を中止しました。";
        }
        catch (Exception ex) when (importFailure is not null)
        {
            PluginDiagnostics.Logger.Error("Comparison scene import failed.", ex);
            if (!closed) EditStatus.Text = ex is InvalidDataException or InvalidOperationException
                ? ex.Message : importFailure;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or JsonException)
        {
            if (!closed) EditStatus.Text = "設定を処理できませんでした。ファイル形式・保存先・同名ファイルを確認してください。";
        }
        finally
        {
            settingsCancellation = null;
            navigation.SetFileOperationInProgress(false);
            if (!closed) UpdateControls();
        }
    }

    private void ApplyEdit(Action apply)
    {
        try
        {
            apply();
            EditStatus.Text = "";
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or InvalidOperationException)
        {
            EditStatus.Text = ex is InvalidDataException or InvalidOperationException
                ? ex.Message : "選択したPFのパスを確認してください。";
        }
    }

    private static TimeSpan ReadTime(string input, bool nonnegative = false)
    {
        if (!ProjectComparisonWorkspace.TryReadTime(input, out var time) || (nonnegative && time < TimeSpan.Zero))
            throw new InvalidDataException(nonnegative ? "時刻は 00:00:00 以上の hh:mm:ss で入力してください。"
                : "オフセットは +00:00:10 や -00:00:05 の形式で入力してください。");
        return time;
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        closed = true;
        navigation.Dispose();
        workspace.PropertyChanged -= OnWorkspaceChanged;
        TimelineContextService.InfoChanged -= OnHostChanged;
        if (hostUndo is not null)
        {
            hostUndo.Recorded -= OnHostChanged;
            hostUndo.Undoed -= OnHostChanged;
            hostUndo.Redoed -= OnHostChanged;
        }
        settingsCancellation?.Cancel();
        workspace.Dispose();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
