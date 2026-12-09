using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.Bookbind;

public sealed class Plugin(IApplicationPaths paths, IXmlSerializer serializer)
    : BasePlugin<BasePluginConfiguration>(paths, serializer)
{
    public static readonly Guid PluginId = new("9aa219d2-3579-497c-a7c0-e79b84fbc4f6");
    public override Guid Id => PluginId;
    public override string Name => "Bookbind";
    public override string Description => "Write Jellyfin book metadata and cover art into EPUB files on demand.";
}
