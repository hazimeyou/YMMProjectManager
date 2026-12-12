using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using YMMProjectManager.Application.PreviewComparison;
using YMMProjectManager.Infrastructure;
using YMMProjectManager.Presentation.Views;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;
using HostProject = YukkuriMovieMaker.Project.Project;

internal static class ProjectComparisonWindowTests
{
    private static readonly Guid ConfigurationId = Guid.NewGuid();
    private static readonly PreviewSource Original = new(Guid.NewGuid(), ConfigurationId, new(24, 1), 48);
    private static readonly PreviewSource Current = new(Guid.NewGuid(), ConfigurationId, new(30, 1), 30);

    internal static async Task RunAsync()
    {
        await Program.RunNamedCaseAsync("R33 disconnected comparison window edits times and offset sections", EditTimingAsync);
        await Program.RunNamedCaseAsync("Comparison timeline draws both tracks and applies offsets by segment", CompareTracksAsync);
        await Program.RunNamedCaseAsync("YMM4 Scene wrappers can refresh without replacing the bound timelines", HostSceneBindingAsync);
        await Program.RunNamedCaseAsync("Linked seeks use both frame rates and reject overlapping or missing offset sections", LinkedSeekTimingAsync);
        if (Environment.GetEnvironmentVariable("YMM_NATIVE_SCENE_TEST_DIR") is { Length: > 0 } dependencies &&
            File.Exists(Path.Combine(dependencies, "Newtonsoft.Json.dll")))
            await RunWithNativeDependenciesAsync(Path.GetFullPath(dependencies));
        else
            Program.ReportConditionalSkip("Comparison scene import requires the isolated YMM4 dependency directory");
        await Program.RunNamedCaseAsync("Modeless comparison keeps the owner enabled and invalidates a replaced project", ModelessAsync);
        await Program.RunNamedCaseAsync("R33 comparison timing UI loads safely and saves only new JSON", PersistTimingAsync);
        await Program.RunNamedCaseAsync("R33 comparison window displays synthetic frames at rational rates and reports range", RenderPairAsync);
        await Program.RunNamedCaseAsync("Live frame differences preserve the previews when resolutions differ", LiveDifferenceResolutionAsync);
        await Program.RunNamedCaseAsync("Live difference keeps sparse changes inspectable and disregards hidden RGB", DifferenceVisibilityAsync);
        await Program.RunNamedCaseAsync("Equal blocks and the last pixel produce the same full-resolution difference", EqualBlocksAsync);
        await Program.RunNamedCaseAsync("Loading comparison timing automatically refreshes the live difference", LoadedTimingRefreshAsync);
        await Program.RunNamedCaseAsync("The right end of the seek bar selects the last comparable frame", FinalSeekAsync);
        await Program.RunNamedCaseAsync("R33 comparison window clears stale images and discards cancelled captures", CancelCaptureAsync);
        await Program.RunNamedCaseAsync("Preview pair is published before difference and cleared if the host changes", ProgressivePreviewAsync);
        await Program.RunNamedCaseAsync("Playback retains a complete comparison with its captured time until the next sample arrives", PlaybackSnapshotAsync);
        await Program.RunNamedCaseAsync("Exported PNG difference highlights changed pixels without writing to either image", ExportedFramesAsync);
    }

    private static Task EditTimingAsync() => WithWindowAsync(null, (window, workspace, _, _) =>
    {
        Require(Control<Slider>(window, "CommonSeekBar") is { Maximum: 60d }, "Offline common seek bar is missing.");
        Require(Control<TextBlock>(window, "DisconnectedNotice").Visibility == Visibility.Visible &&
            !Control<Button>(window, "RefreshPreviewButton").IsEnabled, "Product window exposed an unverified renderer.");
        Require(Control<Button>(window, "OpenImageComparisonButton").IsEnabled, "Offline image comparison was unavailable.");
        Require(workspace.EffectiveOffset == TimeSpan.Zero && workspace.CurrentTimeLabel.StartsWith("00:00:00"),
            "Default zero offset is incorrect.");
        SetText(window, "FixedOffsetInput", "-00:00:00.25");
        Click(window, "ApplyFixedOffsetButton");
        Require(workspace.CurrentTimeLabel == "範囲外", "Negative current time was not indicated.");
        SetText(window, "FixedOffsetInput", "+-00:00:01");
        Click(window, "ApplyFixedOffsetButton");
        Require(Error(window).Contains("オフセット") && workspace.DefaultOffset == TimeSpan.FromMilliseconds(-250),
            "Invalid signed time changed the committed setting.");

        AddSection(window, "00:00:01", "+00:00:02");
        AddSection(window, "00:00:03", "-00:00:00.5");
        AddSection(window, "00:00:01", "+00:00:04");
        Require(Error(window).Contains("重複") && workspace.Sections.Count == 2, "Duplicate interval modified timing.");
        AddSection(window, "-00:00:01", "00:00:00");
        Require(Error(window).Contains("時刻") && workspace.Sections.Count == 2, "Negative interval modified timing.");

        Control<Slider>(window, "CommonSeekBar").Value = 1d;
        Require(workspace.CurrentTimeLabel.StartsWith("00:00:03"), "First inclusive section boundary was lost.");
        Control<Slider>(window, "CommonSeekBar").Value = 3d;
        Require(workspace.CurrentTimeLabel.StartsWith("00:00:02.5000000"), "Second section boundary was lost.");

        var list = Control<DataGrid>(window, "SectionList");
        list.SelectedIndex = 0;
        list.SelectedIndex = 1;
        SetText(window, "SectionOffsetInput", "+00:00:05");
        Click(window, "EditSectionButton");
        Require(workspace.CurrentTimeLabel.StartsWith("00:00:08"), "Editing an interval did not update planned times.");
        Click(window, "RemoveSectionButton");
        Require(workspace.Sections.Count == 1 && workspace.CurrentTimeLabel.StartsWith("00:00:05"),
            "Deleting the last section did not restore the previous interval.");
        window.UpdateCommonTimeInput();
        SetText(window, "CommonTimeInput", "00:02:10");
        workspace.SetCommonTime(TimeSpan.FromSeconds(5));
        window.UpdateCommonTimeInput();
        Require(Control<TextBox>(window, "CommonTimeInput").Text == "00:02:10",
            "A followed time replaced the pending manual edit.");
        Click(window, "ApplyTimeButton");
        Require(Control<Slider>(window, "CommonSeekBar").Value == 130 &&
            Control<Slider>(window, "CommonSeekBar").Maximum >= 130, "Typed time did not extend the offline seek range.");
        return Task.CompletedTask;
    });

