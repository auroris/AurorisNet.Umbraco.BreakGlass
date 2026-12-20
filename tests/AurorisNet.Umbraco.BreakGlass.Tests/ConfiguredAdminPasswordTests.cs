using System.Collections.Concurrent;
using System.Reflection;
using System.Security.Claims;
using BreakGlass.Compatibility;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Configuration.Models;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;

namespace BreakGlass.Tests;

/// <summary>When the administrator configurator calls Umbraco, and with what, without a site.</summary>
public sealed class ConfiguredAdminPasswordTests
{
    private const string Administrator = "root@example.test";
    private const string Password = "  Configured-only-password94!  ";

    /// <summary>
    /// Umbraco's accounts cannot be used before the site runs, during an installation or upgrade or after a failed boot,
    /// so nothing is applied then. Once it runs, the settings are passed on: the names trimmed, the password as written.
    /// </summary>
    [Theory]
    [InlineData(RuntimeLevel.Install)]
    [InlineData(RuntimeLevel.Upgrade)]
    [InlineData(RuntimeLevel.BootFailed)]
    public async Task Nothing_is_applied_until_Umbraco_runs(RuntimeLevel level)
    {
        using var configurator = new Configurator(level, new()
        {
            ["AdminUserName"] = $" {Administrator} ", ["AdminEmail"] = $" {Administrator} ", ["AdminPassword"] = Password,
        });

        await configurator.Service.ApplyAtStartupAsync(TestContext.Current.CancellationToken);
        Assert.Empty(configurator.Api.Applied);

        configurator.Runtime.Level = RuntimeLevel.Run;
        await configurator.Service.ApplyAtStartupAsync(TestContext.Current.CancellationToken);
        var applied = Assert.Single(configurator.Api.Applied);
        Assert.Equal(Administrator, applied.UserName);
        Assert.Equal(Administrator, applied.Email);
        Assert.Equal(Password, applied.Password);
    }

    /// <summary>Settings that name nothing never reach Umbraco, so a site that does not use them is left alone.</summary>
    [Theory]
    [InlineData(null, null, null)]
    [InlineData("", " ", "")]
    public async Task Empty_settings_leave_the_administrator_alone(string? username, string? email, string? password)
    {
        using var configurator = new Configurator(RuntimeLevel.Run, new()
        {
            ["AdminUserName"] = username, ["AdminEmail"] = email, ["AdminPassword"] = password,
        });

        await configurator.Service.ApplyAtStartupAsync(TestContext.Current.CancellationToken);

        Assert.Empty(configurator.Api.Applied);
        Assert.Empty(configurator.Log.Entries);
    }

    /// <summary>
    /// A password of only spaces is not a password. It is ignored, alone or beside a username, and a warning says so
    /// once for as long as it stays, however often the settings are applied, and again when it comes back.
    /// </summary>
    [Fact]
    public async Task A_password_of_only_spaces_is_ignored_with_one_warning()
    {
        using var configurator = new Configurator(RuntimeLevel.Run, new() { ["AdminPassword"] = "   " });
        int Warnings() => configurator.Log.Count(LogLevel.Warning, BreakGlassSettings.AdminPasswordKey, "only white space");

        await configurator.Service.ApplyAtStartupAsync(TestContext.Current.CancellationToken);
        await configurator.Service.ApplyAtStartupAsync(TestContext.Current.CancellationToken);
        Assert.Empty(configurator.Api.Applied);
        Assert.Equal(1, Warnings());

        // Beside a username the username is applied, and the password is passed on as nothing to change.
        configurator.Configuration[BreakGlassSettings.AdminUserNameKey] = Administrator;
        await configurator.Service.ApplyAtStartupAsync(TestContext.Current.CancellationToken);
        var named = Assert.Single(configurator.Api.Applied);
        Assert.Equal(Administrator, named.UserName);
        Assert.Null(named.Password);
        Assert.Equal(1, Warnings());

        // A real password is applied without a word, and the warning comes again when the spaces do.
        configurator.Configuration[BreakGlassSettings.AdminPasswordKey] = Password;
        await configurator.Service.ApplyAtStartupAsync(TestContext.Current.CancellationToken);
        Assert.Equal(Password, configurator.Api.Applied.Last().Password);
        Assert.Equal(1, Warnings());
        configurator.Configuration[BreakGlassSettings.AdminPasswordKey] = " \t ";
        await configurator.Service.ApplyAtStartupAsync(TestContext.Current.CancellationToken);
        Assert.Null(configurator.Api.Applied.Last().Password);
        Assert.Equal(2, Warnings());
        Assert.Empty(configurator.Log.Errors);
    }

