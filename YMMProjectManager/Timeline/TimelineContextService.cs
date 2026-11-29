using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Project;

namespace YMMProjectManager.Infrastructure;

//CSJ,class=TimelineContextService,タイムラインコンテキストサービス
public static class TimelineContextService
{
    private static TimelineToolInfo? info;
    internal static event EventHandler? InfoChanged;

    //CSJ,property=Info,情報
    public static TimelineToolInfo? Info
    {
        get => info;
        set
        {
            if (Equals(info, value)) return;
            info = value;
            InfoChanged?.Invoke(null, EventArgs.Empty);
        }
    }
    //CSJ,property=Timeline,タイムライン
    public static Timeline? Timeline => Info?.Timeline;
}