    private static Task HostSceneBindingAsync() => WithWindowAsync(null, async (window, _, _, _) =>
    {
        var saved = TimelineContextService.Info;
        try
        {
            var hostScenes = new Scenes(false);
            var left = new Timeline { Name = "元" };
            var right = new Timeline { Name = "現" };
            hostScenes.AddScene(left);
            hostScenes.AddScene(right);
            var info = new TimelineToolInfo(left, hostScenes, hostScenes.UndoRedoManager, hostScenes.AsyncAwaitStatus);
            TimelineContextService.Info = info;
            Require(!ReferenceEquals(hostScenes.AllScenes.First(), hostScenes.AllScenes.First()),
                "The test did not reproduce YMM4's fresh Scene wrappers.");
            var adapter = HostSceneComparisonPreview.TryCreate(window.Dispatcher);
            Require(adapter is not null, "YMM4's Scene collection was not admitted.");
            var sources = await adapter!.ResolveAsync(left.ID.ToString(), right.ID.ToString(), CancellationToken.None);
            Require(sources.Original.SnapshotId == left.ID && sources.Current.SnapshotId == right.ID,
                "The Scene binding did not reach the selected timelines.");

            // A recycled timeline ID alone is insufficient to authorize capture.
            var replacement = new Timeline(right.Name, right.VideoInfo.Width, right.VideoInfo.Height,
                right.VideoInfo.FPS, right.VideoInfo.Hz, right.VerticalLine, right.ID);
            hostScenes.Timelines = hostScenes.Timelines.Replace(right, replacement);
            try
            {
                await adapter.ResolveAsync(left.ID.ToString(), right.ID.ToString(), CancellationToken.None);
            }
            catch (InvalidOperationException)
            {
                return;
            }
            throw new InvalidOperationException("A replacement timeline with the same ID was accepted.");
        }
        finally { TimelineContextService.Info = saved; }
    });

    private static async Task RunWithNativeDependenciesAsync(string dependencies)
    {
        var context = System.Runtime.Loader.AssemblyLoadContext.Default;
        context.Resolving += Resolve;
        try
        {
            await Program.RunNamedCaseAsync("Comparison import appends native scenes, remaps nested references and supports undo",
                ImportScenesAsync);
            await Program.RunNamedCaseAsync("Comparison follows both Scene playheads and refuses unbound host writes", LinkedSceneSeeksAsync);
        }
        finally { context.Resolving -= Resolve; }

        System.Reflection.Assembly? Resolve(System.Runtime.Loader.AssemblyLoadContext loadContext, System.Reflection.AssemblyName name)
        {
            if (string.IsNullOrEmpty(name.Name) || name.Name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
            var file = Path.Combine(dependencies, name.Name + ".dll");
            return File.Exists(file) ? loadContext.LoadFromAssemblyPath(file) : null;
        }
    }

    private static Task LinkedSeekTimingAsync()
    {
        var sources = new ComparisonPreviewSources(Original, Current with { FrameCount = 120 });
        using var workspace = new ProjectComparisonWorkspace();
        workspace.SetDefaultOffset(TimeSpan.FromMilliseconds(500));
        var fromOriginal = workspace.TimeFromSceneFrame(sources, PreviewComparisonSide.A, 1)!.Value;
        Require(workspace.Align(sources, fromOriginal) is { FrameA: 1, FrameB: 16 },
            "The rounded start tick did not remain in the selected frame.");
        var fromCurrent = workspace.TimeFromSceneFrame(sources, PreviewComparisonSide.B, 45)!.Value;
        Require(fromCurrent == TimeSpan.FromSeconds(1) &&
            workspace.Align(sources, fromCurrent) is { FrameA: 24, FrameB: 45 }, "The current-frame offset was not inverted.");
        workspace.SetCommonTime(TimeSpan.FromMilliseconds(510));
        Require(workspace.TimeFromSceneFrame(sources, PreviewComparisonSide.B, 30) == workspace.CommonTime,
            "An unambiguous frame should preserve the comparison's sub-frame time.");
        workspace.SetSection(null, new(TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(-500)));
        foreach (var milliseconds in new[] { 510, 1510 })
        {
            workspace.SetCommonTime(TimeSpan.FromMilliseconds(milliseconds));
            Require(workspace.TimeFromSceneFrame(sources, PreviewComparisonSide.B, 30) is null,
                "A previous display time must not disambiguate overlapping sections.");
        }
        workspace.SetCommonTime(TimeSpan.Zero);
        Require(workspace.TimeFromSceneFrame(sources, PreviewComparisonSide.B, 30) is null &&
            workspace.TimeFromSceneFrame(sources, PreviewComparisonSide.B, 20) is null,
            "Ambiguous current frames should not move the original.");
        workspace.SetSection(workspace.Sections.Single(), new(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)));
        Require(workspace.TimeFromSceneFrame(sources, PreviewComparisonSide.B, 50) is null,
            "An unmapped current frame should not move the original.");
        return Task.CompletedTask;
    }

