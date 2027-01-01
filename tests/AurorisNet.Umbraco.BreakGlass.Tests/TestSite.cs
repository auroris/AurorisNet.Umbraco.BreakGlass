using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Sync;
using Umbraco.Cms.Infrastructure.Examine;
using Umbraco.Extensions;

namespace BreakGlass.Tests;

/// <summary>
/// A normally composed Umbraco site with SQLite and Kestrel, whose <c>appsettings.json</c> the test writes while
/// it runs. The package arrives through ordinary composer discovery, as on a real site.
/// </summary>
internal sealed class TestSite(WebApplication app, PasswordLog log) : IAsyncDisposable
{
    public const string Email = "breakglass@example.test";
    public const string InstalledPassword = "Installed-only-Test5278!";
    private const string LoginPath = "/umbraco/management/api/v1/security/back-office/login";

    public IServiceProvider Services => app.Services;
    public PasswordLog Log => log;
    public Uri Address { get; } = new(app.Services.GetRequiredService<IServer>()
        .Features.Get<IServerAddressesFeature>()!.Addresses.Single());

    /// <summary>A uniquely named temporary folder for one test's sites, deleted by <see cref="DeleteRoot"/>.</summary>
    public static string CreateRoot() => Directory.CreateTempSubdirectory("breakglass-test-").FullName;

