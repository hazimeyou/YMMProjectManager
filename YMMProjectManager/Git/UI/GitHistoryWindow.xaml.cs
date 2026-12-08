using System.Globalization;
using System.Windows;
using System.Windows.Controls;

namespace YMMProjectManager.Presentation.Views;

public partial class GitHistoryWindow : Window
{
    private readonly Action<GitHistoryWindow, Entry>? compareRevision;

    internal GitHistoryWindow(string projectPath, string output, Action<GitHistoryWindow, Entry>? compareRevision = null)
    {
        this.compareRevision = compareRevision;
        InitializeComponent();
        var entries = ReadEntries(output);
        RepositoryPath.Text = projectPath;
        HistorySummary.Text = entries.Count == 0
            ? "現在のブランチに、このパスの .ymmp のコミット履歴はありません。"
            : $"このパスのコミット履歴（直近 {entries.Count} 件）。改名前のパスは追跡しません。";
        Commits.ItemsSource = entries;
        CompareRevisionButton.Visibility = compareRevision is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnCommitSelected(object sender, SelectionChangedEventArgs e) =>
        CompareRevisionButton.IsEnabled = compareRevision is not null && Commits.SelectedItem is Entry;

    private void OnCompareRevisionClick(object sender, RoutedEventArgs e)
    {
        if (Commits.SelectedItem is Entry revision) compareRevision?.Invoke(this, revision);
    }

    internal sealed record Entry(string Hash, string Author, string Date, string Subject)
    {
        public string ShortHash => Hash[..10];
    }

    internal static IReadOnlyList<Entry> ReadEntries(string output)
    {
        var fields = output.Split('\0');
        if ((fields.Length - 1) % 4 != 0 || fields[^1].Length != 0)
            throw new FormatException("コミット履歴の形式を確認できませんでした。");

        var entries = new List<Entry>((fields.Length - 1) / 4);
        for (var i = 0; i < fields.Length - 1; i += 4)
        {
            var hash = fields[i];
            if (hash.Length is not (40 or 64) || !hash.All(char.IsAsciiHexDigit) ||
                !DateTimeOffset.TryParseExact(fields[i + 2], "yyyy-MM-dd'T'HH:mm:sszzz",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                throw new FormatException("コミット履歴の形式を確認できませんでした。");

            entries.Add(new Entry(hash, fields[i + 1], date.ToString("yyyy/MM/dd HH:mm zzz", CultureInfo.InvariantCulture),
                fields[i + 3]));
        }

        return entries;
    }
}