    /// <summary>One setting is enough to act on, and the settings left out are passed on as nothing to change.</summary>
    [Fact]
    public async Task A_setting_is_applied_without_the_others()
    {
        using var named = new Configurator(RuntimeLevel.Run, new() { ["AdminUserName"] = Administrator });
        await named.Service.ApplyAtStartupAsync(TestContext.Current.CancellationToken);
        var name = Assert.Single(named.Api.Applied);
        Assert.Equal(Administrator, name.UserName);
        Assert.Null(name.Email);
        Assert.Null(name.Password);

        using var secured = new Configurator(RuntimeLevel.Run, new() { ["AdminPassword"] = Password });
        await secured.Service.ApplyAtStartupAsync(TestContext.Current.CancellationToken);
        var password = Assert.Single(secured.Api.Applied);
        Assert.Null(password.UserName);
        Assert.Null(password.Email);
        Assert.Equal(Password, password.Password);
    }

    /// <summary>
    /// A failure while applying is logged with the settings to check, without the password, and is not passed on to
    /// Umbraco's startup, which would stop the site.
    /// </summary>
    [Fact]
    public async Task A_failure_is_logged_with_the_settings_to_check_and_does_not_stop_the_site()
    {
        using var configurator = new Configurator(RuntimeLevel.Run, new() { ["AdminPassword"] = Password });
        configurator.Api.Failure = new InvalidOperationException("The database did not answer.");

        await configurator.Service.ApplyAtStartupAsync(TestContext.Current.CancellationToken);

        var error = Assert.Single(configurator.Log.Errors);
        foreach (var setting in new[] { BreakGlassSettings.AdminUserNameKey, BreakGlassSettings.AdminEmailKey, BreakGlassSettings.AdminPasswordKey })
            Assert.Contains(setting, error, StringComparison.Ordinal);
        Assert.Contains("The database did not answer.", error, StringComparison.Ordinal);
        Assert.DoesNotContain(Password.Trim(), error, StringComparison.Ordinal);
    }

    /// <summary>
    /// Settings that fail validation are logged with the reason and none of them is applied, so a mistyped email
    /// address does not let the password beside it through on its own.
    /// </summary>
    [Fact]
    public async Task Invalid_settings_are_logged_and_none_of_them_is_applied()
    {
        using var configurator = new Configurator(RuntimeLevel.Run, new() { ["AdminEmail"] = "not an address", ["AdminPassword"] = Password });

        await configurator.Service.ApplyAtStartupAsync(TestContext.Current.CancellationToken);

        Assert.Empty(configurator.Api.Applied);
        var error = Assert.Single(configurator.Log.Errors);
        Assert.Contains(BreakGlassSettings.AdminEmailKey + " must be an email address", error, StringComparison.Ordinal);
        Assert.DoesNotContain(Password.Trim(), error, StringComparison.Ordinal);
    }

