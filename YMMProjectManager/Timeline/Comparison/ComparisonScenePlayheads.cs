using System.Collections;
using System.Reflection;
using System.Windows;
using YMMProjectManager.Infrastructure;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Project;

namespace YMMProjectManager.Application.PreviewComparison;

// The paused player seek and the parked timeline initialization were inspected in this YMM4 build.
internal static class ComparisonScenePlayheads
{
    internal enum Result { Completed, Waiting, Unavailable }
    internal sealed record PlaybackFrame(Timeline Timeline, int Frame, object Player);
    private const string HostBuild = "4.57.0.1+f7f1e4a691d0b476c5693586b4be2ce0c9b13a3c";
    private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
    private const string MainView = "YukkuriMovieMaker.Views.MainView";
    private const string ViewModels = "YukkuriMovieMaker.ViewModels.";

    internal static async Task<Result> MoveAsync(TimelineToolInfo info, Timeline original, int originalFrame,
        Timeline current, int currentFrame, Timeline? origin, Func<bool> isCurrent, object? playbackDriver = null)
    {
        if (!isCurrent()) return Result.Unavailable;
        var initialResult = ReadPlayers(info, original, current, out var initial);
        if (initialResult != Result.Completed) return initialResult;
        if (!MatchesPlayback(initial, playbackDriver)) return Result.Unavailable;
        foreach (var (timeline, frame) in new[] { (original, originalFrame), (current, currentFrame) })
        {
            var bindingResult = CheckBinding();
            if (bindingResult != Result.Completed) return bindingResult;
            if (frame < 0 || frame >= timeline.Length) return Result.Unavailable;
            var isOrigin = ReferenceEquals(timeline, origin);
            if (isOrigin && playbackDriver is not null) continue;
            if (isOrigin && timeline.CurrentFrame != frame) return Result.Unavailable;
            var players = initial.Where(binding => ReferenceEquals(binding.Timeline, timeline)).ToArray();
            if (players.Length == 0)
            {
                if (isOrigin) continue;
                // A parked scene has no player to seek. YMM4's player constructor reads this frame when it opens.
                if (ReferenceEquals(info.Timeline, timeline)) return Result.Waiting;
                if (timeline.CurrentFrame != frame) timeline.CurrentFrame = frame;
            }
            else
            {
                var time = timeline.VideoInfo.GetTimeFrom(frame);
                foreach (var binding in players)
                {
                    bindingResult = CheckBinding();
                    if (bindingResult != Result.Completed) return bindingResult;
                    if (isOrigin && timeline.CurrentFrame != frame) return Result.Unavailable;
                    if (!Equals(binding.Position.GetValue(binding.Player), time) || timeline.CurrentFrame != frame)
                    {
                        if (binding.Seek.Invoke(binding.Player, [time]) is not Task seek) return Result.Unavailable;
                        await seek;
                    }
                    bindingResult = CheckBinding();
                    if (bindingResult != Result.Completed) return bindingResult;
                    if (!Equals(binding.Position.GetValue(binding.Player), time)) return Result.Unavailable;
                }
            }
            if (timeline.CurrentFrame != frame) return Result.Waiting;
        }
        return CheckBinding();

        Result CheckBinding()
        {
            if (!isCurrent()) return Result.Unavailable;
            var status = ReadPlayers(info, original, current, out var latest);
            if (status != Result.Completed) return status;
            if (!MatchesPlayback(latest, playbackDriver)) return Result.Unavailable;
            return initial.SequenceEqual(latest) ? Result.Completed : Result.Waiting;
        }
    }

    internal static Result ReadPlayback(TimelineToolInfo info, Timeline original, Timeline current, out PlaybackFrame? frame)
    {
        frame = null;
        var status = ReadPlayers(info, original, current, out var bindings);
        if (status != Result.Completed) return status;
        var playing = bindings.Where(binding => binding.IsPlaying).Take(2).ToArray();
        if (playing.Length == 0) return Result.Completed;
        if (playing.Length != 1) return Result.Waiting;
        var driver = playing[0];
        frame = new(driver.Timeline, driver.Timeline.CurrentFrame, driver.Player);
        return Result.Completed;
    }

    private static bool MatchesPlayback(List<PlayerBinding> bindings, object? expectedDriver)
    {
        var playing = bindings.Where(binding => binding.IsPlaying).Take(2).ToArray();
        return expectedDriver is null ? playing.Length == 0 :
            playing.Length == 1 && ReferenceEquals(playing[0].Player, expectedDriver);
    }

