using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YouTube;

/// <summary>What File Transformation hands to a callback: the page as it stands, after other plugins' changes.</summary>
public sealed class TransformationPayload
{
    public string? Contents { get; set; }
}

/// <summary>
/// Adds our script to Jellyfin Web's page through the File Transformation plugin. It is found by reflection because
/// Jellyfin loads each plugin in a load context of its own.
/// </summary>
public sealed class WebInjection(ILogger<WebInjection> logger) : IHostedService
{
    private const string Script = "<script defer src=\"../YouTube/account.js\"></script>";

    public static string? TransformIndexHtml(TransformationPayload? payload)
    {
        var html = payload?.Contents;
        if (html is null || html.Contains(Script, StringComparison.Ordinal)) return html;
        var end = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
        return end < 0 ? html : html.Insert(end, Script);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            Register();
        }
        catch (Exception exception)   // an exception here would stop the server from starting
        {
            logger.LogError(exception, "YouTube could not register with File Transformation; Jellyfin Web stays unmodified");
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private void Register()
    {
        var register = AssemblyLoadContext.All.SelectMany(c => c.Assemblies)
            .FirstOrDefault(a => a.GetName().Name == "Jellyfin.Plugin.FileTransformation")?
            .GetType("Jellyfin.Plugin.FileTransformation.PluginInterface")?
            .GetMethod("RegisterTransformation", BindingFlags.Public | BindingFlags.Static);
        if (register is null)
        {
            logger.LogWarning("YouTube needs the File Transformation plugin to change Jellyfin Web");
            return;
        }

        var json = JsonSerializer.Serialize(new
        {
            id = new Guid("bb1746c4-9c9f-4197-b80f-834775f03361"),
            fileNamePattern = "index.html",
            callbackAssembly = GetType().Assembly.FullName,
            callbackClass = GetType().FullName,
            callbackMethod = nameof(TransformIndexHtml),
        });
        // The parameter is File Transformation's own JObject type, built with its Parse(string)
        var payload = register.GetParameters()[0].ParameterType.GetMethod("Parse", [typeof(string)])!.Invoke(null, [json]);
        register.Invoke(null, [payload]);
        logger.LogInformation("YouTube registered its index.html transformation");
    }
}
