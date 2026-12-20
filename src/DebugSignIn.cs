using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Configuration.Models;

namespace BreakGlass;

/// <summary>Decides, for each sign-in, whether debug sign-in applies, from the current settings and connection.</summary>
internal sealed class DebugSignIn(
    IOptionsMonitor<HostingSettings> hosting,
    IOptionsMonitor<BreakGlassSettings> settings,
    ILogger<DebugSignIn> logger,
    IHttpContextAccessor? httpContextAccessor = null)
{
    // Marks a request whose refusal is already in the log.
    private static readonly object RefusalLogged = new();

    public bool IsActive
    {
        get
        {
            try
            {
                var current = settings.CurrentValue;
                if (!current.IsDebugSignInActive(hosting.CurrentValue.Debug))
                    return false;

                if (current.AllowRemoteDebugSignIn)
                    return true;

                var context = httpContextAccessor?.HttpContext;
                if (IsDirectLoopbackRequest(context))
                    return true;

                // One sign-in asks more than once, through the sign-in manager and then the password checker, so
                // the refusal is logged once for each request.
                if (context is null || context.Items.TryAdd(RefusalLogged, true))
                    logger.LogWarning(
                        "Debug sign-in refused for non-loopback or forwarded request (RemoteIp: {RemoteIp}). Set {Setting} to true only if remote debug sign-in is intentionally allowed.",
                        context?.Connection.RemoteIpAddress,
                        BreakGlassSettings.AllowRemoteDebugSignInKey);
                return false;
            }
            // Settings saved with an error leave debug sign-in off, never on, until they are corrected.
            catch (Exception exception) when (exception is OptionsValidationException or InvalidOperationException)
            {
                logger.LogError(exception, "Debug sign-in is off because the {Section} settings are invalid.", BreakGlassSettings.SectionName);
                return false;
            }
        }
    }

    internal static bool IsDirectLoopbackRequest(HttpContext? context)
    {
        if (context is null)
            return false;

        if (context.Request.Headers.ContainsKey("X-Forwarded-For")
            || context.Request.Headers.ContainsKey("Forwarded")
            || context.Request.Headers.ContainsKey("X-Original-For")
            || context.Request.Headers.ContainsKey("X-Real-IP")
            || context.Request.Headers.ContainsKey("CF-Connecting-IP")
            || context.Request.Headers.ContainsKey("True-Client-IP")
            || context.Request.Headers.ContainsKey("X-Forwarded-Host")
            || context.Request.Headers.ContainsKey("X-Forwarded-Proto")
            || context.Request.Headers.ContainsKey("X-Original-Host")
            || context.Request.Headers.ContainsKey("X-Original-Proto"))
        {
            return false;
        }

        var remoteIp = context.Connection.RemoteIpAddress;
        if (remoteIp is null)
            return false;

        if (remoteIp.IsIPv4MappedToIPv6)
            remoteIp = remoteIp.MapToIPv4();

        return IPAddress.IsLoopback(remoteIp);
    }
}
