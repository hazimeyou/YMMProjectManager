using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows.Media.Imaging;
using YMMProjectManager.Infrastructure;

namespace YMMProjectManager.Application.PreviewComparison;

internal readonly record struct ComparisonPreviewSources(PreviewSource Original, PreviewSource Current);
internal readonly record struct ComparisonPreviewImages(BitmapSource? Original, BitmapSource? Current,
    byte[]? OriginalBgra32 = null, byte[]? CurrentBgra32 = null);

/// <summary>The adapter owns source validation, pixel copies and host resources. Images must be frozen.</summary>
internal interface IProjectComparisonPreviewProvider
{
    ValueTask<ComparisonPreviewSources> ResolveAsync(string original, string current, CancellationToken token);
    ValueTask<ComparisonPreviewImages> RenderAsync(ComparisonPreviewSources sources, PreviewFrameAlignment alignment,
        CancellationToken token);
}

internal sealed class ProjectComparisonWorkspace : INotifyPropertyChanged, IDisposable
{
    private readonly IProjectComparisonPreviewProvider? previewProvider;
    private ComparisonPreviewSources? sources;
    private PreviewFrameAlignment? displayedFrames;
    private CancellationTokenSource? renderCancellation;
    private ComparisonTiming timing = new(TimeSpan.Zero, []);
    private bool disposed;

    public ProjectComparisonWorkspace(IProjectComparisonPreviewProvider? previewProvider = null) =>
        this.previewProvider = previewProvider;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string? OriginalPath { get; private set; }
    public string? CurrentPath { get; private set; }
    public TimeSpan CommonTime { get; private set; }
    public TimeSpan EffectiveOffset => timing.GetOffset(CommonTime);
    public TimeSpan DefaultOffset => timing.DefaultOffset;
    private TimeSpan? originalDuration;
    private TimeSpan? currentDuration;
    internal double? OriginalDuration => originalDuration?.TotalSeconds;
    internal double CommonSeconds
    {
        get => CommonTime.TotalSeconds;
        set => SetCommonTime(value >= TimeSpan.MaxValue.TotalSeconds ? TimeSpan.MaxValue : TimeSpan.FromSeconds(value));
    }
    internal double SeekMaximumSeconds
    {
        get
        {
            var duration = Math.Max(OriginalDuration ?? 0, CurrentTrackRanges().Select(range => range.End).DefaultIfEmpty().Max());
            if (originalDuration is null && currentDuration is null) duration = 60d;
            duration = Math.Min(duration, TimeSpan.MaxValue.TotalSeconds);
            return Math.Max(Math.Max(duration, CommonSeconds), 1d);
        }
    }
    public bool IsRendererConnected => previewProvider is not null;
    public bool CanRender => !disposed && IsRendererConnected && renderCancellation is null &&
        OriginalPath is not null && CurrentPath is not null &&
        !string.Equals(OriginalPath, CurrentPath, StringComparison.OrdinalIgnoreCase);
    public bool CanCancel => !disposed && renderCancellation is { IsCancellationRequested: false };
    internal bool IsRendering => renderCancellation is not null;
    public string PreviewStatus { get; private set; } = "";
    public BitmapSource? OriginalImage { get; private set; }
    public BitmapSource? CurrentImage { get; private set; }
    public BitmapSource? DifferenceImage { get; private set; }
    public string DifferenceStatus { get; private set; } = "";
    public IReadOnlyList<ComparisonOffset> Sections => timing.Sections;
    public string CommonTimeLabel => FormatTime(CommonTime);
    public string OriginalTimeLabel => DisplayTime(original: true);
    public string CurrentTimeLabel => DisplayTime(original: false);
    public string EffectiveOffsetLabel => FormatTime(EffectiveOffset, signed: true);

    internal void SetScene(PreviewComparisonSide side, string? key, TimeSpan? duration)
    {
        if (side == PreviewComparisonSide.A) (OriginalPath, originalDuration) = (key, duration);
        else (CurrentPath, currentDuration) = (key, duration);
        sources = null;
        InvalidatePreview();
    }