    private static Task LinkedSceneSeeksAsync() => WithWindowAsync(null, async (owner, _, _, _) =>
    {
        var saved = TimelineContextService.Info;
        var scenes = new Scenes(false);
        var left = new Timeline { Name = "元", Items = [new ImageItem { Length = 150 }] };
        var right = new Timeline { Name = "現", Items = [new ImageItem { Length = 150 }] };
        left.VideoInfo.FPS = 24;
        right.VideoInfo.FPS = 30;
        left.RefreshTimelineLengthAndMaxLayer();
        right.RefreshTimelineLengthAndMaxLayer();
        scenes.AddScene(left);
        scenes.AddScene(right);
        TimelineContextService.Info = Context(right);
        var adapter = HostSceneComparisonPreview.TryCreate(owner.Dispatcher)!;
        using var workspace = new ProjectComparisonWorkspace(adapter);
        var view = new ProjectComparisonWindow(workspace, adapter);
        try
        {
            Control<ComboBox>(view, "OriginalScenePicker").SelectedIndex = 0;
            workspace.SetDefaultOffset(TimeSpan.FromMilliseconds(500));
            var link = Control<CheckBox>(view, "LinkSceneSeeks");
            Require(link.IsChecked == false && link.IsEnabled, "Seeking must be opt-in for distinct bound scenes.");
            Require(ComparisonScenePlayheads.ReadPlayback(TimelineContextService.Info!, left, right, out var playback)
                == ComparisonScenePlayheads.Result.Unavailable && playback is null,
                "An unbound host must not become a playback source.");
            right.CurrentFrame = 30;
            await view.ApplyPendingLinkedSeekAsync();
            Require(left.CurrentFrame == 0, "An unlinked native seek moved the other scene.");
            link.IsChecked = true;
            right.CurrentFrame = 45;
            await view.ApplyPendingLinkedSeekAsync();
            Require(left.CurrentFrame == 0 && right.CurrentFrame == 45 && workspace.CommonTime == TimeSpan.FromSeconds(1),
                "Following a current-scene seek changed a native playhead or missed the common time.");
            left.CurrentFrame = 12;
            await view.ApplyPendingLinkedSeekAsync();
            Require(workspace.CommonTime == TimeSpan.FromSeconds(0.5) && right.CurrentFrame == 45,
                "The other timeline's seek notification was not associated with the correct side.");
            SetText(view, "CommonTimeInput", "00:00:00.25");
            Click(view, "ApplyTimeButton");
            await view.ApplyPendingLinkedSeekAsync();
            Require(left.CurrentFrame == 12 && right.CurrentFrame == 45, "A comparison seek moved an unbound native playhead.");
            right.CurrentFrame = 60;
            TimelineContextService.Info = Context(left);
            await view.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            await view.ApplyPendingLinkedSeekAsync();
            Require(workspace.CommonTime == TimeSpan.FromSeconds(1.5),
                "Switching focus between comparison timelines dropped the queued native seek.");
            left.CurrentFrame = 48;
            await view.ApplyPendingLinkedSeekAsync();
            Require(workspace.CommonTime == TimeSpan.FromSeconds(2) && right.CurrentFrame == 60,
                "Following an original-scene seek did not keep the other native playhead intact.");
            using (scenes.AsyncAwaitStatus.Lock())
            {
                left.CurrentFrame = 54;
                await view.ApplyPendingLinkedSeekAsync();
                left.CurrentFrame = 60;
                await view.ApplyPendingLinkedSeekAsync();
                Require(workspace.CommonTime == TimeSpan.FromSeconds(2),
                    "A pending native seek was applied while YMM4 was busy.");
            }
            await view.ApplyPendingLinkedSeekAsync();
            Require(workspace.CommonTime == TimeSpan.FromSeconds(2.5),
                "The latest native seek was dropped while waiting for the host.");
            left.CurrentFrame = 64;
            TimelineContextService.Info = null;
            await view.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            await view.ApplyPendingLinkedSeekAsync();
            Require(workspace.CommonTime == TimeSpan.FromSeconds(2.5),
                "A queued seek ran with no host context.");
            TimelineContextService.Info = Context(right);
            await view.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            await view.ApplyPendingLinkedSeekAsync();
            Require(workspace.Align(new(new(left.ID, ConfigurationId, new(24, 1), left.Length),
                new(right.ID, ConfigurationId, new(30, 1), right.Length)), workspace.CommonTime).FrameA == 64,
                "A native seek was lost during a temporary context gap.");
            var lastTime = workspace.CommonTime;
            left.CurrentFrame = 65;
            TimelineContextService.Info = null;
            await view.ApplyPendingLinkedSeekAsync();
            Require(workspace.CommonTime == lastTime, "A queued seek changed the comparison without a valid context.");

            TimelineContextService.Info = Context(right);
            await view.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            left.CurrentFrame = 72;
            Click(view, "CancelPreviewButton");
            await view.ApplyPendingLinkedSeekAsync();
            Require(workspace.CommonTime == lastTime, "Cancelling a queued seek still changed the comparison time.");

            left.CurrentFrame = 73;
            // Keep the dispatcher from draining the player notification until Cancel has run.
            using (view.Dispatcher.DisableProcessing())
            {
                Require(Task.Run(() => left.CurrentFrame = 74).Wait(TimeSpan.FromSeconds(5)),
                    "The player did not post its seek notification.");
                Click(view, "CancelPreviewButton");
            }
            await view.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            await view.ApplyPendingLinkedSeekAsync();
            Require(workspace.CommonTime == lastTime, "An already posted player notification revived a cancelled seek.");

            using (view.Dispatcher.DisableProcessing())
            {
                Require(Task.Run(() =>
                {
                    left.CurrentFrame = 75;
                    right.CurrentFrame = 120;
                }).Wait(TimeSpan.FromSeconds(5)), "The player did not post subsequent notifications.");
            }
            await view.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            await view.ApplyPendingLinkedSeekAsync();
            Require(workspace.CommonTime == TimeSpan.FromSeconds(3.5),
                "Cancellation blocked new notifications or the first timeline won over the last.");
            using (view.Dispatcher.DisableProcessing())
            {
                Require(Task.Run(() => left.CurrentFrame = 76).Wait(TimeSpan.FromSeconds(5)),
                    "The player did not post a seek before the UI seek.");
                right.CurrentFrame = 105;
            }
            await view.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            await view.ApplyPendingLinkedSeekAsync();
            Require(workspace.CommonTime == TimeSpan.FromSeconds(3),
                "An older queued notification overrode a newer UI seek.");
            lastTime = workspace.CommonTime;

            var secondAdapter = HostSceneComparisonPreview.TryCreate(owner.Dispatcher)!;
            using var secondWorkspace = new ProjectComparisonWorkspace(secondAdapter);
            var second = new ProjectComparisonWindow(secondWorkspace, secondAdapter);
            try
            {
                Control<ComboBox>(second, "OriginalScenePicker").SelectedIndex = 0;
                Control<CheckBox>(second, "LinkSceneSeeks").IsChecked = true;
                Require(link.IsChecked == false, "The previous window retained its active link.");
                left.CurrentFrame = 96;
                await view.ApplyPendingLinkedSeekAsync();
                await second.ApplyPendingLinkedSeekAsync();
                Require(workspace.CommonTime == lastTime && secondWorkspace.CommonTime == TimeSpan.FromSeconds(4),
                    "Only the newly linked window should follow native seeks.");
            }
            finally { second.Close(); }

            link.IsChecked = true;
            left.CurrentFrame = 102;
            await view.ApplyPendingLinkedSeekAsync();
            Require(workspace.CommonTime == TimeSpan.FromSeconds(4.25), "Closing the linked window did not release its link.");
        }
        finally
        {
            view.Close();
            TimelineContextService.Info = saved;
        }
        TimelineToolInfo Context(Timeline timeline) =>
            new(timeline, scenes, scenes.UndoRedoManager, scenes.AsyncAwaitStatus);
    });

