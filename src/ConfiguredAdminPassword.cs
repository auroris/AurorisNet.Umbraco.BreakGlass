using System.Threading.Channels;
using BreakGlass.Compatibility;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Services;

namespace BreakGlass;

/// <summary>
/// Applies the built-in administrator's username, email and password from the <c>BreakGlass</c> settings at startup
/// and whenever configuration reloads, so editing <c>appsettings.json</c> recovers the account on a running site.
/// </summary>
public sealed class ConfiguredAdminPassword(
    IConfiguration configuration,
    IOptionsFactory<BreakGlassSettings> settingsFactory,
    IServiceScopeFactory scopeFactory,
    IRuntimeState runtime,
    ILogger<ConfiguredAdminPassword> logger) : BackgroundService
{
    private readonly SemaphoreSlim _applyLock = new(1, 1);
    private readonly TaskCompletionSource _startupApplied = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // File saves can send several notifications. Process them serially and always read
    // the latest configuration, keeping at most one pending update.
    private readonly Channel<bool> _changes = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.DropOldest,
    });

    // Read and written under the apply lock.
    private bool _blankPasswordReported;

    private void QueueUpdate() => _changes.Writer.TryWrite(true);

    internal async Task ApplyAtStartupAsync(CancellationToken cancellationToken)
    {
        // ApplyUpdateAsync checks the current level, including on reload after installation.
        try { await ApplyUpdateAsync(cancellationToken); }
        finally { _startupApplied.TrySetResult(); }
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var reload = ChangeToken.OnChange(configuration.GetReloadToken, QueueUpdate);
        await _startupApplied.Task.WaitAsync(stoppingToken);
        await foreach (var change in _changes.Reader.ReadAllAsync(stoppingToken))
            await ApplyUpdateAsync(stoppingToken);
    }

    private async Task ApplyUpdateAsync(CancellationToken cancellationToken)
    {
        await _applyLock.WaitAsync(cancellationToken);
        try
        {
            if (runtime.Level != RuntimeLevel.Run) return;
            try
            {
                await ApplyAsync();
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Could not apply the configured administrator credentials. Check {UserNameSetting}, {EmailSetting} and {PasswordSetting}, then save the file to try again.",
                    BreakGlassSettings.AdminUserNameKey, BreakGlassSettings.AdminEmailKey, BreakGlassSettings.AdminPasswordKey);
            }
        }
        finally { _applyLock.Release(); }
    }

    private async Task ApplyAsync()
    {
        // The factory binds the configuration as it is now. A cached options monitor could still hold the values from
        // before the reload that queued this update.
        var settings = settingsFactory.Create(Options.DefaultName);
        var password = settings.AdminPassword;
        var username = settings.GetAdminUserName();
        var email = settings.GetAdminEmail();
        // A password of only white space is not a password. It is ignored like an empty one, and said so once for
        // as long as it stays, because a file save can be applied more than once.
        var blank = password is { Length: > 0 } && string.IsNullOrWhiteSpace(password);
        if (blank && !_blankPasswordReported)
            logger.LogWarning("{PasswordSetting} holds only white space, so it is ignored and the administrator's password is left as it is. Enter a password, or leave the setting empty.",
                BreakGlassSettings.AdminPasswordKey);
        _blankPasswordReported = blank;
        if (blank) password = null;
        if (string.IsNullOrEmpty(password) && username is null && email is null) return;

        await using var scope = scopeFactory.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IUmbracoApi>().ApplyAdministratorAsync(username, email, password);
    }
}
