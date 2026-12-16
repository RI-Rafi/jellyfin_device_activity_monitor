using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.DeviceActivityMonitor;

public sealed class Settings : BasePluginConfiguration
{
    public bool Enabled { get; set; } = true;
    public int MaxColumns { get; set; } = 4;
    public int RefreshIntervalSeconds { get; set; } = 10;
    public bool AutoExpandColumns { get; set; } = true;
    public bool ShowConnectionType { get; set; }
    public bool ShowIp { get; set; }
    public bool ShowActive { get; set; }
    public bool ShowSpeed { get; set; }
    public string SpeedBehavior { get; set; } = "Session";
    public bool ShowSnapshot { get; set; }
    public bool ShowMedia { get; set; }
    public bool ShowOther { get; set; }
    public bool ShowUser { get; set; }
    public bool ShowClient { get; set; }
    public string ColumnOrder { get; set; } = "device,activity,last,total,ip,connection,active,speed,snapshot,media,other,user,client";
}

public sealed class Plugin : BasePlugin<Settings>, IHasWebPages
{
    private static volatile Plugin? instance;
    internal static Settings? Options => instance?.Configuration;
    public override string Name => "Device Activity Monitor";
    public override Guid Id => new("713cad80-199f-4823-b7c7-1cd575499cc4");

    public Plugin(IApplicationPaths paths, IXmlSerializer xml) : base(paths, xml)
    {
        instance = this;
    }

    public override void OnUninstalling() => instance = null;

    public IEnumerable<PluginPageInfo> GetPages() =>
    [
        new PluginPageInfo
        {
            Name = Name,
            EmbeddedResourcePath = GetType().Namespace + ".Web.dashboard.html",
            EnableInMainMenu = true,
            MenuIcon = "devices"
        }
    ];
}

public sealed class Services : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost host)
    {
        services.AddSingleton<ActivityStore>();
        services.AddSingleton<MediaIdentity>();
        services.AddSingleton<PlaybackMonitor>();
        services.AddHostedService(sp => sp.GetRequiredService<PlaybackMonitor>());
        services.AddSingleton<IStartupFilter, TrafficFilter>();
    }
}
