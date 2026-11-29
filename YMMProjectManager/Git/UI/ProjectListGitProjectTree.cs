using System.Windows.Input;
using YMMProjectManager.Presentation.Views;

namespace YMMProjectManager.Presentation.ViewModels;

public sealed partial class ProjectListViewModel
{
    public ICommand OpenGitProjectTreeCommand { get; }

    private Task OpenGitProjectTreeAsync() => ExecuteToolAsync("Git", async token =>
    {
        var project = SelectedProject;
        if (project is null) return;
        var location = await LocateProjectGitRootAsync(project, token);
        if (!ReferenceEquals(project, SelectedProject)) return;
        if (location is not { } repository)
        {
            GitStatus = ".ymmp のプロジェクトとGitリポジトリを確認してください。";
            return;
        }

        var result = await repository.Repository.ListProjectFilesAsync(token);
        token.ThrowIfCancellationRequested();
        if (!ReferenceEquals(project, SelectedProject)) return;
        if (!result.Success)
        {
            GitStatus = "Gitのファイル一覧を取得できませんでした。";
            return;
        }

        var window = new GitProjectTreeWindow(repository.Root, result.StandardOutput);
        if (GetActiveWindow() is { } owner)
            window.Owner = owner;
        window.Show();
    });
}