    /// <summary>
    /// Starts a site on <paramref name="root"/>, installing it unattended on the first start. The administrator is
    /// installed as <see cref="Email"/> with <see cref="InstalledPassword"/>.
    /// </summary>
    public static async Task<TestSite> StartAsync(string root, CancellationToken cancellationToken)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(TestSite).Assembly.GetName().Name,
            ContentRootPath = root,
            EnvironmentName = "Production",
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        // Only the content root's appsettings.json may set Hosting:Debug and the BreakGlass section, so that saving it
        // changes them: a source added here would override the file.
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:umbracoDbDSN"] = $"Data Source={Path.Combine(root, "umbraco.db")};Pooling=False",
            ["ConnectionStrings:umbracoDbDSN_ProviderName"] = "Microsoft.Data.Sqlite",
            ["Umbraco:CMS:Global:Id"] = "6f0c1e4e-6a39-4b8c-9d4e-0a6d3b7f2c11",
            ["Umbraco:CMS:Global:UseHttps"] = "false",
            ["Umbraco:CMS:Global:VersionCheckPeriod"] = "0",
            ["Umbraco:CMS:WebRouting:ApplicationUrlDetection"] = "FirstRequest",
            // Keep background jobs from writing to SQLite while the tests do.
            ["Umbraco:CMS:DistributedJobs:Delay"] = "01:00:00",
            ["Umbraco:CMS:Global:DatabaseServerMessenger:TimeBetweenSyncOperations"] = "01:00:00",
            ["Umbraco:CMS:TypeFinder:AdditionalAssemblyExclusionEntries:0"] = "xunit.",
            ["Umbraco:CMS:Unattended:InstallUnattended"] = "true",
            ["Umbraco:CMS:Unattended:UpgradeUnattended"] = "true",
            ["Umbraco:CMS:Unattended:UnattendedUserName"] = "Break glass administrator",
            ["Umbraco:CMS:Unattended:UnattendedUserEmail"] = Email,
            ["Umbraco:CMS:Unattended:UnattendedUserPassword"] = InstalledPassword,
        });
        // Use the real discovery path; never call this package's composer directly here.
        builder.CreateUmbracoBuilder().AddBackOffice().AddWebsite().AddComposers().Build();
        // A single server writes no server registration. Umbraco otherwise writes one 15 seconds after the start, whatever the
        // settings say, and on SQLite a write between a test's read and its next write stops that test for ten minutes.
        builder.Services.Replace(ServiceDescriptor.Singleton<IServerRoleAccessor, SingleServerRoleAccessor>());
        // In Umbraco 17.0 to 17.2 the first request starts a rebuild of the search indexes, which no test uses, and the rebuild writes
        // its progress to the database for a minute, with the same effect. Current releases do not have this handler.
        if (builder.Services.SingleOrDefault(descriptor => descriptor.ImplementationType == typeof(RebuildOnStartupHandler)) is { } rebuild)
            builder.Services.Remove(rebuild);
        // Every logger comes from the factory registered last, so this one hears every category, Umbraco's included.
        var log = new PasswordLog();
        builder.Services.AddSingleton<ILoggerFactory>(log);
        builder.Services.AddSingleton<TestTwoFactorProvider>();
        builder.Services.AddSingleton<ITwoFactorProvider>(services => services.GetRequiredService<TestTwoFactorProvider>());
        builder.Services.PostConfigure<BackOfficeIdentityOptions>(options =>
            options.Tokens.ProviderMap[TestTwoFactorProvider.Name] = new TokenProviderDescriptor(typeof(TestTwoFactorProvider)));

        var app = builder.Build();
        try
        {
            await app.BootUmbracoAsync();
            app.UseUmbraco().WithMiddleware(u => { u.UseBackOffice(); u.UseWebsite(); })
                .WithEndpoints(u => { u.UseBackOfficeEndpoints(); u.UseWebsiteEndpoints(); });
            await app.StartAsync(cancellationToken);
            // Umbraco installs in a hosted service after the server starts, then raises its started notification.
            var installer = app.Services.GetServices<IHostedService>().OfType<BackgroundService>()
                .SingleOrDefault(service => service.GetType().Name == "UnattendedUpgradeBackgroundService");
            if (installer?.ExecuteTask is { } installation)
                await installation.WaitAsync(TimeSpan.FromMinutes(3), cancellationToken);
            var runtime = app.Services.GetRequiredService<IRuntimeState>();
            var ready = ContentRoutingReady(app.Services);
            var waited = Stopwatch.StartNew();
            while ((runtime.Level != RuntimeLevel.Run || !ready()) && runtime.Level != RuntimeLevel.BootFailed
                && waited.Elapsed < TimeSpan.FromMinutes(1))
                await Task.Delay(100, cancellationToken);
            Assert.True(runtime.Level == RuntimeLevel.Run, runtime.BootFailedException?.ToString() ?? runtime.Level.ToString());
            Assert.True(ready(), "Umbraco did not finish initializing its content caches.");
            return new TestSite(app, log);
        }
        catch
        {
            await app.StopAsync(CancellationToken.None);
            await app.DisposeAsync();
            await Serilog.Log.CloseAndFlushAsync();
            throw;
        }
    }

    /// <summary>
    /// Whether Umbraco has initialized its content caches. Umbraco 18.1 added IContentRoutingReadiness; earlier releases
    /// are ready once the runtime level is Run. Reflection keeps the tests building against every supported release.
    /// </summary>
    private static Func<bool> ContentRoutingReady(IServiceProvider services)
    {
        var type = typeof(IRuntimeState).Assembly.GetType("Umbraco.Cms.Core.Routing.IContentRoutingReadiness");
        if (type is null) return () => true;
        var readiness = services.GetRequiredService(type);
        var isReady = type.GetProperty("IsReady")!;
        return () => (bool)isReady.GetValue(readiness)!;
    }

    /// <summary>Writes the content root's <c>appsettings.json</c>, which a running site reloads.</summary>
    public static Task WriteSettingsAsync(string root, object settings)
        => File.WriteAllTextAsync(Path.Combine(root, "appsettings.json"), JsonSerializer.Serialize(settings));

    /// <summary>Signs in through the backoffice's own login endpoint, as the login form does.</summary>
    public async Task<HttpStatusCode> LoginAsync(string username, string password, IReadOnlyDictionary<string, string>? headers = null)
    {
        using var client = new HttpClient(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false })
        {
            BaseAddress = Address, Timeout = TimeSpan.FromSeconds(30),
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, LoginPath)
        {
            Content = JsonContent.Create(new { username, password }),
        };
        if (headers is not null)
        {
            foreach (var header in headers)
                request.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }
        using var response = await client.SendAsync(request);
        var signedIn = response.Headers.TryGetValues("Set-Cookie", out var cookies)
            && cookies.Any(cookie => cookie.StartsWith("UMB_UCONTEXT=", StringComparison.Ordinal));
        // A success that sets no session cookie would not be a sign-in.
        Assert.Equal(response.StatusCode == HttpStatusCode.OK, signedIn);
        return response.StatusCode;
    }

    /// <summary>The built-in administrator, read fresh from the database.</summary>
    public Task<BackOfficeIdentityUser> AdministratorAsync() => UserAsync(Constants.Security.SuperUserKey);

    /// <summary>A backoffice user, read fresh from the database.</summary>
    public async Task<BackOfficeIdentityUser> UserAsync(Guid key)
    {
        using var scope = Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IBackOfficeUserManager>().FindByIdAsync(key.ToString()))!;
    }

    /// <summary>
    /// Creates an enabled backoffice user in the Editors group, with the email address as its username, and returns
    /// its key.
    /// </summary>
    public async Task<Guid> CreateUserAsync(string email, string password)
    {
        using var scope = Services.CreateScope();
        var created = await scope.ServiceProvider.GetRequiredService<IUserService>().CreateAsync(Constants.Security.SuperUserKey,
            new Umbraco.Cms.Core.Models.UserCreateModel
            {
                UserName = email, Email = email, Name = "Break glass editor",
                UserGroupKeys = new HashSet<Guid> { Constants.Security.EditorGroupKey },
            }, approveUser: true);
        Assert.True(created.Success, created.Status.ToString());
        var key = created.Result.CreatedUser!.Key;
        var users = scope.ServiceProvider.GetRequiredService<IBackOfficeUserManager>();
        var user = (await users.FindByIdAsync(key.ToString()))!;
        // Umbraco gives a created user a generated password, so set it the way a reset does.
        var reset = await users.ChangePasswordWithResetAsync(user.Id, await users.GeneratePasswordResetTokenAsync(user), password);
        Assert.True(reset.Succeeded, string.Join("; ", reset.Errors.Select(error => error.Description)));
        return key;
    }

    /// <summary>Enables or disables a backoffice user.</summary>
    public async Task SetApprovedAsync(Guid key, bool approved)
    {
        using var scope = Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<IBackOfficeUserManager>();
        var user = (await users.FindByIdAsync(key.ToString()))!;
        user.IsApproved = approved;
        var saved = await users.UpdateAsync(user);
        Assert.True(saved.Succeeded, string.Join("; ", saved.Errors.Select(error => error.Description)));
    }

    /// <summary>
    /// How many debug sign-ins the audit log holds for a backoffice user, asked for by the account they are filed
    /// under. Umbraco's query by entity returns nothing for the built-in administrator, whose id is -1, so the tests
    /// ask this way for another user and by <see cref="DebugSignInAuditsByUserAsync"/> for the administrator.
    /// </summary>
    public async Task<int> DebugSignInAuditsAsync(Guid key)
    {
        using var scope = Services.CreateScope();
        var user = (await scope.ServiceProvider.GetRequiredService<IUserService>().GetAsync(key))!;
        var entries = await scope.ServiceProvider.GetRequiredService<IAuditService>().GetItemsByEntityAsync(user.Id, 0, 100);
        return entries.Items.Count(entry => IsDebugSignIn(entry, user.Id));
    }

    /// <summary>
    /// How many debug sign-ins the audit log holds for a backoffice user, asked for by the user who acted. A debug
    /// sign-in is filed as the account's own act on itself, so this query returns the administrator's entries too.
    /// </summary>
    public async Task<int> DebugSignInAuditsByUserAsync(Guid key)
    {
        using var scope = Services.CreateScope();
        var user = (await scope.ServiceProvider.GetRequiredService<IUserService>().GetAsync(key))!;
        var entries = await scope.ServiceProvider.GetRequiredService<IAuditService>().GetPagedItemsByUserAsync(key, 0, 100);
        return entries.Items.Count(entry => entry.UserId == user.Id && IsDebugSignIn(entry, user.Id));
    }

    private static bool IsDebugSignIn(Umbraco.Cms.Core.Models.IAuditItem entry, int account)
        => entry.AuditType == Umbraco.Cms.Core.Models.AuditType.Custom && entry.Id == account
            && entry.EntityType == "User" && entry.Comment == "BreakGlass debug sign-in.";

    /// <summary>Whether the administrator's stored hash matches, without the password checker debug sign-in changes.</summary>
    public async Task<bool> HasPasswordAsync(string password)
    {
        var administrator = await AdministratorAsync();
        return administrator.PasswordHash is { } hash
            && Services.GetRequiredService<IPasswordHasher<BackOfficeIdentityUser>>()
                .VerifyHashedPassword(administrator, hash, password) != PasswordVerificationResult.Failed;
    }

    public async Task<(bool Locked, int Failures)> LockoutAsync()
    {
        using var scope = Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<IBackOfficeUserManager>();
        var administrator = (await users.FindByIdAsync(Constants.Security.SuperUserKey.ToString()))!;
        return (await users.IsLockedOutAsync(administrator), administrator.AccessFailedCount);
    }

    /// <summary>Locks the administrator out for a day, as too many failed sign-ins would.</summary>
    public Task LockAsync() => SetLockoutAsync(Constants.Security.SuperUserKey, locked: true);

    /// <summary>Locks a backoffice user out for a day, or ends its lockout.</summary>
    public async Task SetLockoutAsync(Guid key, bool locked)
    {
        using var scope = Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<IBackOfficeUserManager>();
        var user = (await users.FindByIdAsync(key.ToString()))!;
        var end = locked ? DateTimeOffset.UtcNow.AddDays(1) : DateTimeOffset.UtcNow.AddMinutes(-1);
        Assert.True((await users.SetLockoutEndDateAsync(user, end)).Succeeded);
    }

    /// <summary>
    /// Umbraco's own password check for a backoffice user, which asks the site's password checker first. It runs
    /// outside a request, so debug sign-in applies to it only while remote debug sign-in is allowed.
    /// </summary>
    public async Task<bool> CheckPasswordAsync(Guid key, string password)
    {
        using var scope = Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<IBackOfficeUserManager>();
        return await users.CheckPasswordAsync((await users.FindByIdAsync(key.ToString()))!, password);
    }

    public async Task<string> TwoFactorProvidersAsync()
    {
        using var scope = Services.CreateScope();
        return string.Join(",", await scope.ServiceProvider.GetRequiredService<ITwoFactorLoginService>()
            .GetEnabledTwoFactorProviderNamesAsync(Constants.Security.SuperUserKey));
    }

    public async Task EnrollTwoFactorAsync()
    {
        using var scope = Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<ITwoFactorLoginService>().SaveAsync(new Umbraco.Cms.Core.Models.TwoFactorLogin
        {
            UserOrMemberKey = Constants.Security.SuperUserKey, ProviderName = TestTwoFactorProvider.Name,
            Secret = "test-only-secret", Confirmed = true,
        });
    }

    public async Task DisableTwoFactorAsync()
    {
        using var scope = Services.CreateScope();
        Assert.True(await scope.ServiceProvider.GetRequiredService<ITwoFactorLoginService>()
            .DisableAsync(Constants.Security.SuperUserKey, TestTwoFactorProvider.Name));
    }

    /// <summary>Polls for up to 15 seconds, for changes that a saved settings file causes in the background.</summary>
    public static async Task WaitUntilAsync(Func<Task<bool>> condition, string what)
    {
        for (var attempt = 0; attempt < 150; attempt++)
        {
            if (await condition()) return;
            await Task.Delay(100);
        }
        Assert.Fail($"Waited 15 seconds for {what}.");
    }

    public async ValueTask DisposeAsync()
    {
        await app.StopAsync(CancellationToken.None);
        await app.DisposeAsync();
        await Serilog.Log.CloseAndFlushAsync();
    }

    /// <summary>Deletes a folder from <see cref="CreateRoot"/>, and nothing else.</summary>
    public static void DeleteRoot(string root)
    {
        var fullRoot = Path.GetFullPath(root);
        var temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) + Path.DirectorySeparatorChar;
        if (!fullRoot.StartsWith(temp, StringComparison.OrdinalIgnoreCase)
            || !Path.GetFileName(fullRoot).StartsWith("breakglass-test-", StringComparison.Ordinal))
            throw new InvalidOperationException($"Unexpected test directory: {fullRoot}");
        // SQLite can hold the file briefly after the site stops.
        for (var attempt = 0; ; attempt++)
        {
            try { Directory.Delete(fullRoot, recursive: true); return; }
            catch (IOException) when (attempt < 20) { Thread.Sleep(250); }
        }
    }
}

