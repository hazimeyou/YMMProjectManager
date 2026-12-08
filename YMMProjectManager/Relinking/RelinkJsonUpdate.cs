using System.IO;
using System.Text.Json;

namespace YMMProjectManager.Infrastructure.Relink;

// Utf8JsonReader supplies token boundaries; only selected value tokens are replaced.
//CSJ,class=RelinkJsonUpdate,再リンクJSON更新
internal static class RelinkJsonUpdate
{
    //CSJ,record=Target,対象
    private readonly record struct Target(int Start, int Length, string Path, bool DirectItem);
    private enum Position { Other, Project, Timelines, Timeline, Items, Item }

    //CSJ,method=Apply,適用する
    public static byte[] Apply(byte[] source, IReadOnlyList<RelinkRow> rows)
    {
        var targets = ReadTargets(source);
        var seen = new HashSet<int>();
        var replacements = new List<(Target Target, byte[] Bytes)>();
        foreach (var row in rows)
        {
            if (!seen.Add(row.RowIndex) || row.RowIndex < 0 || row.RowIndex >= targets.Count ||
                !string.Equals(row.OriginalPath, targets[row.RowIndex].Path, StringComparison.Ordinal) || !targets[row.RowIndex].DirectItem)
                throw new InvalidDataException("再リンク対象を特定できません。再読み込みしてください。");
            EnsureSupported(row);
            replacements.Add((targets[row.RowIndex], JsonSerializer.SerializeToUtf8Bytes(row.SelectedCandidate!)));
        }
        using var output = new MemoryStream();
        var cursor = 0;
        foreach (var (target, bytes) in replacements.OrderBy(x => x.Target.Start))
        {
            output.Write(source, cursor, target.Start - cursor);
            output.Write(bytes);
            cursor = target.Start + target.Length;
        }
        output.Write(source, cursor, source.Length - cursor);
        return output.ToArray();
    }

    internal static bool[] GetWritableRows(byte[] source, IReadOnlyList<string> scanOrder)
    {
        var targets = ReadTargets(source);
        if (targets.Count != scanOrder.Count || targets.Where((target, index) =>
            !string.Equals(target.Path, scanOrder[index], StringComparison.Ordinal)).Any())
            throw new InvalidDataException("再リンク対象の並びを確認できません。");
        return targets.Select(target => target.DirectItem).ToArray();
    }

    private static List<Target> ReadTargets(byte[] source)
    {
        var bom = source.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf }) ? 3 : 0;
        var reader = new Utf8JsonReader(source.AsSpan(bom), new JsonReaderOptions { CommentHandling = JsonCommentHandling.Disallow });
        if (!reader.Read()) throw new InvalidDataException("JSON が空です。");
        var targets = new List<Target>();
        Collect(ref reader, false, Position.Project, targets, bom);
        if (reader.Read()) throw new InvalidDataException("JSON の構造が不正です。");
        return targets;
    }

    internal static void EnsureSupported(RelinkRow row)
    {
        if ((UnsupportedReference(row.OriginalPath, row.TypeHint) ??
            UnsupportedReference(row.SelectedCandidate!, row.TypeHint)) is { } reason)
            throw new InvalidDataException(reason);
    }

    internal static string? UnsupportedReference(string path, string itemType)
    {
        var extension = Path.GetExtension(path);
        if (extension.Equals(".psd", StringComparison.OrdinalIgnoreCase))
            return "PSD のレイヤー参照は未検証のため更新できません。";
        if (extension.Equals(".png", StringComparison.OrdinalIgnoreCase) &&
            itemType.Contains("VideoItem", StringComparison.OrdinalIgnoreCase))
            return "PNG 連番の再リンクは未検証のため更新できません。";
        return null;
    }

    //CSJ,method=Collect,収集する
    private static void Collect(ref Utf8JsonReader reader, bool insideItems, Position position, List<Target> targets, int bom)
    {
        if (reader.TokenType == JsonTokenType.StartObject)
        {
            //CSJ,variable=names,名前一覧
            var names = new HashSet<string>(StringComparer.Ordinal);
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName) throw new InvalidDataException("JSON プロパティが不正です。");
                //CSJ,variable=name,名前
                var name = reader.GetString()!;
                if (!names.Add(name)) throw new InvalidDataException("重複した JSON プロパティがあるため安全に更新できません。");
                if (!reader.Read()) throw new InvalidDataException("JSON 値が不正です。");
                if (insideItems && name == "FilePath" && reader.TokenType == JsonTokenType.String)
                {
                    //CSJ,variable=path,パス
                    var path = reader.GetString();
                    if (!string.IsNullOrWhiteSpace(path))
                        targets.Add(new Target(checked((int)reader.TokenStartIndex + bom), checked((int)(reader.BytesConsumed - reader.TokenStartIndex)), path, position == Position.Item));
                }
                else
                {
                    var child = reader.TokenType == JsonTokenType.StartArray ? (position, name) switch
                    {
                        (Position.Project, "Timelines") => Position.Timelines,
                        (Position.Project or Position.Timeline, "Items") => Position.Items,
                        _ => Position.Other
                    } : Position.Other;
                    Collect(ref reader, insideItems || name == "Items", child, targets, bom);
                }
            }
            if (reader.TokenType != JsonTokenType.EndObject) throw new InvalidDataException("JSON オブジェクトが不正です。");
        }
        else if (reader.TokenType == JsonTokenType.StartArray)
        {
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                var child = reader.TokenType == JsonTokenType.StartObject ? position switch
                {
                    Position.Timelines => Position.Timeline,
                    Position.Items => Position.Item,
                    _ => Position.Other
                } : Position.Other;
                Collect(ref reader, insideItems, child, targets, bom);
            }
            if (reader.TokenType != JsonTokenType.EndArray) throw new InvalidDataException("JSON 配列が不正です。");
        }
    }
}