    private static Task ModelessAsync() => WithWindowAsync(null, async (owner, _, _, _) =>
    {
        var saved = TimelineContextService.Info;
        try
        {
            var scenes = new Scenes(false);
            var current = new Timeline { Name = "編集中" };
            scenes.AddScene(current);
            TimelineContextService.Info = new TimelineToolInfo(current, scenes, scenes.UndoRedoManager, scenes.AsyncAwaitStatus);
            var adapter = HostSceneComparisonPreview.TryCreate(owner.Dispatcher)!;
            var comparison = new ProjectComparisonWindow(new ProjectComparisonWorkspace(adapter), adapter);
            try
            {
                owner.Show();
                comparison.Owner = owner;
                comparison.Show();
                await owner.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                var keepInFront = Control<CheckBox>(comparison, "KeepInFront");
                Require(owner.IsEnabled && comparison.Topmost, "The comparison disabled its owner or was not topmost.");
                keepInFront.IsChecked = false;
                Require(!comparison.Topmost, "The topmost preference did not update the modeless window.");
                TimelineContextService.Info = null;
                await owner.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                Require(!Control<Button>(comparison, "ImportComparisonScenesButton").IsEnabled &&
                    Control<ComboBox>(comparison, "CurrentScenePicker").SelectedItem is null,
                    "Changing projects left a stale comparison armed.");
            }
            finally { comparison.Close(); }
        }
        finally { TimelineContextService.Info = saved; }
    });

    private static Task ImportScenesAsync() => WithWindowAsync(null, async (window, _, root, _) =>
    {
        var saved = TimelineContextService.Info;
        try
        {
            var scenes = new Scenes(true);
            var current = new Timeline { Name = "編集中", CurrentFrame = 3 };
            scenes.AddScene(current);
            var undo = scenes.UndoRedoManager;
            var info = new TimelineToolInfo(current, scenes, undo, scenes.AsyncAwaitStatus);
            TimelineContextService.Info = info;
            var before = scenes.Timelines;
            var adapter = HostSceneComparisonPreview.TryCreate(window.Dispatcher);
            Require(adapter is not null && adapter.Choices.Count == 1, "Import was unavailable in a one-scene project.");
            var other = new Scenes(false);
            other.AddScene(current);
            TimelineContextService.Info = new TimelineToolInfo(current, other, undo, other.AsyncAwaitStatus);
            Require(adapter!.GetImportTarget() is null, "The import window adopted a different project.");
            var replacement = new Timeline { ID = current.ID };
            scenes.Timelines = before.SetItem(0, replacement);
            TimelineContextService.Info = new TimelineToolInfo(replacement, scenes, undo, scenes.AsyncAwaitStatus);
            Require(adapter.GetImportTarget() is null, "The import window adopted a project reusing its Scenes collection.");
            scenes.Timelines = before;
            TimelineContextService.Info = info;
            undo.Subscribe(scenes);
            var view = new ProjectComparisonWindow(new ProjectComparisonWorkspace(adapter), adapter);
            try { Require(Control<Button>(view, "ImportComparisonScenesButton").IsEnabled, "The import command was unavailable."); }
            finally { view.Close(); }

            var nestedId = current.ID;
            var originalMainId = Guid.NewGuid();
            var sourcePath = Path.Combine(root, "source.ymmp");
            var json = $$"""
                {"SelectedTimelineIndex":0,"Timelines":[
                    {"ID":"{{originalMainId}}","Name":"保存時のシーン","Items":[
                        {"$type":"YukkuriMovieMaker.Project.Items.SceneItem, YukkuriMovieMaker","SceneId":"{{nestedId}}","Frame":12,"Layer":2,"Length":7},
                        {"$type":"YukkuriMovieMaker.Project.Items.ImageItem, YukkuriMovieMaker","FilePath":"media/still.png","Frame":22,"Layer":1,"Length":3}
                    ]},
                    {"ID":"{{nestedId}}","Name":"入れ子","Items":[]}
                ]}
                """;
            await File.WriteAllTextAsync(sourcePath, json);
            using var input = ComparisonSceneImport.OpenSource(sourcePath);
            HostProject project = await ComparisonSceneImport.ReadAsync(input, CancellationToken.None);
            var main = project.Timelines[0];
            var nested = project.Timelines[1];
            var reference = main.Items.OfType<SceneItem>().Single();
            var still = main.Items.OfType<ImageItem>().Single();
            try
            {
                ComparisonSceneImport.AddAsNewScenes(info, before, project, sourcePath, new CancellationToken(true));
                throw new Exception("Cancelled import was accepted.");
            }
            catch (OperationCanceledException) { }
            Require(ReferenceEquals(before, scenes.Timelines), "Cancelled import changed the destination.");

            var imported = ComparisonSceneImport.AddAsNewScenes(info, before, project, sourcePath, CancellationToken.None);
            Require(ReferenceEquals(imported, main) && scenes.Timelines.SequenceEqual([current, main, nested]) &&
                current.ID == nestedId && current.CurrentFrame == 3 && nested.ID != nestedId && main.ID != originalMainId &&
                reference.SceneId == nested.ID && reference.Frame == 12 && reference.Layer == 2 && reference.Length == 7 &&
                still.FilePath == Path.Combine(root, "media", "still.png") && still.Frame == 22 && still.Layer == 1,
                "Import did not preserve existing scenes and remap incoming scenes and items.");
            adapter!.RefreshChoices();
            await adapter.ResolveAsync(main.ID.ToString(), current.ID.ToString(), CancellationToken.None);
            Require(await File.ReadAllTextAsync(sourcePath) == json, "Import modified the source file.");

            try
            {
                ComparisonSceneImport.AddAsNewScenes(info, before, project, sourcePath, CancellationToken.None);
                throw new Exception("A stale destination was accepted.");
            }
            catch (InvalidOperationException) { }
            Require(undo.IsUndoable, "Import was not registered as a native undo.");
            await undo.UndoAsync();
            Require(scenes.Timelines.SequenceEqual([current]) && current.CurrentFrame == 3 &&
                !undo.IsUndoable, "One undo did not restore the original scene list.");
        }
        finally { TimelineContextService.Info = saved; }
    });