    internal IEnumerable<(double Start, double End)> CurrentTrackRanges() =>
        CurrentTrackTicks().Select(range => (TimeSpan.FromTicks(range.Start).TotalSeconds,
            TimeSpan.FromTicks(range.End).TotalSeconds));

    private IEnumerable<(long Start, long End)> CurrentTrackTicks()
    {
        if (currentDuration is not { } duration) yield break;
        long start = 0;
        long offset = DefaultOffset.Ticks;
        foreach (var section in Sections)
        {
            long boundary = section.Start.Ticks;
            if (GetRange(boundary) is { } range) yield return range;
            start = boundary;
            offset = section.Offset.Ticks;
        }
        if (GetRange(long.MaxValue) is { } last) yield return last;

        (long Start, long End)? GetRange(long boundary)
        {
            Int128 first = Int128.Max(start, -(Int128)offset);
            Int128 end = Int128.Min(boundary, (Int128)duration.Ticks - offset);
            return first < end ? ((long)first, (long)end) : null;
        }
    }

    internal void SetProject(PreviewComparisonSide side, string path)
    {
        var fullPath = ComparisonFilePaths.GetLocalFile(path);
        if (!fullPath.EndsWith(".ymmp", StringComparison.OrdinalIgnoreCase))
            throw new IOException("存在するPF（.ymmp）を選択してください。");
        using var directory = OwnedFilePublication.DirectoryFence.Open(Path.GetDirectoryName(fullPath)!, enforceShare: true);
        using var project = OwnedFilePublication.OpenOrdinaryPath(fullPath, expectDirectory: false, allowRename: false);
        SetScene(side, fullPath, null);
    }

