using System.Windows;
using YMMProjectManager.Application.PreviewComparison;

namespace YMMProjectManager.Presentation.Views;

public partial class ProjectListView
{
    private void OnCompareProjectsClick(object sender, RoutedEventArgs e)
    {
        var host = HostSceneComparisonPreview.TryCreate(Dispatcher);
        var window = new ProjectComparisonWindow(new ProjectComparisonWorkspace(host), host);
        if (Window.GetWindow(this) is { } owner) window.Owner = owner;
        window.Show();
    }
}
