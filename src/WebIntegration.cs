using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;

namespace Jellyfin.Plugin.ScribeFin;

public sealed class ServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost applicationHost)
    {
        services.AddSingleton<IStartupFilter, ScribeFinWebFilter>();
    }
}

internal sealed class ScribeFinWebFilter(IApplicationPaths paths, ILogger<ScribeFinWebFilter> logger) : IStartupFilter
{
    // This is the shared single-item menu in the official 12.4 web distribution.
    private const string Bundle = "55802.b00020c60314d5693fef.chunk.js";
    private const string CommandAnchor =
        "d.push({name:u.Ay.translate(\"RefreshMetadata\"),id:\"refresh\",icon:\"refresh\"}),";
    private const string DispatchAnchor = "case\"refresh\":!function(e,t){";
    private const string ModuleAnchor = "55802:function(e,t,n){";

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        var bundle = LoadBundle();
        if (bundle is not null)
        {
            app.Use(async (context, forward) =>
            {
                // Startup filters run before Jellyfin applies its configured base path.
                if ((HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
                    && context.Request.Path.Value?.EndsWith("/web/" + Bundle, StringComparison.Ordinal) == true)
                {
                    context.Response.ContentType = "text/javascript; charset=utf-8";
                    context.Response.Headers.CacheControl = "no-store";
                    if (HttpMethods.IsGet(context.Request.Method))
                    {
                        await context.Response.WriteAsync(bundle, context.RequestAborted);
                    }
                    return;
                }

                await forward(context);
            });
        }
        next(app);
    };

    private string? LoadBundle()
    {
        try
        {
            var original = File.ReadAllText(Path.Combine(paths.WebPath, Bundle));
            using var stream = Assembly.GetExecutingAssembly()
                .GetManifestResourceStream("Jellyfin.Plugin.ScribeFin.ContextMenu.js")
                ?? throw new InvalidOperationException("The ScribeFin menu script is missing.");
            using var reader = new StreamReader(stream);
            var script = reader.ReadToEnd();
            return ReplaceOnce(
                ReplaceOnce(
                    ReplaceOnce(original, ModuleAnchor, ModuleAnchor + script),
                    CommandAnchor,
                    CommandAnchor + "scribefinCanSync(r,o)&&d.push({name:\"Sync Metadata to File\",id:\"scribefin-sync\",icon:\"save\"}),"),
                DispatchAnchor,
                "case\"scribefin-sync\":scribefinSync(m,s,f.A,S(o,t));break;" + DispatchAnchor);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            logger.LogWarning(ex, "ScribeFin could not attach to the Jellyfin Web item menu");
            return null;
        }
    }

    private static string ReplaceOnce(string source, string anchor, string replacement)
    {
        var first = source.IndexOf(anchor, StringComparison.Ordinal);
        if (first < 0 || source.IndexOf(anchor, first + anchor.Length, StringComparison.Ordinal) >= 0)
        {
            throw new InvalidOperationException("The installed web menu bundle does not match Jellyfin Web 12.4.");
        }

        return string.Concat(source.AsSpan(0, first), replacement, source.AsSpan(first + anchor.Length));
    }
}