    internal void SetCommonTime(TimeSpan time)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(time, TimeSpan.Zero);
        if (CommonTime == time) return;
        CommonTime = time;
        InvalidatePreview();
    }

    internal void Seek(double seconds)
    {
        if (seconds >= SeekMaximumSeconds && originalDuration is { } original)
        {
            // Durations and offset sections have exclusive end boundaries.
            var end = CurrentTrackTicks().Select(range => (range.Start, End: Math.Min(range.End, original.Ticks)))
                .Where(range => range.Start < range.End).Select(range => range.End).DefaultIfEmpty().Max();
            if (end > 0)
            {
                SetCommonTime(TimeSpan.FromTicks(end - 1));
                return;
            }
        }
        CommonSeconds = seconds;
    }

    internal void SetDefaultOffset(TimeSpan offset) => SetTiming(new ComparisonTiming(offset, Sections));

    internal PreviewFrameAlignment Align(ComparisonPreviewSources observed, TimeSpan timestamp) =>
        PreviewFrameAlignment.Align(timing.Bind(timestamp, observed.Original, observed.Current));

    internal TimeSpan? TimeFromSceneFrame(ComparisonPreviewSources observed, PreviewComparisonSide side, int frame)
    {
        var source = side == PreviewComparisonSide.A ? observed.Original : observed.Current;
        if (frame < 0 || frame >= source.FrameCount) return null;
        var start = PreviewFrameAlignment.EndExclusive(frame, source.FrameRate);
        if (side == PreviewComparisonSide.B)
        {
            var end = PreviewFrameAlignment.EndExclusive(frame + 1, source.FrameRate);
            if (timing.FindCommonTime(start, end, EndExclusive(observed.Original)) is not { } unique) return null;
            start = unique;
        }
        // Preserve sub-frame precision only after ruling out overlapping offset sections.
        var previous = Align(observed, CommonTime);
        return previous.Error == PreviewComparisonError.None &&
            (side == PreviewComparisonSide.A ? previous.FrameA : previous.FrameB) == frame ? CommonTime : start;
    }

    internal void SetSection(ComparisonOffset? previous, ComparisonOffset section)
    {
        var intervals = Sections.ToList();
        if (previous is { } original && !intervals.Remove(original))
            throw new InvalidOperationException("区間を選び直してください。");
        intervals.Add(section);
        SetTiming(new ComparisonTiming(DefaultOffset, intervals.OrderBy(x => x.Start).ToArray()));
    }

    internal void RemoveSection(ComparisonOffset section) =>
        SetTiming(new ComparisonTiming(DefaultOffset, Sections.Where(candidate => candidate != section).ToArray()));

    internal Task SaveTimingCopyAsync(string path, CancellationToken token)
    {
        if (!string.Equals(Path.GetExtension(path), ".json", StringComparison.OrdinalIgnoreCase))
            throw new IOException("比較設定の保存名には .json を指定してください。");
        return timing.SaveCopyAsync(path, token);
    }

    internal async Task LoadTimingAsync(string path, CancellationToken token)
    {
        var previous = timing;
        var loaded = await ComparisonTiming.LoadAsync(path, token);
        token.ThrowIfCancellationRequested();
        if (!ReferenceEquals(previous, timing))
            throw new IOException("読み込み中に比較設定が編集されました。もう一度読み込んでください。");
        SetTiming(loaded);
    }

    internal Task RefreshPlaybackPreviewAsync(TimeSpan time)
    {
        if (!CanRender) return Task.CompletedTask;
        CommonTime = time;
        return RefreshPreviewAsync(keepPreviousFrame: true);
    }

    internal async Task RefreshPreviewAsync(ComparisonPerformance? performance = null, Action? previewReady = null,
        bool keepPreviousFrame = false)
    {
        if (!CanRender || previewProvider is null) return;

        using var cancellation = new CancellationTokenSource();
        renderCancellation = cancellation;
        var token = cancellation.Token;
        if (!keepPreviousFrame) ClearImages();
        PreviewStatus = displayedFrames is null ? "プレビューを取得しています。" : "";
        RefreshProperties();
        try
        {
            var observed = await previewProvider.ResolveAsync(OriginalPath!, CurrentPath!, token);
            token.ThrowIfCancellationRequested();
            var alignment = Align(observed, CommonTime);
            sources = alignment.Error is PreviewComparisonError.None or PreviewComparisonError.OutsideCommonDuration ? observed : null;
            if (sources is not null)
                (originalDuration, currentDuration) = (EndExclusive(observed.Original), EndExclusive(observed.Current));
            if (alignment.Error != PreviewComparisonError.None)
            {
                PreviewStatus = alignment.Error == PreviewComparisonError.OutsideCommonDuration
                    ? "選択した時刻では両方のフレームを取得できません。"
                    : "比較する描画元を照合できませんでした。";
                return;
            }
            var captured = await previewProvider.RenderAsync(observed, alignment, token);
            token.ThrowIfCancellationRequested();
            if (captured.Original is not { IsFrozen: true } original ||
                captured.Current is not { IsFrozen: true } current)
                throw new InvalidOperationException("比較画像を受け取れませんでした。");
            if (!keepPreviousFrame)
            {
                (OriginalImage, CurrentImage, displayedFrames) = (original, current, alignment);
                PreviewStatus = "";
                DifferenceStatus = "差分を計算しています…";
                RefreshProperties();
                previewReady?.Invoke();
            }
            PreviewDifferenceImage? difference = null;
            string differenceStatus;
            try
            {
                var differenceStart = ComparisonPerformance.Mark();
                difference = await Task.Run(() => PreviewDifferenceImage.Create(original, current, token,
                    captured.OriginalBgra32, captured.CurrentBgra32), token);
                performance?.Record("Difference", differenceStart);
                var metrics = difference.Metrics;
                differenceStatus = metrics.ExactlyEqual ? "変更なし" :
                    $"変更画素 {metrics.ChangedPixels:N0} / {(long)metrics.Width * metrics.Height:N0}（{PreviewDifferenceImage.FormatChangedPercentage(metrics.ChangedPixelPercentage)}）";
            }
            catch (InvalidDataException ex)
            {
                differenceStatus = ex.Message;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException or
                System.Runtime.InteropServices.COMException)
            {
                differenceStatus = "この画像の形式では差分を表示できません。";
            }
            token.ThrowIfCancellationRequested();
            (OriginalImage, CurrentImage, displayedFrames) = (original, current, alignment);
            (DifferenceImage, DifferenceStatus) = (difference?.Image, differenceStatus);
            PreviewStatus = "";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
            ArgumentException or InvalidOperationException or TimeoutException or OperationCanceledException or AggregateException or
            NotSupportedException or OverflowException or System.Runtime.InteropServices.COMException)
        {
            if (!token.IsCancellationRequested)
                PreviewStatus = "プレビューを取得できませんでした。対象・時刻を確認し、YMM4でプロジェクトを切り替えた場合は比較画面を開き直してください。";
        }
        finally
        {
            renderCancellation = null;
            RefreshProperties();
        }
    }

    internal void CancelPreview() => InvalidatePreview("プレビューの取得を中止しました。");

    internal void HostChanged() => InvalidatePreview("YMM4の編集内容が変わりました。");

    public void Dispose()
    {
        disposed = true;
        InvalidatePreview();
    }

    private void SetTiming(ComparisonTiming updated)
    {
        timing = updated;
        InvalidatePreview();
    }

    private void InvalidatePreview(string status = "")
    {
        try { renderCancellation?.Cancel(); }
        catch (AggregateException)
        {
            status = "描画元を正常に中止できませんでした。";
        }
        ClearImages();
        PreviewStatus = status;
        RefreshProperties();
    }

    private void ClearImages()
    {
        OriginalImage = CurrentImage = DifferenceImage = null;
        displayedFrames = null;
        DifferenceStatus = "";
    }

    private string DisplayTime(bool original)
    {
        var planned = displayedFrames;
        var timestamp = planned?.Request.Timestamp ?? CommonTime;
        var requested = original ? timestamp : planned is not null
            ? planned.Request.CurrentTime : timing.RequestedCurrentTime(timestamp);
        if (requested is null || requested < TimeSpan.Zero) return "範囲外";
        var label = FormatTime(requested.Value);
        if (sources is not { } observed) return label + "（表示予定）";
        var alignment = planned ?? Align(observed, timestamp);
        if (alignment.Error is not (PreviewComparisonError.None or PreviewComparisonError.OutsideCommonDuration))
            return label + "（未確認）";
        if ((original ? alignment.FrameA : alignment.FrameB) is not { } frame)
            return $"{label}（範囲外）";
        var rate = (original ? alignment.Request.A : alignment.Request.B).FrameRate;
        var start = (Int128)frame * TimeSpan.TicksPerSecond * rate.Denominator / rate.Numerator;
        var display = (original ? OriginalImage : CurrentImage) is null ? "・未表示" : "";
        return $"{FormatTime(TimeSpan.FromTicks((long)start))}（フレーム {frame}{display}）";
    }

    private static TimeSpan EndExclusive(PreviewSource source) =>
        PreviewFrameAlignment.EndExclusive(source.FrameCount, source.FrameRate);

    private void RefreshProperties() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));

    internal static bool TryReadTime(string value, out TimeSpan time)
    {
        value = value.Trim();
        if (value.StartsWith('+'))
        {
            value = value[1..];
            if (value.StartsWith('-'))
            {
                time = default;
                return false;
            }
        }
        time = default;
        return value.Count(character => character == ':') == 2 &&
            TimeSpan.TryParseExact(value, "c", CultureInfo.InvariantCulture, out time);
    }

    internal static string FormatTime(TimeSpan time, bool signed = false) =>
        (signed && time > TimeSpan.Zero ? "+" : "") + time.ToString("c", CultureInfo.InvariantCulture);
}
