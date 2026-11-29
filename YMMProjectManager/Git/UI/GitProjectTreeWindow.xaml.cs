using System.Windows;
using YMMProjectManager.Infrastructure.Git;

namespace YMMProjectManager.Presentation.Views;

public partial class GitProjectTreeWindow : Window
{
    internal GitProjectTreeWindow(string root, string paths)
    {
        InitializeComponent();
        var entries = BuildTree(paths);
        RepositoryPath.Text = root;
        ProjectTree.ItemsSource = entries;
        ProjectTree.Visibility = entries.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        EmptyMessage.Visibility = entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    internal sealed record Node(string Name)
    {
        public List<Node> Children { get; } = [];
    }

    internal static IReadOnlyList<Node> BuildTree(string paths)
    {
        var root = new Node("");
        var directories = new Dictionary<string, Node>(StringComparer.Ordinal) { [""] = root };
        foreach (var path in paths.Split('\0', StringSplitOptions.RemoveEmptyEntries)
                     .Where(GitRepository.IsYmmpPath).Distinct(StringComparer.Ordinal)
                     .OrderBy(path => path, StringComparer.Ordinal))
        {
            var parent = root;
            var parts = path.Split('/');
            var prefix = "";
            foreach (var folder in parts[..^1])
            {
                prefix += folder + "/";
                if (!directories.TryGetValue(prefix, out var child))
                {
                    child = new Node(folder);
                    directories.Add(prefix, child);
                    parent.Children.Add(child);
                }
                parent = child;
            }
            parent.Children.Add(new Node(parts[^1]));
        }
        return root.Children;
    }
}
