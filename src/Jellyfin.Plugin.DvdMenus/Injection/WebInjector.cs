// SPDX-License-Identifier: GPL-2.0-or-later
// Adapted from jellyfin-direct-live (same author).
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DvdMenus.Injection;

/// <summary>What File Transformation passes to the callback (it fills "contents" with the file text).</summary>
public class TransformPayload
{
    /// <summary>Gets or sets the file contents.</summary>
    public string? Contents { get; set; }
}

/// <summary>
/// Adds the plugin's web script to jellyfin-web's index.html in memory, through the File Transformation plugin
/// (called by reflection; nothing on disk is changed). Any problem leaves web direct play off and is shown on the
/// settings page; it never throws.
/// </summary>
public class WebInjector : IHostedService
{
    /// <summary>Registration id (fixed so a re-register replaces it).</summary>
    public static readonly Guid TransformationId = Guid.Parse("a6e2c7d4-5b13-4f0a-8e29-1d7c4b9f3a60");

    /// <summary>
    /// The tag added before &lt;/body&gt;. Relative to /web/index.html, so it also works when Jellyfin has a base URL
    /// (http://host/jellyfin/web/).
    /// </summary>
    public const string ScriptTag = "<link rel=\"stylesheet\" href=\"../DvdMenus/web/dvdmenus.css\"><script src=\"../DvdMenus/web/dvdmenus.js\" defer></script>";

    private const string Marker = "/DvdMenus/web/dvdmenus.js";

    private readonly ILogger<WebInjector> _logger;

    /// <summary>Initializes a new instance of the <see cref="WebInjector"/> class.</summary>
    /// <param name="logger">Logger.</param>
    public WebInjector(ILogger<WebInjector> logger)
    {
        _logger = logger;
    }

    /// <summary>Gets a value indicating whether the transformation is registered.</summary>
    public static bool Registered { get; private set; }

    /// <summary>Gets the status shown on the settings page.</summary>
    public static string Status { get; private set; } = "Starting";

    /// <summary>File Transformation callback: add the script tag while the plugin is on.</summary>
    /// <param name="payload">Payload with the file contents.</param>
    /// <returns>New contents.</returns>
    public static string Transform(TransformPayload payload)
    {
        var html = payload?.Contents ?? string.Empty;
        try
        {
            return Inject(html, Plugin.Instance?.Configuration.Enabled ?? false);
        }
        catch (Exception)
        {
            return html;
        }
    }

    /// <summary>Insert the tag (pure; unit-tested).</summary>
    /// <param name="html">index.html.</param>
    /// <param name="enabled">Plugin on.</param>
    /// <returns>Result.</returns>
    public static string Inject(string html, bool enabled)
    {
        if (!enabled || html.Contains(Marker, StringComparison.Ordinal))
        {
            return html;
        }

        var i = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
        return i < 0 ? html : html.Insert(i, ScriptTag);
    }

    /// <summary>How long to keep retrying while File Transformation finishes starting.</summary>
    public static readonly TimeSpan RetryFor = TimeSpan.FromMinutes(5);

    private readonly CancellationTokenSource _stop = new();

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        // File Transformation is only ready once Jellyfin has finished starting (its plugin instance and services),
        // so keep trying in the background. Until it works, the web app shows no disc menus.
        _ = Task.Run(() => RegisterWithRetryAsync(_stop.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    private async Task RegisterWithRetryAsync(CancellationToken ct)
    {
        var until = DateTime.UtcNow + RetryFor;
        var attempt = 0;
        while (!ct.IsCancellationRequested)
        {
            attempt++;
            try
            {
                var (ok, status) = Register(AssemblyLoadContext.All.SelectMany(c => c.Assemblies));
                Status = status;
                if (ok)
                {
                    Registered = true;
                    _logger.LogInformation("DVD Menus: web script registered with File Transformation (attempt {Attempt})", attempt);
                    return;
                }
            }
            catch (Exception e)
            {
                Status = "File Transformation not ready: " + e.GetBaseException().Message;
                _logger.LogDebug(e, "DVD Menus: File Transformation not ready (attempt {Attempt})", attempt);
            }

            if (DateTime.UtcNow > until)
            {
                _logger.LogWarning("DVD Menus: disc menus in the web app are off: {Status}", Status);
                return;
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _stop.Cancel();
        try
        {
            if (Registered)
            {
                FindInterface(AssemblyLoadContext.All.SelectMany(c => c.Assemblies))?
                    .GetMethod("RemoveTransformation", BindingFlags.Public | BindingFlags.Static, new[] { typeof(Guid) })?
                    .Invoke(null, new object?[] { TransformationId });
            }
        }
        catch (Exception e)
        {
            _logger.LogDebug(e, "DVD Menus: could not remove the transformation");
        }

        Registered = false;
        return Task.CompletedTask;
    }

    /// <summary>Register with File Transformation if its API is exactly what we expect.</summary>
    /// <param name="assemblies">Loaded assemblies.</param>
    /// <returns>Result and status text.</returns>
    public static (bool Ok, string Status) Register(IEnumerable<Assembly> assemblies)
    {
        var iface = FindInterface(assemblies);
        if (iface == null)
        {
            return (false, "File Transformation plugin not found. Install it to get disc menus in the web app and the iOS/Android apps.");
        }

        var register = iface.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(m => m.Name == "RegisterTransformation" && m.GetParameters().Length == 1)
            .ToList();
        if (register.Count != 1)
        {
            return (false, "File Transformation's API is not what this plugin expects (RegisterTransformation).");
        }

        var paramType = register[0].GetParameters()[0].ParameterType;
        var parse = paramType.GetMethod("Parse", BindingFlags.Public | BindingFlags.Static, new[] { typeof(string) });
        if (paramType.Name != "JObject" || parse == null)
        {
            return (false, "File Transformation's API is not what this plugin expects (payload type).");
        }

        var json = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string?>
        {
            ["id"] = TransformationId.ToString(),
            ["fileNamePattern"] = "index.html",
            ["callbackAssembly"] = typeof(WebInjector).Assembly.FullName,
            ["callbackClass"] = typeof(WebInjector).FullName,
            ["callbackMethod"] = nameof(Transform),
        });
        var payload = parse.Invoke(null, new object?[] { json });
        register[0].Invoke(null, new[] { payload });
        return (true, "Web script injected through File Transformation.");
    }

    private static Type? FindInterface(IEnumerable<Assembly> assemblies) =>
        assemblies
            .Where(a => a.GetName().Name?.EndsWith(".FileTransformation", StringComparison.Ordinal) == true)
            .Select(a => a.GetType("Jellyfin.Plugin.FileTransformation.PluginInterface"))
            .FirstOrDefault(t => t != null);
}
