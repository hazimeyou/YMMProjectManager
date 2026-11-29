using System.IO;
using System.Windows;
using Microsoft.Win32;
using YMMProjectManager.Application.PreviewComparison;

namespace YMMProjectManager.Presentation.Views;

public partial class ExportedFrameComparisonWindow : Window
{
    private string? originalPath;
    private string? currentPath;
    private CancellationTokenSource? comparison;
    private bool closed;

    public ExportedFrameComparisonWindow() => InitializeComponent();

    private void OnSelectOriginalClick(object sender, RoutedEventArgs e) => PickImage(original: true);
    private void OnSelectCurrentClick(object sender, RoutedEventArgs e) => PickImage(original: false);

    private void PickImage(bool original)
    {
        var picker = new OpenFileDialog
        {
            Title = original ? "元画像を選択" : "現画像を選択",
            Filter = "PNG画像 (*.png)|*.png",
            CheckFileExists = true,
        };
        if (picker.ShowDialog(this) != true) return;
        if (original) originalPath = picker.FileName;
        else currentPath = picker.FileName;
        SetFiles(originalPath, currentPath);
    }

    internal void SetFiles(string? original, string? current)
    {
        comparison?.Cancel();
        (originalPath, currentPath) = (original, current);
        OriginalName.Text = Path.GetFileName(original);
        OriginalName.ToolTip = original;
        CurrentName.Text = Path.GetFileName(current);
        CurrentName.ToolTip = current;
        OriginalImage.Source = CurrentImage.Source = DifferenceImage.Source = null;
        ComparisonStatus.Text = "";
        UpdateButtons();
    }

    private async void OnCompareClick(object sender, RoutedEventArgs e) => await CompareAsync();

    internal async Task CompareAsync()
    {
        if (comparison is not null || originalPath is not { } original || currentPath is not { } current) return;

        using var cancellation = new CancellationTokenSource();
        comparison = cancellation;
        var token = cancellation.Token;
        UpdateButtons();
        OriginalImage.Source = CurrentImage.Source = DifferenceImage.Source = null;
        ComparisonStatus.Text = "画像を比較しています…";
        try
        {
            var result = await Task.Run(() => ExportedFrameComparison.Read(original, current, token), token);
            token.ThrowIfCancellationRequested();
            OriginalImage.Source = result.Original;
            CurrentImage.Source = result.Current;
            DifferenceImage.Source = result.Difference;
            var metrics = result.Metrics;
            ComparisonStatus.Text = metrics.ExactlyEqual ? "2枚の画像は全画素が一致しています。"
                : $"変更画素 {metrics.ChangedPixels:N0} / {(long)metrics.Width * metrics.Height:N0}（{PreviewDifferenceImage.FormatChangedPercentage(metrics.ChangedPixelPercentage)}）";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
            ArgumentException or NotSupportedException or FormatException or InvalidOperationException or
            System.Runtime.InteropServices.COMException)
        {
            if (!token.IsCancellationRequested)
                ComparisonStatus.Text = ex is InvalidDataException ? ex.Message : "画像を読み込めませんでした。PNGの形式とアクセス権を確認してください。";
        }
        finally
        {
            comparison = null;
            if (!closed) UpdateButtons();
        }
    }

    private void UpdateButtons()
    {
        CompareButton.IsEnabled = comparison is null && originalPath is not null && currentPath is not null;
        CancelButton.IsEnabled = comparison is { IsCancellationRequested: false };
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        comparison?.Cancel();
        ComparisonStatus.Text = "画像の比較を中止しました。";
        UpdateButtons();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        closed = true;
        comparison?.Cancel();
    }
}
