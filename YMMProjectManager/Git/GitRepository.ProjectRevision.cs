using System.IO;
using System.Text;

namespace YMMProjectManager.Infrastructure.Git;

public sealed partial class GitRepository
{
    internal async Task<string> ReadProjectRevisionAsync(string projectPath, string commit,
        GitRepositoryIdentity identity, int byteLimit, CancellationToken token)
    {
        if (!IsObjectId(commit) || !Path.IsPathFullyQualified(projectPath) || !IsYmmpPath(projectPath))
            throw new InvalidDataException("比較対象のコミットと .ymmp のパスを確認してください。");
        var relative = ReadExplicitIndexPaths([Path.GetRelativePath(directory, projectPath)])[0];
        using var lease = HasDirectRepository() ? GitRepositoryLease.TryOpen(directory) : null;
        if (lease is null || lease.Identity != identity)
            throw new InvalidOperationException("履歴を確認したリポジトリが変わりました。履歴を開き直してください。");
        if (!HasOrdinaryPublicationObjectStore())
            throw new InvalidOperationException("ローカルのGitオブジェクト保管先を安全に確認できませんでした。");

        var listing = await InspectPublicationGitAsync(
            ["--literal-pathspecs", "ls-tree", "--full-tree", "-z", commit + "^{commit}", "--", relative],
            token).ConfigureAwait(false);
        var entries = listing.StandardOutput.Split('\0');
        var separator = entries[0].IndexOf('\t');
        if (!listing.Success || entries.Length != 2 || entries[^1].Length != 0 || separator < 0 ||
            !entries[0][(separator + 1)..].Equals(relative, StringComparison.Ordinal))
            throw new InvalidDataException("選択したコミットに、現在と同じパスの .ymmp がありません。");
        var fields = entries[0][..separator].Split(' ');
        if (fields.Length != 3 || fields[0] is not ("100644" or "100755") || fields[1] != "blob" || !IsObjectId(fields[2]))
            throw new InvalidDataException("コミット内の .ymmp は通常のファイルではありません。");

        string? json = null;
        var blob = await InspectPublicationGitAsync(["cat-file", "blob", fields[2]], token, rawOutput: async (stream, deadline) =>
        {
            using var data = new MemoryStream();
            var buffer = new byte[8192];
            int read;
            while ((read = await stream.ReadAsync(buffer, deadline).ConfigureAwait(false)) > 0)
            {
                if (data.Length + read > byteLimit) return;
                data.Write(buffer, 0, read);
            }
            data.Position = 0;
            using var reader = new StreamReader(data, new UTF8Encoding(false, true));
            json = await reader.ReadToEndAsync(deadline).ConfigureAwait(false);
        }).ConfigureAwait(false);
        if (!blob.Success || string.IsNullOrEmpty(json))
            throw new InvalidDataException("コミット内の .ymmp を読み込めません。ファイルの形式とサイズを確認してください。");
        return json;
    }
}
