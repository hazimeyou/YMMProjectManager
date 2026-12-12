using System.ComponentModel;
using System.Diagnostics;
using System.Windows.Threading;
using YMMProjectManager.Infrastructure;
using YukkuriMovieMaker.Project;

namespace YMMProjectManager.Application.PreviewComparison;

/// <summary>Owns navigation state and native playhead subscriptions for one comparison.</summary>
internal sealed class ComparisonNavigation : IDisposable
{
    private static readonly TimeSpan LinkedSeekWaitLimit = TimeSpan.FromMilliseconds(1500);
    private static ComparisonNavigation? linkedNavigation;
    private readonly ProjectComparisonWorkspace workspace;
    private readonly HostSceneComparisonPreview? host;
    private readonly Dispatcher dispatcher;
    private readonly Func<(HostSceneComparisonPreview.Choice? Original, HostSceneComparisonPreview.Choice? Current)> readSelection;
    private readonly DispatcherTimer? seekPreview;
    private readonly DispatcherTimer? playbackTimer;
    private bool closed;
    private bool fileOperationInProgress;
    private (Timeline Timeline, int Frame)? pendingHostSeek;
    private bool pendingComparisonSeek;
    private long? pendingSeekStarted;
    private uint seekRevision;
    private int hostNotificationRevision;
    private (Timeline Original, Timeline Current)? observedTimelines;
    private (Timeline Original, int OriginalFrame, Timeline Current, int CurrentFrame, Timeline? Origin)? movingPlayheads;
    private ComparisonScenePlayheads.PlaybackFrame? playbackFrame;
    private bool playbackSuspended;