    /// <summary>
    /// A change saved while the site runs is applied, also when Umbraco was not yet running at startup, as on a site
    /// that has since been installed.
    /// </summary>
    [Fact]
    public async Task A_reload_applies_the_settings_once_Umbraco_runs()
    {
        using var configurator = new Configurator(RuntimeLevel.Install, []);
        await configurator.Service.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            await configurator.Service.ApplyAtStartupAsync(TestContext.Current.CancellationToken);
            Assert.Empty(configurator.Api.Applied);

            configurator.Runtime.Level = RuntimeLevel.Run;
            configurator.Configuration[BreakGlassSettings.AdminPasswordKey] = Password;
            // The service starts listening for reloads on a thread of its own, so reload until one has been heard.
            await TestSite.WaitUntilAsync(() =>
            {
                configurator.Configuration.Reload();
                return Task.FromResult(!configurator.Api.Applied.IsEmpty);
            }, "the reloaded password to be applied");

            Assert.All(configurator.Api.Applied, applied => Assert.Equal(Password, applied.Password));
        }
        finally { await configurator.Service.StopAsync(CancellationToken.None); }
    }

    /// <summary>The configurator over settings held in memory, a runtime level the test sets, and an Umbraco that records.</summary>
    private sealed class Configurator : IDisposable
    {
        private readonly ServiceProvider _services;

        public Configurator(RuntimeLevel level, Dictionary<string, string?> settings)
        {
            Configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(settings.Where(pair => pair.Value is not null)
                    .ToDictionary(pair => BreakGlassSettings.SectionName + ":" + pair.Key, pair => pair.Value))
                .Build();
            var runtime = DispatchProxy.Create<IRuntimeState, RuntimeStub>();
            Runtime = (RuntimeStub)(object)runtime;
            Runtime.Level = level;

            // The settings are bound and validated as the composer registers them.
            var services = new ServiceCollection();
            services.AddSingleton<IConfiguration>(Configuration);
            services.AddOptions<BreakGlassSettings>().BindConfiguration(BreakGlassSettings.SectionName);
            services.AddSingleton<IValidateOptions<BreakGlassSettings>>(
                new BreakGlassSettingsValidator(new FixedMonitor<SecuritySettings>(new SecuritySettings { UsernameIsEmail = true })));
            services.AddScoped<IUmbracoApi>(_ => Api);
            _services = services.BuildServiceProvider();
            Service = new ConfiguredAdminPassword(Configuration, _services.GetRequiredService<IOptionsFactory<BreakGlassSettings>>(),
                _services.GetRequiredService<IServiceScopeFactory>(), runtime, new Logger<ConfiguredAdminPassword>(Log));
        }

        public IConfigurationRoot Configuration { get; }
        public RuntimeStub Runtime { get; }
        public RecordingUmbraco Api { get; } = new();
        public PasswordLog Log { get; } = new();
        public ConfiguredAdminPassword Service { get; }

        public void Dispose()
        {
            Service.Dispose();
            _services.Dispose();
        }
    }

    /// <summary>Records what the configurator asks Umbraco to apply, and fails when told to.</summary>
    private sealed class RecordingUmbraco : IUmbracoApi
    {
        public ConcurrentQueue<(string? UserName, string? Email, string? Password)> Applied { get; } = new();
        public Exception? Failure { get; set; }
        public int MajorVersion => 0;

        public Task ApplyAdministratorAsync(string? username, string? email, string? password)
        {
            Applied.Enqueue((username, email, password));
            return Failure is null ? Task.CompletedTask : Task.FromException(Failure);
        }

        public Task<bool> PrepareDebugSignInAsync(BackOfficeIdentityUser user) => throw new NotSupportedException();
        public void NotifyLoginSuccess(ClaimsPrincipal principal, string userId) => throw new NotSupportedException();
    }
}

/// <summary>
/// A runtime state that answers its level, the one member the configurator reads, and nothing else. A proxy stands in
/// for the interface, so the tests build on every supported Umbraco release whatever members a release adds to it.
/// </summary>
internal class RuntimeStub : DispatchProxy
{
    public RuntimeLevel Level { get; set; }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        => targetMethod?.Name == "get_" + nameof(IRuntimeState.Level)
            ? Level
            : throw new NotSupportedException($"The configurator must not use {targetMethod?.Name}.");
}