    private static Task CompareTracksAsync() => WithWindowAsync(null, (window, workspace, _, _) =>
    {
        workspace.SetScene(PreviewComparisonSide.A, "original", TimeSpan.FromSeconds(5));
        workspace.SetScene(PreviewComparisonSide.B, "current", TimeSpan.FromSeconds(8));
        workspace.SetDefaultOffset(TimeSpan.FromSeconds(-2));
        workspace.SetSection(null, new ComparisonOffset(TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(1)));
        Require(workspace.CurrentTrackRanges().SequenceEqual(new[] { (2d, 6d), (6d, 7d) }),
            "The current track did not follow its active offsets.");
        Require(workspace.SeekMaximumSeconds == 7, "An offset outside its segment extended the ruler.");
        Control<Slider>(window, "CommonSeekBar").Value = 4;
        Require(workspace.CommonTime == TimeSpan.FromSeconds(4) && workspace.CurrentTimeLabel.StartsWith("00:00:02"),
            "The ruler and the comparison time were not synchronized.");

        var ruler = (ComparisonTimeRuler)Control<Border>(window, "TimelineRulerHost").Child;
        ruler.Measure(new Size(452, 60));
        ruler.Arrange(new Rect(0, 0, 452, 60));
        var raster = new RenderTargetBitmap(452, 60, 96, 96, PixelFormats.Pbgra32);
        raster.Render(ruler);
        var pixel = new byte[4];
        raster.CopyPixels(new Int32Rect(100, 32, 1, 1), pixel, 4, 0);
        Require(pixel[0] == Colors.RoyalBlue.B && pixel[2] == Colors.RoyalBlue.R,
            "The original track was not drawn.");
        raster.CopyPixels(new Int32Rect(165, 50, 1, 1), pixel, 4, 0);
        Require(pixel[0] == Colors.Teal.B && pixel[2] == Colors.Teal.R,
            "The offset current track was not drawn.");
        return Task.CompletedTask;
    });