    internal ComparisonNavigation(ProjectComparisonWorkspace workspace, HostSceneComparisonPreview? host,
        Dispatcher dispatcher,
        Func<(HostSceneComparisonPreview.Choice? Original, HostSceneComparisonPreview.Choice? Current)> readSelection)
    {
        this.workspace = workspace;
        this.host = host;
        this.dispatcher = dispatcher;
        this.readSelection = readSelection;
        if (workspace.IsRendererConnected)
        {
            seekPreview = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
            seekPreview.Tick += OnSeekPreviewTick;
        }
        if (host is not null)
        {
            playbackTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(300)
            };
            playbackTimer.Tick += OnPlaybackTick;
        }
    }

    internal event Action? StateChanged;
    internal event Action<string>? StatusChanged;
    internal event Action? TimeChanged;
    internal event Action? HostRefreshRequested;
    internal event Action? LinkRevoked;

    internal bool IsMoving => movingPlayheads is not null;
    internal bool IsPreviewQueued => seekPreview?.IsEnabled == true;
    internal bool CanLink => host is not null && TryGetSelectedScenes(out _, out _);
    internal bool IsWaitingForContext => TimelineContextService.Info is null && pendingSeekStarted is not null;
    private bool IsLinked => ReferenceEquals(linkedNavigation, this);

    internal void SetLinked(bool enabled)
    {
        if (closed || host is null || enabled == IsLinked) return;
        if (enabled)
        {
            if (linkedNavigation is { } previous)
            {
                previous.SetLinked(false);
                previous.LinkRevoked?.Invoke();
            }
            linkedNavigation = this;
        }
        else linkedNavigation = null;

        InvalidateLinkedSeek();
        playbackFrame = null;
        playbackSuspended = false;
        if (enabled) playbackTimer?.Start();
        else playbackTimer?.Stop();
        ObserveActiveTimeline();
    }

    internal void ResetSelection()
    {
        StopSeekPreview();
        InvalidateLinkedSeek();
        playbackFrame = null;
    }

    internal void SelectionChanged() => ObserveActiveTimeline();

    internal void HostChanged()
    {
        StopSeekPreview();
        seekRevision++;
        if (IsWaitingForContext) return;
        if (host?.GetImportTarget() is null) InvalidateLinkedSeek();
        ObserveActiveTimeline();
    }

    internal void RefreshChoices(Action refresh)
    {
        var (original, current) = readSelection();
        var pending = (pendingHostSeek, pendingComparisonSeek, pendingSeekStarted);
        refresh();
        if (TryGetSelectedScenes(out var refreshedOriginal, out var refreshedCurrent) &&
            ReferenceEquals(refreshedOriginal.Scene.Timeline, original?.Scene.Timeline) &&
            ReferenceEquals(refreshedCurrent.Scene.Timeline, current?.Scene.Timeline) &&
            (pending.pendingHostSeek is not { } request || request.Timeline.CurrentFrame == request.Frame))
            (pendingHostSeek, pendingComparisonSeek, pendingSeekStarted) = pending;
    }

    private bool TryGetSelectedScenes(out HostSceneComparisonPreview.Choice original,
        out HostSceneComparisonPreview.Choice current)
    {
        var selection = readSelection();
        original = selection.Original!;
        current = selection.Current!;
        return original is not null && current is not null && original.Key != current.Key;
    }

    internal void StopSeekPreview() => seekPreview?.Stop();

    internal void SetFileOperationInProgress(bool active)
    {
        fileOperationInProgress = active;
        if (active) InvalidateLinkedSeek();
    }

    internal Task RefreshPreviewAsync()
    {
        if (closed || fileOperationInProgress || IsMoving) return Task.CompletedTask;
        StatusChanged?.Invoke("");
        return ApplySeekAndRefreshAsync();
    }

    internal void Cancel()
    {
        if (playbackFrame is not null) playbackSuspended = true;
        if (IsMoving)
            StatusChanged?.Invoke("残りの連動を中止しました。YMM4に送信済みのシークは反映される場合があります。");
        if (workspace.CanCancel) workspace.CancelPreview();
        StopSeekPreview();
        InvalidateLinkedSeek();
    }

    public void Dispose()
    {
        if (closed) return;
        closed = true;
        if (IsLinked) linkedNavigation = null;
        ObserveActiveTimeline();
        if (seekPreview is not null)
        {
            seekPreview.Stop();
            seekPreview.Tick -= OnSeekPreviewTick;
        }
        if (playbackTimer is not null)
        {
            playbackTimer.Stop();
            playbackTimer.Tick -= OnPlaybackTick;
        }
    }

    private void InvalidateLinkedSeek()
    {
        Interlocked.Increment(ref hostNotificationRevision);
        pendingHostSeek = null;
        pendingComparisonSeek = false;
        pendingSeekStarted = null;
        seekRevision++;
    }

    internal void QueueComparisonLink()
    {
        if (playbackFrame is not null)
        {
            SuspendPlaybackFollowing();
            return;
        }
        InvalidateLinkedSeek();
        pendingComparisonSeek = IsLinked;
        if (pendingComparisonSeek) pendingSeekStarted = Stopwatch.GetTimestamp();
    }

    private void ObserveActiveTimeline()
    {
        if (observedTimelines is { } prior)
        {
            prior.Original.PropertyChanged -= OnHostPlayheadChanged;
            prior.Current.PropertyChanged -= OnHostPlayheadChanged;
        }
        observedTimelines = null;
        if (!closed && IsLinked && host?.GetImportTarget() is { } target &&
            TryGetSelectedScenes(out var original, out var current) &&
            (ReferenceEquals(target.Timeline, original.Scene.Timeline) || ReferenceEquals(target.Timeline, current.Scene.Timeline)))
        {
            observedTimelines = (original.Scene.Timeline, current.Scene.Timeline);
            original.Scene.Timeline.PropertyChanged += OnHostPlayheadChanged;
            current.Scene.Timeline.PropertyChanged += OnHostPlayheadChanged;
        }
    }

    private void OnHostPlayheadChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(Timeline.CurrentFrame)) return;
        if (!dispatcher.CheckAccess())
        {
            var revision = Volatile.Read(ref hostNotificationRevision);
            _ = dispatcher.InvokeAsync(() =>
            {
                // A cancelled or superseded link must not be revived by an earlier notification.
                if (revision == hostNotificationRevision) AcceptHostPlayheadChange(sender);
            }, DispatcherPriority.Background);
            return;
        }
        // A direct UI seek supersedes older player events still waiting on the dispatcher.
        Interlocked.Increment(ref hostNotificationRevision);
        AcceptHostPlayheadChange(sender);
    }

    private void AcceptHostPlayheadChange(object? sender)
    {
        if (closed || fileOperationInProgress || sender is not Timeline timeline ||
            observedTimelines is not { } pair ||
            (!ReferenceEquals(timeline, pair.Original) && !ReferenceEquals(timeline, pair.Current))) return;
        if (movingPlayheads is { } moving && !ReferenceEquals(timeline, moving.Origin) &&
            (ReferenceEquals(timeline, moving.Original) && timeline.CurrentFrame == moving.OriginalFrame ||
             ReferenceEquals(timeline, moving.Current) && timeline.CurrentFrame == moving.CurrentFrame)) return;
        if (playbackFrame is { } playing)
        {
            if (!ReferenceEquals(timeline, playing.Timeline)) SuspendPlaybackFollowing();
            return;
        }
        // The user's pending seek takes precedence while playback state is being established.
        if (pendingComparisonSeek) return;
        seekRevision++;
        pendingHostSeek = (timeline, timeline.CurrentFrame);
        pendingSeekStarted = Stopwatch.GetTimestamp();
        // Wait until dragging or playback frame notifications have settled.
        var alreadyQueued = seekPreview?.IsEnabled == true;
        seekPreview?.Stop();
        seekPreview?.Start();
        if (!alreadyQueued) StateChanged?.Invoke();
    }

    private void SuspendPlaybackFollowing()
    {
        if (playbackSuspended) return;
        playbackSuspended = true;
        InvalidateLinkedSeek();
        if (workspace.CanCancel) workspace.CancelPreview();
        StatusChanged?.Invoke("手動操作を優先しました。再生を停止すると自動追従を再開できます。");
    }

    private async void OnPlaybackTick(object? sender, EventArgs e)
    {
        if (closed || !IsLinked || host is null ||
            fileOperationInProgress || workspace.IsRendering || movingPlayheads is not null) return;
        if (!TryGetSelectedScenes(out var original, out var current) || host.GetImportTarget() is not { } info ||
            !host.TryResolveSeek(original, current, out var sources))
        {
            playbackFrame = null;
            playbackSuspended = false;
            return;
        }

        var left = original.Scene.Timeline;
        var right = current.Scene.Timeline;
        try
        {
            var playbackState = ComparisonScenePlayheads.ReadPlayback(info, left, right, out var sample);
            if (playbackState != ComparisonScenePlayheads.Result.Completed)
            {
                if (playbackFrame is not null)
                {
                    StatusChanged?.Invoke("追従する再生元を確認しています。");
                    if (playbackState == ComparisonScenePlayheads.Result.Unavailable) playbackFrame = null;
                }
                return;
            }
            if (sample is null)
            {
                var last = playbackFrame;
                playbackFrame = null;
                bool resume = !playbackSuspended;
                playbackSuspended = false;
                if (!resume && last is not null) StatusChanged?.Invoke("");
                if (resume && last is not null)
                    OnHostPlayheadChanged(last.Timeline, new PropertyChangedEventArgs(nameof(Timeline.CurrentFrame)));
                return;
            }
            if (pendingComparisonSeek)
            {
                playbackFrame = sample;
                SuspendPlaybackFollowing();
                QueueSeekPreview();
                return;
            }
            if (playbackSuspended || sample == playbackFrame) return;
            if (playbackFrame is null)
            {
                InvalidateLinkedSeek();
                seekPreview?.Stop();
            }
            playbackFrame = sample;
            var side = ReferenceEquals(sample.Timeline, left) ? PreviewComparisonSide.A : PreviewComparisonSide.B;
            if (workspace.TimeFromSceneFrame(sources, side, sample.Frame) is not { } time ||
                workspace.Align(sources, time) is not { Error: PreviewComparisonError.None,
                    FrameA: int leftFrame, FrameB: int rightFrame })
            {
                StatusChanged?.Invoke("再生位置は比較可能な範囲外です。最後に取得した画像を表示しています。");
                return;
            }

            var revision = seekRevision;
            bool IsCurrent() => !closed && !playbackSuspended && IsLinked &&
                seekRevision == revision && host.TryResolveSeek(original, current, out var latest) && latest == sources &&
                workspace.TimeFromSceneFrame(latest, side, sample.Frame) == time &&
                workspace.Align(latest, time) is { Error: PreviewComparisonError.None, FrameA: int a, FrameB: int b } &&
                a == leftFrame && b == rightFrame;
            movingPlayheads = (left, leftFrame, right, rightFrame, sample.Timeline);
            playbackTimer?.Stop();
            StateChanged?.Invoke();
            try
            {
                var result = await ComparisonScenePlayheads.MoveAsync(info, left, leftFrame, right, rightFrame,
                    sample.Timeline, IsCurrent, sample.Player);
                if (!IsCurrent())
                {
                    if (!playbackSuspended && playbackFrame == sample) playbackFrame = null;
                    return;
                }
                if (ComparisonScenePlayheads.ReadPlayback(info, left, right, out var live) != ComparisonScenePlayheads.Result.Completed ||
                    live is null || !ReferenceEquals(sample.Player, live.Player)) return;
                StatusChanged?.Invoke(result == ComparisonScenePlayheads.Result.Completed
                    ? "" : "比較画像は再生位置に追従中です。もう片方の再生位置を照合できません。");
                if (workspace.CanRender)
                {
                    host.PlaybackCaptureTimeline = sample.Timeline;
                    try
                    {
                        var render = workspace.RefreshPlaybackPreviewAsync(time);
                        TimeChanged?.Invoke();
                        await render;
                    }
                    finally { host.PlaybackCaptureTimeline = null; }
                }
            }
            finally
            {
                movingPlayheads = null;
                if (!closed)
                {
                    if (IsLinked) playbackTimer?.Start();
                    StateChanged?.Invoke();
                }
            }
        }
        catch (Exception ex)
        {
            playbackSuspended = true;
            PluginDiagnostics.Logger.Error("Scene playback following failed.", ex);
            if (!closed) StatusChanged?.Invoke("再生位置への追従を中止しました。");
        }
    }

    internal async Task ApplyPendingLinkedSeekAsync()
    {
        var requestedHost = pendingHostSeek;
        var requestedComparison = pendingComparisonSeek;
        if ((requestedHost is null && !requestedComparison) || !IsLinked ||
            host is null || !TryGetSelectedScenes(out var original, out var current)) return;
        if (!CanStillWait())
        {
            WaitForHost();
            return;
        }
        if (TimelineContextService.Info is null ||
            host.GetImportTarget() is { AsyncAwaitStatus.IsBusy: true })
        {
            WaitForHost();
            return;
        }
        if (host.GetImportTarget() is not { } info ||
            !host.TryResolveSeek(original, current, out var sources))
        {
            ClearPending();
            return;
        }

        var left = original.Scene.Timeline;
        var right = current.Scene.Timeline;
        var time = (TimeSpan?)workspace.CommonTime;
        if (requestedHost is { } request)
        {
            if (request.Timeline.CurrentFrame != request.Frame ||
                (!ReferenceEquals(request.Timeline, left) && !ReferenceEquals(request.Timeline, right)))
            {
                ClearPending();
                return;
            }
            var side = ReferenceEquals(request.Timeline, left) ? PreviewComparisonSide.A : PreviewComparisonSide.B;
            time = workspace.TimeFromSceneFrame(sources, side, request.Frame);
        }
        if (time is null || workspace.Align(sources, time.Value) is not
            { Error: PreviewComparisonError.None, FrameA: int leftFrame, FrameB: int rightFrame })
        {
            ClearPending();
            StatusChanged?.Invoke("連動先の時刻を一つに決められません。シーンの長さとオフセットを確認してください。");
            return;
        }

        workspace.SetCommonTime(time.Value);
        TimeChanged?.Invoke();
        StatusChanged?.Invoke("");
        var revision = seekRevision;
        movingPlayheads = (left, leftFrame, right, rightFrame, requestedHost?.Timeline);
        StateChanged?.Invoke();
        try
        {
            if (requestedComparison)
            {
                var playback = ComparisonScenePlayheads.ReadPlayback(info, left, right, out var live);
                if (playback == ComparisonScenePlayheads.Result.Waiting)
                {
                    WaitForHost();
                    return;
                }
                if (live is not null)
                {
                    playbackFrame = live;
                    SuspendPlaybackFollowing();
                    QueueSeekPreview();
                    return;
                }
            }
            var result = await ComparisonScenePlayheads.MoveAsync(info, left, leftFrame, right, rightFrame,
                requestedHost?.Timeline, IsCurrent);
            if (!IsCurrent()) return;
            if (result == ComparisonScenePlayheads.Result.Waiting)
            {
                WaitForHost();
                return;
            }
            ClearPending();
            if (result == ComparisonScenePlayheads.Result.Unavailable)
                StatusChanged?.Invoke("YMM4の再生位置を連動できませんでした。比較画面の表示を更新します。");
        }
        catch (Exception ex)
        {
            PluginDiagnostics.Logger.Error("Scene playhead seek failed.", ex);
            if (IsCurrent())
            {
                ClearPending();
                StatusChanged?.Invoke("YMM4の再生位置の連動を完了できませんでした。");
            }
        }
        finally
        {
            movingPlayheads = null;
            if (!closed) StateChanged?.Invoke();
        }

        bool IsCurrent() => !closed && IsLinked && revision == seekRevision &&
            workspace.CommonTime == time && host.TryResolveSeek(original, current, out var latest) && latest == sources &&
            workspace.Align(latest, time.Value) is { FrameA: int a, FrameB: int b } && a == leftFrame && b == rightFrame;

        void WaitForHost()
        {
            if (CanStillWait())
            {
                StatusChanged?.Invoke("YMM4のシーク準備を待っています…");
                QueueSeekPreview();
                return;
            }
            ClearPending();
            StatusChanged?.Invoke("YMM4の状態が切り替わったため、シークを連動できませんでした。");
            if (TimelineContextService.Info is null) HostRefreshRequested?.Invoke();
        }

        bool CanStillWait() =>
            pendingSeekStarted is { } since && Stopwatch.GetElapsedTime(since) < LinkedSeekWaitLimit;

        void ClearPending() => (pendingHostSeek, pendingComparisonSeek, pendingSeekStarted) = (null, false, null);
    }

    internal void QueueSeekPreview()
    {
        if (seekPreview is null) return;
        seekPreview.Stop();
        if (workspace.OriginalPath is { } original && workspace.CurrentPath is { } current && original != current)
            seekPreview.Start();
        StateChanged?.Invoke();
    }

    private async void OnSeekPreviewTick(object? sender, EventArgs e)
    {
        if (closed || workspace.IsRendering || fileOperationInProgress || IsMoving) return;
        await ApplySeekAndRefreshAsync();
    }

    private async Task ApplySeekAndRefreshAsync()
    {
        StopSeekPreview();
        var revision = seekRevision;
        await ApplyPendingLinkedSeekAsync();
        if (closed || revision != seekRevision || IsPreviewQueued) return;
        if (workspace.CanRender) await workspace.RefreshPreviewAsync();
        else StateChanged?.Invoke();
    }
}
