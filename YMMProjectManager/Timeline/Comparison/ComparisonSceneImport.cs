using System.Collections.Immutable;
using System.IO;
using System.Text;
using System.Text.Json;
using YMMProjectManager.Infrastructure;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;
using HostProject = YukkuriMovieMaker.Project.Project;

namespace YMMProjectManager.Application.PreviewComparison;

internal static class ComparisonSceneImport
{
    internal const int MaxProjectBytes = 64 * 1024 * 1024;

    internal sealed class Source(string path, FileStream stream, OwnedFilePublication.DirectoryFence directory) : IDisposable
    {
        internal string Path { get; } = path;
        internal Stream Stream { get; } = stream;

        public void Dispose()
        {
            try { stream.Dispose(); }
            finally { directory.Dispose(); }
        }
    }

    internal static Source OpenSource(string path)
    {
        path = ComparisonFilePaths.GetLocalFile(path);
        if (!string.Equals(Path.GetExtension(path), ".ymmp", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("取り込む .ymmp ファイルを選択してください。");
        var directory = OwnedFilePublication.DirectoryFence.Open(Path.GetDirectoryName(path)!, enforceShare: true);
        try
        {
            return new(path, new FileStream(OwnedFilePublication.OpenOrdinaryPath(path, false, false), FileAccess.Read), directory);
        }
        catch
        {
            directory.Dispose();
            throw;
        }
    }

    internal static async Task<HostProject> ReadAsync(Source sourceFile, CancellationToken token)
    {
        var file = sourceFile.Stream;
        if (file.Length is 0 or > MaxProjectBytes)
            throw new InvalidDataException("取り込む .ymmp ファイルのサイズを確認してください。上限は64 MiBです。");
        using var reader = new StreamReader(file, new UTF8Encoding(false, true), leaveOpen: true);
        var json = await reader.ReadToEndAsync(token);
        return Parse(json, sourceFile.Path, token);
    }

    internal static HostProject Parse(string json, string sourcePath, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 128 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("YMM4のプロジェクト形式を確認できません。");
        JsonElement[] timelines = root.TryGetProperty("Timelines", out var collection) &&
            collection.ValueKind == JsonValueKind.Array && collection.GetArrayLength() > 0
            ? collection.EnumerateArray().ToArray()
            : root.TryGetProperty("Timeline", out var legacy) && legacy.ValueKind == JsonValueKind.Object ? [legacy] : [];
        if (timelines.Length == 0)
            throw new InvalidDataException("取り込めるシーンがありません。");

        // Use the same reader as YMM4. The caller explicitly confirms the source before loading it.
        var project = YukkuriMovieMaker.Json.Json.LoadFromText<HostProject>(json)
            ?? throw new InvalidDataException("プロジェクトを読み込めませんでした。");
        project.LoadOldTimeline();
        if (project.Timelines.Count != timelines.Length)
            throw new InvalidDataException("元プロジェクトのシーンをすべて読み込めませんでした。");
        for (int i = 0; i < timelines.Length; i++)
        {
            var source = timelines[i];
            if (source.ValueKind != JsonValueKind.Object ||
                (source.TryGetProperty("Items", out var items) &&
                (items.ValueKind != JsonValueKind.Array || items.GetArrayLength() != project.Timelines[i].Items.Count)) ||
                project.Timelines[i].Items.Any(item => item is null))
                throw new InvalidDataException("元プロジェクトのアイテムをすべて読み込めませんでした。");
        }

        project.ReplaceFilePath(sourcePath);
        return project;
    }

    internal static Timeline AddAsNewScenes(TimelineToolInfo initial, ImmutableList<Timeline> previous,
        HostProject project, string sourcePath, CancellationToken token, bool requireLocalAssets = false)
    {
        var scenes = initial.Scenes;
        ValidateDestination();
        var incoming = project.Timelines.ToArray();
        if (incoming.Length == 0 || incoming.Any(timeline => timeline.ID == Guid.Empty || timeline.VideoInfo.FPS <= 0) ||
            incoming.Select(timeline => timeline.ID).Distinct().Count() != incoming.Length)
            throw new InvalidDataException("元プロジェクトのシーンIDまたはフレームレートを確認できません。");
        if (incoming.Any(timeline => previous.Any(existing => ReferenceEquals(existing, timeline))))
            throw new InvalidDataException("元シーンは編集中のシーンから独立している必要があります。");

        var used = previous.Select(timeline => timeline.ID).ToHashSet();
        var ids = new Dictionary<Guid, Guid>();
        foreach (var timeline in incoming)
        {
            Guid id;
            do { id = Guid.NewGuid(); } while (!used.Add(id));
            ids.Add(timeline.ID, id);
        }
        var sceneItems = incoming.SelectMany(timeline => timeline.Items).OfType<SceneItem>().ToArray();
        if (sceneItems.Any(item => item.SceneId != Guid.Empty && !ids.ContainsKey(item.SceneId)))
            throw new InvalidDataException("元プロジェクト内に見つからないシーン参照があります。");

        var directory = Path.GetDirectoryName(sourcePath)!;
        var existingCharacters = previous.SelectMany(timeline => timeline.Items).Select(item => item switch
        {
            VoiceItem voice => voice.Character,
            TachieItem tachie => tachie.Character,
            TachieFaceItem face => face.Character,
            _ => null,
        }).OfType<Character>().Distinct().ToLookup(character => character.Name);
        var matchedCharacters = new Dictionary<string, Character>();
        foreach (var timeline in incoming)
        {
            token.ThrowIfCancellationRequested();
            timeline.ID = ids[timeline.ID];
            timeline.Name = $"比較元｜{timeline.Name}";
            foreach (var item in timeline.Items)
            {
                token.ThrowIfCancellationRequested();
                item.SetFPS(timeline.VideoInfo.FPS);
                switch (item)
                {
                    case VoiceItem voice when voice.CharacterName is { Length: > 0 } name:
                        voice.Character = FindCharacter(name);
                        break;
                    case TachieItem tachie when tachie.CharacterName is { Length: > 0 } name:
                        tachie.Character = FindCharacter(name);
                        break;
                    case TachieFaceItem face when face.CharacterName is { Length: > 0 } name:
                        face.Character = FindCharacter(name);
                        break;
                }
                RebaseItemFiles(item);
            }
            timeline.RefreshTimelineLengthAndMaxLayer();
        }
        foreach (var item in sceneItems)
            if (item.SceneId != Guid.Empty) item.SceneId = ids[item.SceneId];
        var selected = incoming[Math.Clamp(project.SelectedTimelineIndex, 0, incoming.Length - 1)];

        // One collection update and one undo record, like YMM4's own scene edit.
        ValidateDestination();
        using var busy = initial.AsyncAwaitStatus.Lock();
        ValidateDestination(holdingBusy: true);
        try
        {
            scenes.Timelines = previous.AddRange(incoming);
            initial.UndoRedoManager.Record();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("シーン追加の結果を確認できませんでした。YMM4のシーンタブを確認してから再実行してください。", ex);
        }
        return selected;

        void ValidateDestination(bool holdingBusy = false)
        {
            token.ThrowIfCancellationRequested();
            if (TimelineContextService.Info is not { } now || !ReferenceEquals(now.Scenes, scenes) ||
                !ReferenceEquals(now.Timeline, initial.Timeline) || !ReferenceEquals(scenes.Timelines, previous) ||
                !ReferenceEquals(now.AsyncAwaitStatus, initial.AsyncAwaitStatus) ||
                !ReferenceEquals(now.UndoRedoManager, initial.UndoRedoManager) ||
                !previous.Any(timeline => ReferenceEquals(timeline, initial.Timeline)) ||
                (!holdingBusy && now.AsyncAwaitStatus.IsBusy))
                throw new InvalidOperationException("編集中のプロジェクトが変わったか、YMM4が処理中です。");
        }

        Character FindCharacter(string name)
        {
            if (matchedCharacters.TryGetValue(name, out var resolved)) return resolved;
            var matches = project.Characters.Where(character => character is not null && character.Name == name).ToArray();
            if (matches.Length != 1)
                throw new InvalidDataException("元プロジェクト内のキャラクター設定を特定できません。");
            RebaseItemFiles(matches[0]);
            var existing = existingCharacters[name].ToArray();
            if (existing.Any(character => !character.DeepEqualsWithoutCharacterName(matches[0])))
                throw new InvalidDataException("編集中のプロジェクトに同名で設定が異なるキャラクターがあるため、取り込みを中止しました。");
            resolved = existing.FirstOrDefault() ?? matches[0];
            matchedCharacters.Add(name, resolved);
            return resolved;
        }

        void RebaseItemFiles(IFileItem resource)
        {
            foreach (var oldPath in resource.GetFiles().Where(path => !string.IsNullOrWhiteSpace(path)).Distinct().ToArray())
            {
                if (Path.IsPathFullyQualified(oldPath))
                {
                    if (requireLocalAssets) ComparisonFilePaths.GetLocalFile(oldPath);
                    continue;
                }
                if (Path.IsPathRooted(oldPath))
                    throw new InvalidDataException("素材に基準フォルダーを特定できないパスがあります。");
                var fullPath = Path.GetFullPath(oldPath, directory);
                if (requireLocalAssets) ComparisonFilePaths.GetLocalFile(fullPath);
                resource.ReplaceFile(oldPath, fullPath);
            }
        }
    }
}