    private static Task ExportedFramesAsync() => WithWindowAsync(null, async (_, _, root, _) =>
    {
        var original = Path.Combine(root, "元画像.png");
        var current = Path.Combine(root, "現画像.png");
        var wrongSize = Path.Combine(root, "別の解像度.png");
        var invalid = Path.Combine(root, "壊れた画像.png");
        WritePng(original, 2, [0, 0, 0, 255, 8, 16, 32, 255]);
        WritePng(current, 2, [0, 0, 0, 255, 8, 16, 64, 255]);
        WritePng(wrongSize, 1, [1, 2, 3, 255]);
        File.WriteAllText(invalid, "not an image");
        var before = File.ReadAllBytes(original);
        var beforeCurrent = File.ReadAllBytes(current);

        var window = new ExportedFrameComparisonWindow();
        try
        {
            window.SetFiles(original, current);
            await window.CompareAsync();
            var difference = Control<Image>(window, "DifferenceImage");
            var status = Control<TextBlock>(window, "ComparisonStatus");
            Require(difference.Source is BitmapSource { IsFrozen: true } && status.Text.Contains("1 / 2"),
                "The exported images did not produce the expected change count.");
            var mask = new byte[8];
            ((BitmapSource)difference.Source!).CopyPixels(mask, 8, 0);
            Require(mask.SequenceEqual(new byte[] { 24, 24, 24, 255, 255, 24, 255, 255 }),
                "The mask did not highlight the changed pixel.");

            window.SetFiles(original, original);
            Require(difference.Source is null, "Selecting a new input retained the old difference.");
            await window.CompareAsync();
            Require(status.Text.Contains("全画素が一致"), "Identical frames were not recognized.");
            window.SetFiles(original, wrongSize);
            await window.CompareAsync();
            Require(difference.Source is null && status.Text.Contains("縦横サイズ"), "The dimension mismatch was not reported safely.");
            window.SetFiles(original, invalid);
            await window.CompareAsync();
            Require(difference.Source is null && status.Text.Contains("読み込めません"), "The invalid PNG was not handled.");
            Require(before.SequenceEqual(File.ReadAllBytes(original)) && beforeCurrent.SequenceEqual(File.ReadAllBytes(current)),
                "Comparing files altered the inputs.");
        }
        finally { window.Close(); }

        static void WritePng(string path, int width, byte[] pixels)
        {
            var bitmap = BitmapSource.Create(width, 1, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
            encoder.Save(file);
        }
    });

    private static Task PersistTimingAsync() => WithWindowAsync(null, async (window, workspace, root, original) =>
    {
        SetText(window, "FixedOffsetInput", "-00:00:00.5");
        Click(window, "ApplyFixedOffsetButton");
        AddSection(window, "00:01:00", "+00:00:02");
        var originalBytes = File.ReadAllBytes(original);
        await window.SaveTimingAsync(original);
        Require(Error(window).Contains("保存先") && originalBytes.SequenceEqual(File.ReadAllBytes(original)),
            "Saving timing was allowed to modify the selected PF.");

        var path = Path.Combine(root, "timing.json");
        await window.SaveTimingAsync(path);
        var saved = File.ReadAllBytes(path);
        foreach (var name in new[] { "timing.json:other.json", "CON.json", "suffix.json." })
        {
            await window.SaveTimingAsync(Path.Combine(root, name));
            Require(Error(window).Contains("保存先") && saved.SequenceEqual(File.ReadAllBytes(path)) &&
                Directory.EnumerateFiles(root, ".ymmpm-comparison-*.tmp").Any() == false,
                "A nonordinary destination reached timing publication.");
        }
        workspace.SetDefaultOffset(TimeSpan.FromSeconds(12));
        await window.SaveTimingAsync(path);
        Require(Error(window).Contains("同名") && saved.SequenceEqual(File.ReadAllBytes(path)),
            "A duplicate timing path overwrote an earlier copy.");
        await window.LoadTimingAsync(path);
        Require(workspace.DefaultOffset == TimeSpan.FromMilliseconds(-500) &&
            workspace.Sections is [{ Start.TotalSeconds: 60d, Offset.TotalSeconds: 2d }] &&
            Control<TextBox>(window, "FixedOffsetInput").Text == "-00:00:00.5000000",
            "Loading copied timing did not update the workspace and editor.");

        var broken = Path.Combine(root, "invalid.json");
        await File.WriteAllTextAsync(broken, """{"Version":1,"DefaultOffsetTicks":0,"Sections":[{"StartTicks":1,"OffsetTicks":0},{"StartTicks":1,"OffsetTicks":4}]}""");
        await window.LoadTimingAsync(broken);
        Require(Error(window).Contains("ファイル形式") && workspace.Sections.Count == 1 &&
            workspace.DefaultOffset == TimeSpan.FromMilliseconds(-500), "A malformed file replaced accepted timing.");
    });

    private static Task RenderPairAsync()
    {
        var synthetic = new SyntheticPreviewProvider();
        return WithWindowAsync(synthetic, async (window, workspace, _, _) =>
        {
            Require(Control<TextBlock>(window, "DisconnectedNotice").Visibility == Visibility.Collapsed &&
                Control<Button>(window, "RefreshPreviewButton").IsEnabled, "Synthetic UI did not connect its supplied provider.");
            workspace.SetSection(null, new(TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(200)));
            Control<Slider>(window, "CommonSeekBar").Value = 0.505;
            await workspace.RefreshPreviewAsync();
            Require(synthetic.LastAlignment is { FrameA: 12, FrameB: 21 } &&
                Control<Image>(window, "OriginalPreview").Source is not null &&
                Control<Image>(window, "CurrentPreview").Source is not null &&
                workspace.OriginalTimeLabel.StartsWith("00:00:00.5000000") &&
                workspace.CurrentTimeLabel.StartsWith("00:00:00.7000000") &&
                workspace.CurrentTimeLabel.Contains("フレーム 21"), "Synthetic images or FPS-aligned times were not shown.");
            var difference = Control<Image>(window, "DifferencePreview");
            Require(difference.Source is BitmapSource { IsFrozen: true } &&
                Control<TextBlock>(window, "DifferenceStatusText").Text.Contains("1 / 1"),
                "Live difference or change count was not presented in the window.");
            var pixel = new byte[4];
            ((BitmapSource)difference.Source!).CopyPixels(pixel, 4, 0);
            Require(pixel.SequenceEqual(new byte[] { 255, 24, 255, 255 }), "The live difference did not highlight the changed pixel.");

            Control<Slider>(window, "CommonSeekBar").Value = 0.8;
            Require(difference.Source is null && workspace.DifferenceStatus.Length == 0, "The previous live difference survived a seek.");
            Click(window, "RefreshPreviewButton");
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            Require(synthetic.RenderCount == 1 && workspace.CurrentTimeLabel.Contains("範囲外") &&
                workspace.OriginalTimeLabel.Contains("フレーム 19") && workspace.OriginalImage is null &&
                Control<Image>(window, "CurrentPreview").Source is null, "A prior image survived an out-of-range seek.");

            synthetic.Failure = new IOException("private provider detail");
            Control<Slider>(window, "CommonSeekBar").Value = 0.5;
            Click(window, "RefreshPreviewButton");
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            Require(workspace.PreviewStatus.Contains("取得できませんでした") &&
                !workspace.PreviewStatus.Contains("private provider detail") && workspace.OriginalImage is null,
                "Renderer failure was not displayed safely.");
        });
    }

    private static Task LiveDifferenceResolutionAsync()
    {
        var synthetic = new SyntheticPreviewProvider();
        return WithWindowAsync(synthetic, async (window, workspace, _, _) =>
        {
            var original = SyntheticPreviewProvider.NewImages().Original!;
            synthetic.Images = new(original, original);
            await workspace.RefreshPreviewAsync();
            Require(workspace.DifferenceImage is not null && workspace.DifferenceStatus == "変更なし",
                "Identical frames were not recognized in the live viewer.");

            var wider = BitmapSource.Create(2, 1, 96, 96, PixelFormats.Pbgra32, null, new byte[8], 8);
            wider.Freeze();
            synthetic.Images = new(original, wider);
            await workspace.RefreshPreviewAsync();
            Require(ReferenceEquals(original, workspace.OriginalImage) && ReferenceEquals(wider, workspace.CurrentImage) &&
                Control<Image>(window, "DifferencePreview").Source is null && workspace.DifferenceStatus.Contains("解像度"),
                "A resolution mismatch replaced the normal previews or left a stale difference.");
        });
    }

    private static Task DifferenceVisibilityAsync()
    {
        var synthetic = new SyntheticPreviewProvider();
        return WithWindowAsync(synthetic, async (window, workspace, _, _) =>
        {
            const int width = 3840;
            const int height = 2160;
            var a = new byte[width * height * 4];
            var b = new byte[a.Length];
            a[2] = 128; // Invisible under zero alpha on both sides.
            b[7] = 255; // A single alpha-only change is still visible.
            synthetic.Images = new(Create(a), Create(b));
            await workspace.RefreshPreviewAsync();
            Require(workspace.DifferenceStatus.Contains("1 /") &&
                workspace.DifferenceStatus.Contains("<" + $"{0.0001:0.####}%"), "A nonzero sparse change was rounded to zero.");
            var image = Control<Image>(window, "DifferencePreview");
            var check = Control<CheckBox>(window, "DifferenceActualSize");
            Require(image.Stretch == Stretch.Uniform, "Default difference view did not fit the image.");
            check.IsChecked = true;
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            Require(image.Stretch == Stretch.None, "The live difference did not switch to actual size.");
            var pixels = new byte[8];
            ((BitmapSource)image.Source).CopyPixels(new Int32Rect(0, 0, 2, 1), pixels, 8, 0);
            Require(pixels.SequenceEqual(new byte[] { 24, 24, 24, 255, 255, 24, 255, 255 }),
                "The sparse mask did not ignore hidden RGB or lost the visible alpha change.");

            BitmapSource Create(byte[] bytes)
            {
                var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, bytes, width * 4);
                bitmap.Freeze();
                return bitmap;
            }
        });
    }

