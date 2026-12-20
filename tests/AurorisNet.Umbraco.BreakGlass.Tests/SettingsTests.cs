using System.Net;
using BreakGlass.Compatibility;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Configuration.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Umbraco.Cms.Core.Security;

namespace BreakGlass.Tests;

/// <summary>The settings, their validation and the debug sign-in gate, without a site.</summary>
public sealed class SettingsTests
{
    /// <summary>Without settings, debug sign-in is off and the administrator's account is left as Umbraco created it.</summary>
    [Fact]
    public void Defaults_turn_off_debug_sign_in_and_leave_the_administrator_alone()
    {
        var settings = Bind([]);
        Assert.False(settings.DebugSignIn);
        Assert.False(settings.AllowRemoteDebugSignIn);
        Assert.False(Gate(hostingDebug: true, settings).IsActive);
        Assert.Null(settings.AdminPassword);
        Assert.Null(settings.GetAdminUserName());
        Assert.Null(settings.GetAdminEmail());
    }

    /// <summary>Empty values switch a field off; the password keeps its spaces because they can be part of it.</summary>
    [Fact]
    public void Empty_strings_leave_the_administrator_alone_and_values_are_trimmed_except_the_password()
    {
        var empty = Bind(new() { ["AdminUserName"] = "", ["AdminEmail"] = " ", ["AdminPassword"] = "" });
        Assert.Null(empty.GetAdminUserName());
        Assert.Null(empty.GetAdminEmail());
        Assert.Equal("", empty.AdminPassword);

        var set = Bind(new() { ["AdminUserName"] = " root ", ["AdminEmail"] = " root@example.test ", ["AdminPassword"] = " spaced " });
        Assert.Equal("root", set.GetAdminUserName());
        Assert.Equal("root@example.test", set.GetAdminEmail());
        Assert.Equal(" spaced ", set.AdminPassword);
    }

    /// <summary>Debug mode is required, so the switch alone can never open a production site.</summary>
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public void Debug_sign_in_needs_debug_mode_whatever_the_switch_says(bool hostingDebug, bool debugSignIn, bool active)
        => Assert.Equal(active, new BreakGlassSettings { DebugSignIn = debugSignIn }.IsDebugSignInActive(hostingDebug));