/// <summary>
/// Records everything a site logs, whichever class writes it, so a test can check that no password is written and
/// read what the package reported. It is the site's logger factory; a test without a site makes loggers from it.
/// </summary>
internal sealed class PasswordLog : ILoggerFactory
{
    private static readonly string Configurator = typeof(ConfiguredAdminPassword).FullName!;

    public ConcurrentQueue<(string Category, LogLevel Level, string Message)> Entries { get; } = new();

    /// <summary>Every message, with the text of its exception.</summary>
    public IEnumerable<string> Messages => Entries.Select(entry => entry.Message);

    /// <summary>The errors of the administrator configurator alone, so that an error elsewhere is not taken for one of its own.</summary>
    public ConcurrentQueue<string> Errors { get; } = new();

    /// <summary>How many messages of a level contain every one of the texts.</summary>
    public int Count(LogLevel level, params string[] texts)
        => Entries.Count(entry => entry.Level == level && texts.All(text => entry.Message.Contains(text, StringComparison.Ordinal)));

    public ILogger CreateLogger(string categoryName) => new CategoryLog(this, categoryName);
    public void AddProvider(ILoggerProvider provider) { }
    public void Dispose() { }

    private sealed class CategoryLog(PasswordLog log, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception) + (exception is null ? "" : Environment.NewLine + exception);
            log.Entries.Enqueue((category, logLevel, message));
            if (logLevel >= LogLevel.Error && category == Configurator) log.Errors.Enqueue(message);
        }
    }
}

/// <summary>A two-factor provider with a fixed code, so a test can enrol the administrator.</summary>
internal sealed class TestTwoFactorProvider : IUserTwoFactorTokenProvider<BackOfficeIdentityUser>, ITwoFactorProvider
{
    public const string Name = "Break glass test authenticator";
    public const string Code = "123456";
    public string ProviderName => Name;
    public Task<string> GenerateAsync(string purpose, UserManager<BackOfficeIdentityUser> manager, BackOfficeIdentityUser user) => Task.FromResult(Code);
    public Task<bool> ValidateAsync(string purpose, string token, UserManager<BackOfficeIdentityUser> manager, BackOfficeIdentityUser user) => Task.FromResult(token == Code);
    public Task<bool> CanGenerateTwoFactorTokenAsync(UserManager<BackOfficeIdentityUser> manager, BackOfficeIdentityUser user) => Task.FromResult(true);
    public Task<ISetupTwoFactorModel> GetSetupDataAsync(Guid userOrMemberKey, string secret) => throw new NotSupportedException();
    public bool ValidateTwoFactorPIN(string secret, string token) => token == Code;
    public bool ValidateTwoFactorSetup(string secret, string token) => token == Code;
}