    private static Task EqualBlocksAsync() => WithWindowAsync(null, (_, _, _, _) =>
    {
        const int width = 8193;
        var a = new byte[width * 4];
        var b = new byte[a.Length];
        b[4096 * 4 + 3] = 255;
        b[^4] = 255;
        b[^1] = 255;
        var difference = PreviewDifferenceImage.Create(width, 1, a, b, CancellationToken.None);
        Require(difference.Metrics.ChangedPixels == 2 && difference.Metrics.TotalAbsoluteChannelDifference == 765,
            "Skipping matching blocks changed the difference metrics.");
        var pixels = new byte[a.Length];
        difference.Image.CopyPixels(pixels, pixels.Length, 0);
        for (int x = 0; x < width; x++)
        {
            bool marked = x is 4096 or width - 1;
            int offset = x * 4;
            Require(pixels[offset] == (marked ? 255 : 24) && pixels[offset + 1] == 24 &&
                pixels[offset + 2] == pixels[offset] && pixels[offset + 3] == 255, "The full-resolution mask changed.");
        }
        return Task.CompletedTask;
    });

    private static Task LoadedTimingRefreshAsync()
    {
        var synthetic = new SyntheticPreviewProvider();
        return WithWindowAsync(synthetic, async (window, workspace, root, _) =>
        {
            await workspace.RefreshPreviewAsync();
            Require(workspace.DifferenceImage is not null && synthetic.LastAlignment?.FrameB == 0, "Initial difference was missing.");
            var path = Path.Combine(root, "new-offset.json");
            await new ComparisonTiming(TimeSpan.FromMilliseconds(300), []).SaveCopyAsync(path, CancellationToken.None);
            var refreshed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            workspace.PropertyChanged += (_, _) =>
            {
                if (workspace.DifferenceImage is not null && synthetic.LastAlignment?.FrameB == 9)
                    refreshed.TrySetResult();
            };
            await window.LoadTimingAsync(path);
            await refreshed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Require(synthetic.RenderCount == 2, "Loading timing did not refresh exactly once.");
        });
    }

    private static Task FinalSeekAsync()
    {
        var synthetic = new SyntheticPreviewProvider
        {
            Sources = new(Original with { FrameRate = new(30, 1), FrameCount = 60 }, Current with { FrameCount = 60 }),
        };
        return WithWindowAsync(synthetic, async (window, workspace, _, _) =>
        {
            await workspace.RefreshPreviewAsync();
            var seek = Control<Slider>(window, "CommonSeekBar");
            seek.Value = seek.Maximum;
            await workspace.RefreshPreviewAsync();
            Require(workspace.CommonTime == TimeSpan.FromSeconds(2) - TimeSpan.FromTicks(1) &&
                synthetic.LastAlignment is { FrameA: 59, FrameB: 59 } && workspace.DifferenceImage is not null,
                "The right edge did not display the final frame pair.");

            SetText(window, "CommonTimeInput", "00:00:02");
            Click(window, "ApplyTimeButton");
            Click(window, "RefreshPreviewButton");
            Require(workspace.DifferenceImage is null && workspace.PreviewStatus.Contains("両方のフレーム"),
                "An explicit out-of-range time was silently clamped.");

            // At 25 fps, 7/25 is represented by a double just above an exact tick boundary.
            synthetic.Sources = new(Original with { FrameRate = new(25, 1), FrameCount = 7 },
                Current with { FrameRate = new(25, 1), FrameCount = 7 });
            seek.Value = 0;
            await workspace.RefreshPreviewAsync();
            seek.Value = seek.Maximum;
            await workspace.RefreshPreviewAsync();
            Require(workspace.CommonTime == TimeSpan.FromMilliseconds(280) - TimeSpan.FromTicks(1) &&
                synthetic.LastAlignment is { FrameA: 6, FrameB: 6 } && workspace.DifferenceImage is not null,
                "A fractional-duration endpoint requested a nonexistent frame.");

            synthetic.Sources = new(Original with { FrameCount = 15 }, Current with { FrameRate = new(24, 1), FrameCount = 15 });
            seek.Value = 0;
            await workspace.RefreshPreviewAsync();
            workspace.SetDefaultOffset(TimeSpan.FromTicks(1));
            seek.Value = seek.Maximum;
            await workspace.RefreshPreviewAsync();
            Require(workspace.CommonTime == TimeSpan.FromMilliseconds(625) - TimeSpan.FromTicks(2) &&
                synthetic.LastAlignment is { FrameA: 14, FrameB: 14 } && workspace.DifferenceImage is not null,
                "The right edge ignored a one-tick offset.");
        });
    }

    private static Task CancelCaptureAsync()
    {
        var pending = new TaskCompletionSource<ComparisonPreviewImages>(TaskCreationOptions.RunContinuationsAsynchronously);
        var synthetic = new SyntheticPreviewProvider { Pending = pending };
        return WithWindowAsync(synthetic, async (window, workspace, _, _) =>
        {
            var old = workspace.RefreshPreviewAsync();
            Require(Control<Button>(window, "CancelPreviewButton").IsEnabled, "Cancel operation is unavailable.");
            Click(window, "CancelPreviewButton");
            Control<Slider>(window, "CommonSeekBar").Value = 0.25;
            Require(synthetic.RequestToken.IsCancellationRequested && !workspace.CanRender,
                "Provider was not cancelled or could overlap a pending capture.");
            pending.SetResult(SyntheticPreviewProvider.NewImages());
            await old;
            Require(workspace.OriginalImage is null && workspace.CurrentImage is null &&
                workspace.DifferenceImage is null && workspace.CanRender,
                "A cancelled stale capture reached the preview.");
            synthetic.Pending = null;
            await workspace.RefreshPreviewAsync();
            Require(synthetic.LastAlignment is { FrameA: 6, FrameB: 7 } && workspace.CurrentImage is not null,
                "The workspace could not retry at the new time.");
        });
    }