    /// <summary>The checker agrees with the sign-in manager, and hands every other check to the site's own checker.</summary>
    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(true, true, false, true)]
    [InlineData(true, true, true, false)]
    public async Task The_password_checker_accepts_any_nonempty_password_only_while_debug_sign_in_applies(
        bool hostingDebug, bool debugSignIn, bool emptyPassword, bool accepted)
    {
        var gate = Gate(hostingDebug, new BreakGlassSettings { DebugSignIn = debugSignIn });
        var user = EnabledUser();
        var password = emptyPassword ? "" : "Not the stored password";

        Assert.Equal(accepted ? BackOfficeUserPasswordCheckerResult.ValidCredentials : BackOfficeUserPasswordCheckerResult.FallbackToDefaultChecker,
            await new DebugPasswordChecker(gate, inner: null).CheckPasswordAsync(user, password));
        // A checker the site registered decides whenever debug sign-in does not.
        var inner = new FixedChecker(BackOfficeUserPasswordCheckerResult.InvalidCredentials);
        Assert.Equal(accepted ? BackOfficeUserPasswordCheckerResult.ValidCredentials : BackOfficeUserPasswordCheckerResult.InvalidCredentials,
            await new DebugPasswordChecker(gate, inner).CheckPasswordAsync(user, password));
        Assert.Equal(accepted ? 0 : 1, inner.Calls);
    }

    /// <summary>
    /// Debug sign-in bypasses credentials, not account status. For a disabled or locked account the checker answers as
    /// it would without debug sign-in, so nothing that asks the checker alone opens such an account.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task The_password_checker_does_not_vouch_for_a_disabled_or_locked_account(bool approved, bool locked)
    {
        var gate = Gate(hostingDebug: true, new BreakGlassSettings { DebugSignIn = true });
        var user = EnabledUser();
        const string password = "Not the stored password";

        // Enabled, and with a lockout that has ended, the account is vouched for.
        user.LockoutEnd = DateTime.UtcNow.AddMinutes(-1);
        Assert.Equal(BackOfficeUserPasswordCheckerResult.ValidCredentials,
            await new DebugPasswordChecker(gate, inner: null).CheckPasswordAsync(user, password));

        user.IsApproved = approved;
        if (locked) user.LockoutEnd = DateTime.UtcNow.AddDays(1);
        Assert.Equal(BackOfficeUserPasswordCheckerResult.FallbackToDefaultChecker,
            await new DebugPasswordChecker(gate, inner: null).CheckPasswordAsync(user, password));
        // The site's own checker is asked instead, as it is without debug sign-in.
        var inner = new FixedChecker(BackOfficeUserPasswordCheckerResult.InvalidCredentials);
        Assert.Equal(BackOfficeUserPasswordCheckerResult.InvalidCredentials,
            await new DebugPasswordChecker(gate, inner).CheckPasswordAsync(user, password));
        Assert.Equal(1, inner.Calls);
    }

    /// <summary>Remote or reverse-proxied requests cannot use debug sign-in unless AllowRemoteDebugSignIn is explicitly true.</summary>
    [Theory]
    [InlineData("127.0.0.1", null, null, false, true)]
    [InlineData("::1", null, null, false, true)]
    [InlineData("::ffff:127.0.0.1", null, null, false, true)]
    [InlineData("203.0.113.10", null, null, false, false)]
    [InlineData("::ffff:203.0.113.10", null, null, false, false)]
    [InlineData(null, null, null, false, false)]
    [InlineData("127.0.0.1", "X-Real-IP", "127.0.0.1", false, false)]
    [InlineData("127.0.0.1", "CF-Connecting-IP", "127.0.0.1", false, false)]
    [InlineData("127.0.0.1", "True-Client-IP", "127.0.0.1", false, false)]
    [InlineData("127.0.0.1", "X-Forwarded-Host", "127.0.0.1", false, false)]
    [InlineData("127.0.0.1", "X-Forwarded-Proto", "127.0.0.1", false, false)]
    [InlineData("127.0.0.1", "X-Original-Host", "127.0.0.1", false, false)]
    [InlineData("127.0.0.1", "X-Original-Proto", "127.0.0.1", false, false)]
    [InlineData("127.0.0.1", "X-Forwarded-For", "203.0.113.10", false, false)]
    [InlineData("127.0.0.1", "X-Forwarded-For", "127.0.0.1", false, false)]
    [InlineData("127.0.0.1", "Forwarded", "for=203.0.113.10", false, false)]
    // ASP.NET's forwarded-headers middleware consumes X-Forwarded-For and leaves this one behind.
    [InlineData("127.0.0.1", "X-Original-For", "203.0.113.10:51724", false, false)]
    [InlineData("203.0.113.10", null, null, true, true)]
    [InlineData("127.0.0.1", "X-Forwarded-For", "203.0.113.10", true, true)]
    [InlineData("127.0.0.1", "Forwarded", "for=203.0.113.10", true, true)]
    public void Debug_sign_in_is_loopback_only_without_proxy_headers_unless_AllowRemoteDebugSignIn_is_true(
        string? remoteIp, string? headerName, string? headerValue, bool allowRemote, bool expected)
    {
        var context = new DefaultHttpContext();
        if (remoteIp is not null) context.Connection.RemoteIpAddress = IPAddress.Parse(remoteIp);
        if (headerName is not null) context.Request.Headers[headerName] = headerValue;

        var settings = new BreakGlassSettings { DebugSignIn = true, AllowRemoteDebugSignIn = allowRemote };
        Assert.Equal(expected, Gate(hostingDebug: true, settings, context).IsActive);
        // Outside Hosting:Debug, even AllowRemoteDebugSignIn never opens debug sign-in.
        Assert.False(Gate(hostingDebug: false, settings, context).IsActive);
    }

    /// <summary>
    /// One sign-in asks the gate twice, through the sign-in manager and then the password checker. A refusal is logged
    /// once for the request, and every answer stays a refusal.
    /// </summary>
    [Fact]
    public async Task A_refused_request_is_logged_once_however_often_it_is_asked()
    {
        var log = new PasswordLog();
        var accessor = new HttpContextAccessor { HttpContext = ForwardedContext() };
        var gate = new DebugSignIn(
            new FixedMonitor<HostingSettings>(new HostingSettings { Debug = true }),
            new FixedMonitor<BreakGlassSettings>(new BreakGlassSettings { DebugSignIn = true }),
            new Logger<DebugSignIn>(log),
            accessor);
        int Refusals() => log.Count(LogLevel.Warning, "Debug sign-in refused", "203.0.113.10", BreakGlassSettings.AllowRemoteDebugSignInKey);

        Assert.False(gate.IsActive);
        Assert.False(gate.IsActive);
        Assert.Equal(BackOfficeUserPasswordCheckerResult.FallbackToDefaultChecker,
            await new DebugPasswordChecker(gate, inner: null).CheckPasswordAsync(EnabledUser(), "Not the stored password"));
        Assert.Equal(1, Refusals());

        // The next request is another attempt, and is logged again.
        accessor.HttpContext = ForwardedContext();
        Assert.False(gate.IsActive);
        Assert.False(gate.IsActive);
        Assert.Equal(2, Refusals());

        static DefaultHttpContext ForwardedContext()
        {
            var context = new DefaultHttpContext();
            context.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.10");
            context.Request.Headers["X-Forwarded-For"] = "198.51.100.7";
            return context;
        }
    }

    /// <summary>Without an HTTP request context, debug sign-in stays closed unless remote debug sign-in is explicitly allowed.</summary>
    [Fact]
    public void Missing_http_context_refuses_debug_sign_in_unless_AllowRemoteDebugSignIn_is_true()
    {
        var accessor = new HttpContextAccessor { HttpContext = null };
        var localOnly = new DebugSignIn(
            new FixedMonitor<HostingSettings>(new HostingSettings { Debug = true }),
            new FixedMonitor<BreakGlassSettings>(new BreakGlassSettings { DebugSignIn = true }),
            NullLogger<DebugSignIn>.Instance,
            accessor);
        Assert.False(localOnly.IsActive);

        var remoteAllowed = new DebugSignIn(
            new FixedMonitor<HostingSettings>(new HostingSettings { Debug = true }),
            new FixedMonitor<BreakGlassSettings>(new BreakGlassSettings { DebugSignIn = true, AllowRemoteDebugSignIn = true }),
            NullLogger<DebugSignIn>.Instance,
            accessor);
        Assert.True(remoteAllowed.IsActive);
    }

    /// <summary>Settings that cannot be read close debug sign-in rather than leave it in an unknown state.</summary>
    [Fact]
    public void Invalid_settings_leave_debug_sign_in_off()
    {
        var settings = new ThrowingMonitor<BreakGlassSettings>(new OptionsValidationException(Options.DefaultName, typeof(BreakGlassSettings), ["invalid"]));
        var gate = new DebugSignIn(new FixedMonitor<HostingSettings>(new HostingSettings { Debug = true }), settings, NullLogger<DebugSignIn>.Instance);
        Assert.False(gate.IsActive);
    }

    /// <summary>The site refuses to start with an email or username that would fail to recover the administrator.</summary>
    [Theory]
    [InlineData(false, null, null, true)]
    [InlineData(false, "admin", "admin@example.test", true)]
    [InlineData(false, "", "", true)]
    [InlineData(false, null, "not an address", false)]
    [InlineData(true, null, null, true)]
    [InlineData(true, "", null, true)]
    [InlineData(true, "admin@example.test", null, true)]
    [InlineData(true, "admin", null, false)]
    public void Startup_validation_rejects_an_identity_that_would_lock_the_administrator_out(
        bool usernameIsEmail, string? username, string? email, bool valid)
    {
        var validator = new BreakGlassSettingsValidator(new FixedMonitor<SecuritySettings>(new SecuritySettings { UsernameIsEmail = usernameIsEmail }));
        var result = validator.Validate(Options.DefaultName, new BreakGlassSettings { AdminUserName = username, AdminEmail = email });
        Assert.Equal(valid, result.Succeeded);
    }

    /// <summary>
    /// A switch that is not a boolean fails when the settings are bound, which ValidateOnStart does at startup. Saved on
    /// a running site, the same failure closes debug sign-in instead of failing every sign-in, also when the other
    /// switch is on and it is the remote switch that cannot be read.
    /// </summary>
    [Theory]
    [InlineData(BreakGlassSettings.DebugSignInKey, null)]
    [InlineData(BreakGlassSettings.AllowRemoteDebugSignInKey, BreakGlassSettings.DebugSignInKey)]
    public void A_setting_that_is_not_a_boolean_fails_to_bind_and_leaves_debug_sign_in_off(string invalid, string? enabled)
    {
        var values = new Dictionary<string, string?> { [invalid] = "maybe" };
        if (enabled is not null) values[enabled] = "true";
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
        services.AddOptions<BreakGlassSettings>().BindConfiguration(BreakGlassSettings.SectionName);
        using var provider = services.BuildServiceProvider();
        Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<IOptions<BreakGlassSettings>>().Value);

        var gate = new DebugSignIn(new FixedMonitor<HostingSettings>(new HostingSettings { Debug = true }),
            provider.GetRequiredService<IOptionsMonitor<BreakGlassSettings>>(), NullLogger<DebugSignIn>.Instance,
            new HttpContextAccessor { HttpContext = LoopbackContext() });
        Assert.False(gate.IsActive);
    }

    /// <summary>
    /// A password checker the site registered, such as a directory check, is still the one asked after the package has
    /// put debug sign-in in front of it.
    /// </summary>
    [Fact]
    public async Task The_sites_own_password_checker_stays_behind_debug_sign_in()
    {
        var replaced = new FixedChecker(BackOfficeUserPasswordCheckerResult.ValidCredentials);
        var last = new FixedChecker(BackOfficeUserPasswordCheckerResult.InvalidCredentials);
        var keyed = new FixedChecker(BackOfficeUserPasswordCheckerResult.ValidCredentials);
        var services = new ServiceCollection();
        services.AddScoped<IBackOfficeUserPasswordChecker>(_ => replaced);
        services.AddSingleton<IBackOfficeUserPasswordChecker>(last);
        services.AddKeyedSingleton<IBackOfficeUserPasswordChecker>("directory", keyed);
        services.AddSingleton(Gate(hostingDebug: false, new BreakGlassSettings()));

        new BreakGlassRegistration().RegisterWith(services);

        // One checker remains, with the lifetime of the one it wraps. A keyed checker is not the one Umbraco asks, so
        // it stays as it was.
        var wrapper = Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IBackOfficeUserPasswordChecker) && !descriptor.IsKeyedService);
        Assert.Equal(ServiceLifetime.Singleton, wrapper.Lifetime);
        using var provider = services.BuildServiceProvider();
        var checker = Assert.IsType<DebugPasswordChecker>(provider.GetRequiredService<IBackOfficeUserPasswordChecker>());
        Assert.Same(keyed, provider.GetRequiredKeyedService<IBackOfficeUserPasswordChecker>("directory"));

        var user = EnabledUser();
        Assert.Equal(BackOfficeUserPasswordCheckerResult.InvalidCredentials, await checker.CheckPasswordAsync(user, "Not the stored password"));
        Assert.Equal((0, 1, 0), (replaced.Calls, last.Calls, keyed.Calls));
    }

    private static BreakGlassSettings Bind(Dictionary<string, string?> values)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(values.ToDictionary(pair => BreakGlassSettings.SectionName + ":" + pair.Key, pair => pair.Value))
            .Build().GetSection(BreakGlassSettings.SectionName).Get<BreakGlassSettings>() ?? new BreakGlassSettings();

    private static DebugSignIn Gate(bool hostingDebug, BreakGlassSettings settings, HttpContext? httpContext = null)
        => new(new FixedMonitor<HostingSettings>(new HostingSettings { Debug = hostingDebug }),
            new FixedMonitor<BreakGlassSettings>(settings),
            NullLogger<DebugSignIn>.Instance,
            new HttpContextAccessor { HttpContext = httpContext ?? LoopbackContext() });

    /// <summary>An account as an administrator has enabled it. Umbraco creates a new account disabled.</summary>
    private static BackOfficeIdentityUser EnabledUser()
    {
        var user = BackOfficeIdentityUser.CreateNew(new GlobalSettings(), "admin", "admin@example.test", "en", "Administrator");
        user.IsApproved = true;
        return user;
    }

    private static DefaultHttpContext LoopbackContext()
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        return context;
    }

    private sealed class ThrowingMonitor<T>(Exception exception) : IOptionsMonitor<T>
    {
        public T CurrentValue => throw exception;
        public T Get(string? name) => throw exception;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private sealed class FixedChecker(BackOfficeUserPasswordCheckerResult result) : IBackOfficeUserPasswordChecker
    {
        public int Calls { get; private set; }

        public Task<BackOfficeUserPasswordCheckerResult> CheckPasswordAsync(BackOfficeIdentityUser user, string password)
        {
            Calls++;
            return Task.FromResult(result);
        }
    }
}

/// <summary>An options monitor that always gives the same value.</summary>
internal sealed class FixedMonitor<T>(T value) : IOptionsMonitor<T>
{
    public T CurrentValue => value;
    public T Get(string? name) => value;
    public IDisposable? OnChange(Action<T, string?> listener) => null;
}
