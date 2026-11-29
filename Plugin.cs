using ClassIsland.Core.Abstractions;
using ClassIsland.Core.Attributes;
using ClassIsland.Core.Extensions.Registry;
using HalfHideIsland.Views.SettingsPages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace HalfHideIsland;

[PluginEntrance]
public class Plugin : PluginBase
{
    /// <summary>当前插件实例（供服务/设置页获取配置目录）。</summary>
    public static Plugin? Instance { get; private set; }

    public override void Initialize(HostBuilderContext context, IServiceCollection services)
    {
        Instance = this;
        services.AddHostedService<HalfHideService>();
        services.AddSettingsPage<HalfHideSettingsPage>();
    }
}