    private static Task ProgressivePreviewAsync()
    {
        var synthetic = new SyntheticPreviewProvider();
        return WithWindowAsync(synthetic, async (_, workspace, _, _) =>
        {
            bool ready = false;
            await workspace.RefreshPreviewAsync(previewReady: () =>
            {
                Require(workspace.OriginalImage is not null && workspace.CurrentImage is not null &&
                    workspace.DifferenceImage is null, "The preview pair was not published ahead of the difference.");
                ready = true;
                workspace.HostChanged();
            });
            Require(ready && workspace.OriginalImage is null && workspace.CurrentImage is null &&
                workspace.DifferenceImage is null, "The invalidated comparison republished its frames.");
        });
    }

    private static Task PlaybackSnapshotAsync()
    {
        var synthetic = new SyntheticPreviewProvider();
        return WithWindowAsync(synthetic, async (_, workspace, _, _) =>
        {
            await workspace.RefreshPlaybackPreviewAsync(TimeSpan.Zero);
            var old = (workspace.OriginalImage, workspace.CurrentImage, workspace.DifferenceImage);
            Require(old.DifferenceImage is not null, "The first playback difference was not published.");
            var gate = new TaskCompletionSource<ComparisonPreviewImages>();
            synthetic.Pending = gate;
            var next = workspace.RefreshPlaybackPreviewAsync(TimeSpan.FromMilliseconds(500));
            Require(workspace.CommonTime == TimeSpan.FromMilliseconds(500) &&
                workspace.OriginalTimeLabel.Contains("フレーム 0") &&
                old == (workspace.OriginalImage, workspace.CurrentImage, workspace.DifferenceImage),
                "Pending playback rendered mismatched timestamps or cleared the complete comparison.");
            gate.SetResult(SyntheticPreviewProvider.NewImages());
            await next;
            Require(workspace.OriginalTimeLabel.Contains("フレーム 12") &&
                workspace.CurrentTimeLabel.Contains("フレーム 15") &&
                workspace.DifferenceImage is not null && !ReferenceEquals(old.DifferenceImage, workspace.DifferenceImage),
                "The completed sample did not publish its matching frames and difference.");
        });
    }

    private static Task WithWindowAsync(SyntheticPreviewProvider? provider,
        Func<ProjectComparisonWindow, ProjectComparisonWorkspace, string, string, Task> run) =>
        Program.WpfTestHost.RunAsync(async () =>
        {
            var root = Directory.CreateTempSubdirectory("pmcompare");
            ProjectComparisonWindow? window = null;
            try
            {
                var a = Path.Combine(root.FullName, "original.ymmp");
                var b = Path.Combine(root.FullName, "current.ymmp");
                await File.WriteAllTextAsync(a, """{"Name":"original"}""");
                await File.WriteAllTextAsync(b, """{"Name":"current"}""");
                var workspace = new ProjectComparisonWorkspace(provider);
                workspace.SetProject(PreviewComparisonSide.A, a);
                workspace.SetProject(PreviewComparisonSide.B, b);
                window = new ProjectComparisonWindow(workspace);
                await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                await run(window, workspace, root.FullName, a);
                Require(await File.ReadAllTextAsync(a) == """{"Name":"original"}""" &&
                    await File.ReadAllTextAsync(b) == """{"Name":"current"}""", "Comparison modified the PFs.");
                return true;
            }
            finally
            {
                window?.Close();
                root.Delete(recursive: true);
            }
        });

    private static void AddSection(ProjectComparisonWindow window, string start, string offset)
    {
        SetText(window, "SectionStartInput", start);
        SetText(window, "SectionOffsetInput", offset);
        Click(window, "AddSectionButton");
    }

    private static T Control<T>(Window window, string name) where T : class =>
        window.FindName(name) as T ?? throw new InvalidOperationException($"Comparison control missing: {name}");

    private static string Error(ProjectComparisonWindow window) => Control<TextBlock>(window, "EditStatus").Text;

    private static void SetText(ProjectComparisonWindow window, string name, string text) =>
        Control<TextBox>(window, name).Text = text;

    private static void Click(ProjectComparisonWindow window, string name) =>
        Control<Button>(window, name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void Require(bool condition, string error)
    {
        if (!condition) throw new InvalidOperationException(error);
    }

    private sealed class SyntheticPreviewProvider : IProjectComparisonPreviewProvider
    {
        internal PreviewFrameAlignment? LastAlignment { get; private set; }
        internal int RenderCount { get; private set; }
        internal CancellationToken RequestToken { get; private set; }
        internal TaskCompletionSource<ComparisonPreviewImages>? Pending { get; set; }
        internal IOException? Failure { get; set; }
        internal ComparisonPreviewImages? Images { get; set; }
        internal ComparisonPreviewSources Sources { get; set; } = new(Original, Current);

        public ValueTask<ComparisonPreviewSources> ResolveAsync(string original, string current, CancellationToken token)
        {
            Require(original != current, "Comparison did not pass distinct PF paths.");
            return ValueTask.FromResult(Sources);
        }

        public ValueTask<ComparisonPreviewImages> RenderAsync(ComparisonPreviewSources sources,
            PreviewFrameAlignment alignment, CancellationToken token)
        {
            RenderCount++;
            RequestToken = token;
            LastAlignment = alignment;
            if (Failure is not null) throw Failure;
            return Pending is { } delayed ? new(delayed.Task) : ValueTask.FromResult(Images ?? NewImages());
        }

        internal static ComparisonPreviewImages NewImages() => new(FrozenPixel(10), FrozenPixel(20));

        private static BitmapSource FrozenPixel(byte red)
        {
            var image = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Pbgra32, null, new byte[] { 0, 0, red, 255 }, 4);
            image.Freeze();
            return image;
        }
    }
}
