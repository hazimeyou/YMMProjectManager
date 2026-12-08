using System.IO;
using YMMProjectManager.Application;

namespace YMMProjectManager.Infrastructure;

// Each open list maintains its own chain of unsaved edits.
internal sealed class ProjectListSaveSession(IProjectRepository repository)
{
    private string? readyDraftPath;

    internal async Task SaveEditsAsync(ProjectStore? baseline, ProjectStore local,
        IReadOnlyDictionary<string, (Guid Id, string Hash)> additions)
    {
        if (repository is JsonProjectRepository json && baseline is { IsRecoverySafe: true } &&
            (readyDraftPath is not null || ProjectListRecovery.Fingerprint(baseline) != ProjectListRecovery.Fingerprint(local)))
        {
            // Even an edit reverted to the baseline must supersede its previous ready draft.
            var evidence = additions.ToDictionary(pair => pair.Key,
                pair => new ProjectListDrafts.Evidence(pair.Value.Id, pair.Value.Hash), StringComparer.OrdinalIgnoreCase);
            readyDraftPath = await json.WritePendingDraftAsync(baseline, local, evidence, readyDraftPath);
        }
        await PublishAsync(local);
    }

    // A reviewed merge publishes against its own disk revision using the existing draft.
    internal async Task PublishAsync(ProjectStore store)
    {
        if (readyDraftPath is not { } path || repository is not JsonProjectRepository json)
        {
            await repository.SaveAsync(store);
            return;
        }
        try
        {
            await json.SaveReadyDraftAsync(store, path);
        }
        catch
        {
            // Keep a ready predecessor for retry. A claimed draft goes through recovery.
            if (!File.Exists(path)) readyDraftPath = null;
            throw;
        }
        readyDraftPath = null;
    }
}
