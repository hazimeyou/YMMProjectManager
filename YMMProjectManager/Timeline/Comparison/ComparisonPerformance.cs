using System.Diagnostics;
using YMMProjectManager.Infrastructure;

namespace YMMProjectManager.Application.PreviewComparison;

internal sealed class ComparisonPerformance
{
    private readonly List<(string Stage, double Milliseconds)> stages = [];

    internal static long Mark() => Stopwatch.GetTimestamp();

    internal void Record(string stage, long start) =>
        stages.Add((stage, Stopwatch.GetElapsedTime(start).TotalMilliseconds));

    internal void Write() => PluginDiagnostics.Logger.Timing("GitSceneComparison", stages);
}
