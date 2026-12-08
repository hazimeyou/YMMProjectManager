using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using YMMProjectManager.Infrastructure;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Project;

namespace YMMProjectManager.Application.PreviewComparison;

internal sealed class HostSceneComparisonPreview(TimelineToolInfo initialInfo, Dispatcher dispatcher,
    IReadOnlyList<HostSceneComparisonPreview.Choice> choices) : IProjectComparisonPreviewProvider
{
    private const int Idle = 0;
    private const int Capturing = 1;
    private const int CleanupFailed = 2;
    private static int captureState;
    private readonly Guid configurationId = Guid.NewGuid();
    private readonly object sceneCollection = initialInfo.Scenes;
    private readonly Timeline initialTimeline = initialInfo.Timeline;
    private (Choice Original, Choice Current)? pair;
    public IReadOnlyList<Choice> Choices { get; private set; } = choices;
    internal ComparisonPerformance? Performance { get; set; }
    internal Timeline? PlaybackCaptureTimeline { get; set; }

    internal sealed record Choice(Scene Scene)
    {
        public string Key => Scene.Timeline.ID.ToString();
        public string Label => string.IsNullOrWhiteSpace(Scene.Name) ? Scene.Timeline.Name : Scene.Name;
        public TimeSpan Duration => PreviewFrameAlignment.EndExclusive(Scene.Timeline.Length, new(Scene.Timeline.VideoInfo.FPS, 1));
    }

    internal static HostSceneComparisonPreview? TryCreate(Dispatcher dispatcher)
    {
        dispatcher.VerifyAccess();
        if (TimelineContextService.Info is not { Timeline: { } active, Scenes: { } scenes } info)
            return null;
        var all = scenes.AllScenes.ToArray();
        if (!ContainsUnambiguousTimeline(all, active))
            return null;

        return new HostSceneComparisonPreview(info, dispatcher, GetChoices(all));
    }

    internal void RefreshChoices()
    {
        dispatcher.VerifyAccess();
        if (TimelineContextService.Info is not { } info || !ReferenceEquals(sceneCollection, info.Scenes))
            throw new InvalidOperationException("編集中のプロジェクトが変わりました。");
        Choices = GetChoices(info.Scenes.AllScenes);
    }

    internal TimelineToolInfo? GetImportTarget()
    {
        dispatcher.VerifyAccess();
        var target = TimelineContextService.Info;
        return target is not null && ReferenceEquals(sceneCollection, target.Scenes) &&
            target.Scenes.Timelines.Any(timeline => ReferenceEquals(timeline, initialTimeline)) ? target : null;
    }

    internal bool TryResolveSeek(Choice original, Choice current, out ComparisonPreviewSources sources)
    {
        sources = default;
        if (GetImportTarget() is not { } info ||
            (!ReferenceEquals(info.Timeline, original.Scene.Timeline) &&
             !ReferenceEquals(info.Timeline, current.Scene.Timeline)))
            return false;
        try
        {
            CheckBinding(original, current);
            sources = ReadSources(original, current);
            return true;
        }
        catch (InvalidOperationException) { return false; }
    }

    private static Choice[] GetChoices(IEnumerable<Scene> scenes) =>
        scenes.GroupBy(scene => scene.Timeline.ID)
            .Where(group => group.Key != Guid.Empty && group.Count() == 1)
            .Select(group => group.Single())
            .Where(scene => scene.Timeline.Length > 0 && scene.Timeline.VideoInfo.FPS > 0)
            .Select(scene => new Choice(scene)).ToArray();

    public ValueTask<ComparisonPreviewSources> ResolveAsync(string original, string current, CancellationToken token)
    {
        dispatcher.VerifyAccess();
        token.ThrowIfCancellationRequested();
        var left = Choices.Single(choice => choice.Key == original);
        var right = Choices.Single(choice => choice.Key == current);
        CheckBinding(left, right);
        pair = (left, right);
        return ValueTask.FromResult(ReadSources(left, right));
    }

    public async ValueTask<ComparisonPreviewImages> RenderAsync(ComparisonPreviewSources sources,
        PreviewFrameAlignment alignment, CancellationToken token)
    {
        try
        {
            return await dispatcher.InvokeAsync(() => Render(sources, alignment, token), DispatcherPriority.Background, token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            PluginDiagnostics.Logger.Error("Scene preview rendering failed.", ex, operation: "ScenePreview.Render");
            throw new InvalidOperationException("YMM4の描画元からフレームを取得できませんでした。", ex);
        }
    }

    private ComparisonPreviewImages Render(ComparisonPreviewSources sources, PreviewFrameAlignment alignment,
        CancellationToken token)
    {
        dispatcher.VerifyAccess();
        if (pair is not { } target || alignment.FrameA is not { } frameA ||
            alignment.FrameB is not { } frameB || alignment.Request.A != sources.Original || alignment.Request.B != sources.Current)
            throw new InvalidOperationException("描画元を安全に使用できません。");
        if (Interlocked.CompareExchange(ref captureState, Capturing, Idle) != Idle)
            throw new InvalidOperationException("描画処理を安全に開始できません。");
        try
        {
            var active = CheckBinding(target.Original, target.Current);
            var left = target.Original.Scene.Timeline;
            var right = target.Current.Scene.Timeline;
            var playing = PlaybackCaptureTimeline;
            var observed = ReadCaptureState();
            CheckState();
            var a = Capture(target.Original.Scene, frameA, CheckState, token, Performance, "Original");
            CheckState();
            var b = Capture(target.Current.Scene, frameB, CheckState, token, Performance, "Current");
            CheckState();
            return new(a.Image, b.Image, a.Bgra32, b.Bgra32);

            void CheckState()
            {
                token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(active, CheckBinding(target.Original, target.Current)) ||
                    !ReferenceEquals(left, target.Original.Scene.Timeline) ||
                    !ReferenceEquals(right, target.Current.Scene.Timeline) ||
                    sources != ReadSources(target.Original, target.Current) ||
                    observed != ReadCaptureState())
                    throw new InvalidOperationException("描画中にタイムラインの状態が変わりました。");
            }

            // The independently created render sources are explicitly given a time.
            // The playing editor cursor may advance while rendering the sampled frame.
            (int, int, int, VideoInfo, VideoInfo) ReadCaptureState() =>
                (ObservedFrame(active), ObservedFrame(left), ObservedFrame(right), left.VideoInfo, right.VideoInfo);
            int ObservedFrame(Timeline timeline) => ReferenceEquals(timeline, playing) ? -1 : timeline.CurrentFrame;
        }
        finally
        {
            Interlocked.CompareExchange(ref captureState, Idle, Capturing);
        }
    }

    private Timeline CheckBinding(Choice original, Choice current)
    {
        if (TimelineContextService.Info is not { Timeline: { } active } latest ||
            !ReferenceEquals(sceneCollection, latest.Scenes))
            throw new InvalidOperationException("YMM4で開いているプロジェクトが変わりました。比較画面を開き直してください。");

        var all = latest.Scenes.AllScenes.ToArray();
        if (!ReferenceEquals(original.Scene.Scenes, latest.Scenes) ||
            !ReferenceEquals(current.Scene.Scenes, latest.Scenes) ||
            !ContainsUnambiguousTimeline(all, original.Scene.Timeline) ||
            !ContainsUnambiguousTimeline(all, current.Scene.Timeline) ||
            !ContainsUnambiguousTimeline(all, active))
            throw new InvalidOperationException("比較対象のSceneを確認できません。");
        return active;
    }

    // YMM4 creates a new Scene wrapper on each enumeration of AllScenes.
    private static bool ContainsUnambiguousTimeline(Scene[] scenes, Timeline timeline) =>
        scenes.Count(scene => scene.Timeline.ID == timeline.ID) == 1 &&
        scenes.Any(scene => ReferenceEquals(scene.Timeline, timeline));

    private ComparisonPreviewSources ReadSources(Choice original, Choice current) =>
        new(ReadSource(original.Scene.Timeline), ReadSource(current.Scene.Timeline));

    private PreviewSource ReadSource(Timeline timeline) =>
        new(timeline.ID, configurationId, new(timeline.VideoInfo.FPS, 1), timeline.Length);

    private static (BitmapSource Image, byte[]? Bgra32) Capture(Scene scene, int frame, Action checkState, CancellationToken token,
        ComparisonPerformance? performance, string side)
    {
        const int maxFrameBytes = 64 * 1024 * 1024;
        var timeline = scene.Timeline;
        if (frame < 0 || frame >= timeline.Length)
            throw new ArgumentOutOfRangeException(nameof(frame));
        token.ThrowIfCancellationRequested();
        var started = ComparisonPerformance.Mark();
        if (!scene.TryCreateVideoSource(out var source) || source is null)
            throw new InvalidOperationException("描画元を作成できません。");

        try
        {
            performance?.Record(side + "Open", started);
            checkState();
            started = ComparisonPerformance.Mark();
            source.Update(new FrameTime(frame, timeline.VideoInfo.FPS).Time, TimelineSourceUsage.Paused);
            performance?.Record(side + "Update", started);
            checkState();
            started = ComparisonPerformance.Mark();
            var bitmap = source.RenderBitmapSource();
            performance?.Record(side + "Render", started);
            checkState();
            started = ComparisonPerformance.Mark();
            int stride = checked((bitmap.PixelWidth * bitmap.Format.BitsPerPixel + 7) / 8);
            int length = checked(stride * bitmap.PixelHeight);
            if (length <= 0 || length > maxFrameBytes)
                throw new InvalidOperationException("描画画像のサイズが比較画面の上限を超えています。");
            var pixels = new byte[length];
            bitmap.CopyPixels(pixels, stride, 0);
            token.ThrowIfCancellationRequested();
            var copy = BitmapSource.Create(bitmap.PixelWidth, bitmap.PixelHeight, bitmap.DpiX, bitmap.DpiY,
                bitmap.Format, bitmap.Palette, pixels, stride);
            copy.Freeze();
            performance?.Record(side + "Copy", started);
            return (copy, bitmap.Format == PixelFormats.Bgra32 ? pixels : null);
        }
        finally
        {
            try
            {
                started = ComparisonPerformance.Mark();
                source.Dispose();
                performance?.Record(side + "Dispose", started);
            }
            catch
            {
                Interlocked.Exchange(ref captureState, CleanupFailed);
                throw;
            }
        }
    }
}
