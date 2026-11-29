namespace HalfHideIsland;

/// <summary>HalfHideIsland 插件设置。</summary>
public class HalfHideSettings
{
    /// <summary>半隐藏偏移大小（物理像素）。</summary>
    public int OffsetPx { get; set; } = 30;

    /// <summary>动画时长（毫秒）。</summary>
    public int AnimationDurationMs { get; set; } = 250;

    /// <summary>空闲后自动恢复到正常模式。</summary>
    public bool EnableIdleRestore { get; set; } = true;

    /// <summary>空闲秒数阈值。</summary>
    public int IdleSeconds { get; set; } = 300;

    /// <summary>代理窗口刷新间隔（毫秒）。新设备推荐 50，旧设备推荐 100-200。</summary>
    public int SyncIntervalMs { get; set; } = 50;
}
