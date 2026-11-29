using ClassIsland.Core.Abstractions.Controls;
using ClassIsland.Core.Attributes;

namespace HalfHideIsland.Views.SettingsPages;

[SettingsPageInfo("halfhideisland.settings", "HalfHideIsland 设置")]
public partial class HalfHideSettingsPage : SettingsPageBase
{
    public HalfHideSettingsPage()
    {
        InitializeComponent();

        var cfg = LoadConfig();
        OffsetBox.Text = cfg.OffsetPx.ToString();
        DurationBox.Text = cfg.AnimationDurationMs.ToString();
        IdleBox.Text = cfg.IdleSeconds.ToString();
        IdleSwitch.IsChecked = cfg.EnableIdleRestore;
        OffsetBox.LostFocus += (_, _) => Save();
        DurationBox.LostFocus += (_, _) => Save();
        IdleBox.LostFocus += (_, _) => Save();
        IdleSwitch.IsCheckedChanged += (_, _) => Save();
    }

    private static string ConfigPath =>
        System.IO.Path.Combine(Plugin.Instance?.PluginConfigFolder ?? "", "settings.json");

    internal static HalfHideSettings LoadConfig()
    {
        try
        {
            var path = ConfigPath;
            if (System.IO.File.Exists(path))
            {
                return System.Text.Json.JsonSerializer.Deserialize<HalfHideSettings>(
                    System.IO.File.ReadAllText(path)) ?? new HalfHideSettings();
            }
        }
        catch
        {
            // 忽略读取失败，返回默认
        }

        return new HalfHideSettings();
    }

    private void Save()
    {
        var cfg = LoadConfig(); // 基于现有配置覆盖，保留未修改的字段
        if (int.TryParse(OffsetBox.Text, out var o) && o > 0)
        {
            cfg.OffsetPx = o;
        }

        if (int.TryParse(DurationBox.Text, out var d) && d >= 0)
        {
            cfg.AnimationDurationMs = d;
        }

        if (int.TryParse(IdleBox.Text, out var s) && s >= 0)
        {
            cfg.IdleSeconds = s;
        }

        if (int.TryParse(SyncBox.Text, out var ms) && ms > 0)
        {
            cfg.SyncIntervalMs = ms;
        }

        cfg.EnableIdleRestore = IdleSwitch.IsChecked == true;

        try
        {
            var dir = Plugin.Instance?.PluginConfigFolder;
            if (string.IsNullOrEmpty(dir))
            {
                return;
            }

            System.IO.Directory.CreateDirectory(dir);
            System.IO.File.WriteAllText(
                System.IO.Path.Combine(dir, "settings.json"),
                System.Text.Json.JsonSerializer.Serialize(cfg));
        }
        catch
        {
            // 忽略写入失败
        }
    }
}
