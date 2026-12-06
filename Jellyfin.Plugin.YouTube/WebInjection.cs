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
/// Adds our scripts to Jellyfin Web: the account script to its page through the File Transformation plugin, and the
/// folder pages' script through the JavaScript Injector plugin, which runs it for signed-in users only. Both are found by
/// reflection because Jellyfin loads each plugin in a load context of its own.
/// </summary>
public sealed class WebInjection(WebPlugins web, ILogger<WebInjection> logger) : IHostedService
{
    private const string Script = "<script defer src=\"../YouTube/account.js\"></script>";
    private const string FileTransformation = "Jellyfin.Plugin.FileTransformation";
    private const string JavaScriptInjector = "Jellyfin.Plugin.JavaScriptInjector";
    private const string PluginId = "fc085f5e-2939-46ac-9323-a90c81d7d5bf";

    public static string? TransformIndexHtml(TransformationPayload? payload)
    {
        var html = payload?.Contents;
        if (html is null || html.Contains(Script, StringComparison.Ordinal)) return html;
        var end = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
        return end < 0 ? html : html.Insert(end, Script);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        web.AccountRegistered = Safely("File Transformation", RegisterAccount);
        web.HintRegistered = Safely("JavaScript Injector", RegisterHint);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Takes our script out of JavaScript Injector, which keeps it in its settings; for an uninstall.</summary>
    public static void Unregister()
        => Find(JavaScriptInjector, "UnregisterAllScriptsFromPlugin")?.Invoke(null, [PluginId]);

    private bool Safely(string name, Func<bool> register)
    {
        try
        {
            return register();
        }
        catch (Exception exception)   // an exception here would stop the server from starting
        {
            logger.LogError(exception, "YouTube could not register with {Plugin}; Jellyfin Web goes without that script", name);
            return false;
        }
    }

    private bool RegisterAccount()
    {
        if (Find(FileTransformation, "RegisterTransformation") is not { } register)
        {
            logger.LogWarning("YouTube needs the File Transformation plugin to change Jellyfin Web");
            return false;
        }

        register.Invoke(null, [Payload(register, new
        {
            id = new Guid("bb1746c4-9c9f-4197-b80f-834775f03361"),
            fileNamePattern = "index.html",
            callbackAssembly = GetType().Assembly.FullName,
            callbackClass = GetType().FullName,
            callbackMethod = nameof(TransformIndexHtml),
        })]);
        logger.LogInformation("YouTube registered its index.html transformation");
        return true;
    }

    private bool RegisterHint()
    {
        if (Find(JavaScriptInjector, "RegisterScript") is not { } register)
        {
            logger.LogWarning("YouTube needs the JavaScript Injector plugin to show its hints in Jellyfin Web");
            return false;
        }

        var taken = register.Invoke(null, [Payload(register, new
        {
            id = PluginId + "-hint",
            name = "YouTube folder pages",
            script = HintScript(),
            enabled = true,
            requiresAuthentication = true,
            pluginId = PluginId,
            pluginName = "YouTube",
            pluginVersion = GetType().Assembly.GetName().Version?.ToString(),
        })]) is true;
        if (taken) logger.LogInformation("YouTube registered its script with JavaScript Injector");
        else logger.LogWarning("JavaScript Injector did not take the YouTube script");
        return taken;
    }

    public static string HintScript()
    {
        using var stream = typeof(WebInjection).Assembly.GetManifestResourceStream("YouTube.hint.js")
            ?? throw new InvalidOperationException("hint.js is not in the plugin");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static MethodInfo? Find(string assembly, string method)
        => AssemblyLoadContext.All.SelectMany(c => c.Assemblies)
            .FirstOrDefault(a => a.GetName().Name == assembly)?
            .GetType(assembly + ".PluginInterface")?
            .GetMethod(method, BindingFlags.Public | BindingFlags.Static);

    // The parameter is the other plugin's own JObject type, built with its Parse(string)
    private static object Payload(MethodInfo register, object value)
        => register.GetParameters()[0].ParameterType.GetMethod("Parse", [typeof(string)])!.Invoke(null, [JsonSerializer.Serialize(value)])!;
}