    private static Result ReadPlayers(TimelineToolInfo info, Timeline original, Timeline current,
        out List<PlayerBinding> bindings)
    {
        bindings = [];
        if (System.Windows.Application.Current is not { } app || !app.Dispatcher.CheckAccess() ||
            !ReferenceEquals(TimelineContextService.Info, info) ||
            !info.Scenes.Timelines.Any(timeline => ReferenceEquals(timeline, original)) ||
            !info.Scenes.Timelines.Any(timeline => ReferenceEquals(timeline, current)))
            return Result.Unavailable;
        if (info.AsyncAwaitStatus.IsBusy) return Result.Waiting;

        var matches = app.Windows.OfType<Window>().Where(window => window.IsLoaded && window.IsVisible &&
            window.GetType().FullName == MainView && window.DataContext is { } viewModel &&
            viewModel.GetType().FullName == ViewModels + "MainViewModel" &&
            viewModel.GetType().Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion == HostBuild)
            .Select(window => window.DataContext)
            .Where(viewModel => viewModel.GetType().GetField("model", Fields)?.GetValue(viewModel) is { } model &&
                ReferenceEquals(Read(model, "Scenes"), info.Scenes))
            .Take(2).ToArray();
        if (matches.Length != 1) return Result.Unavailable;
        var main = matches[0];
        if (main.GetType().GetField("model", Fields)?.GetValue(main) is not { } currentModel ||
            !ReferenceEquals(Read(currentModel, "Timeline"), info.Timeline)) return Result.Waiting;
        if (main.GetType().GetField("previewAreaViewModel", Fields)?.GetValue(main) is not { } area ||
            Read(main, "AnchorableAreaViewModels") is not IEnumerable sceneAreas) return Result.Unavailable;
        var mainPreview = Read(area, "ViewModel");
        if (mainPreview is null && Read(area, "IsVisible") is true) return Result.Waiting;
        var state = ReadPreview(mainPreview, bindings);
        if (state != Result.Completed) return state;
        foreach (var sceneArea in sceneAreas)
        {
            if (sceneArea?.GetType().FullName != ViewModels + "ScenePreviewToolAreaViewModel") continue;
            if (Read(sceneArea, "SceneId") is not Guid sceneId ||
                (sceneId != original.ID && sceneId != current.ID)) continue;
            if (Read(sceneArea, "ScenePreviewViewModel") is not { } scene)
            {
                if (Read(sceneArea, "IsVisible") is true) return Result.Waiting;
                continue;
            }
            if (Read(scene, "PreviewViewModel") is not { } preview) return Result.Waiting;
            state = ReadPreview(preview, bindings);
            if (state != Result.Completed) return state;
        }
        return bindings.Any(binding => ReferenceEquals(binding.Timeline, info.Timeline)) ? Result.Completed : Result.Waiting;

        Result ReadPreview(object? preview, List<PlayerBinding> target)
        {
            if (preview is null) return Result.Completed;
            var type = preview.GetType();
            if (type.FullName != ViewModels + "PreviewViewModel" ||
                type.GetField("timeline", Fields) is not { } timelineField ||
                type.GetField("player", Fields) is not { } playerField) return Result.Unavailable;
            if (timelineField.GetValue(preview) is not Timeline timeline) return Result.Waiting;
            if (!ReferenceEquals(timeline, original) && !ReferenceEquals(timeline, current)) return Result.Completed;
            if (playerField.GetValue(preview) is not { } player) return Result.Waiting;
            var playerType = player.GetType();
            var playerBase = playerType.BaseType;
            if (playerType.FullName != "YukkuriMovieMaker.Player.TimelineVideoPlayer" ||
                Read(preview, "IsPlaying") is not bool isPlaying || Read(preview, "IsCrashed") is not false ||
                playerType.GetProperty("Position") is not { PropertyType: var positionType } position ||
                positionType != typeof(TimeSpan) ||
                playerType.GetMethod("SeekAsync", [typeof(TimeSpan)]) is not { ReturnType: var seekType } seek ||
                seekType != typeof(Task)) return Result.Unavailable;
            if (!ReferenceEquals(playerBase?.GetField("timeline", Fields)?.GetValue(player), timeline) ||
                !ReferenceEquals(playerBase?.GetField("scenes", Fields)?.GetValue(player), info.Scenes)) return Result.Waiting;
            if (!target.Any(binding => ReferenceEquals(binding.Player, player)))
                target.Add(new(timeline, player, position, seek, isPlaying));
            return Result.Completed;
        }
    }

    private static object? Read(object instance, string property) => instance.GetType().GetProperty(property)?.GetValue(instance);

    private sealed record PlayerBinding(Timeline Timeline, object Player, PropertyInfo Position, MethodInfo Seek, bool IsPlaying);
}
