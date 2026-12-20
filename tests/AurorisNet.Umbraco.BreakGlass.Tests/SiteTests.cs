using System.Net;
using BreakGlass.Compatibility;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Configuration;
using Umbraco.Cms.Core.Configuration.Models;
using Umbraco.Cms.Core.Security;

namespace BreakGlass.Tests;

/// <summary>
/// Runs both features on real sites through the backoffice login endpoint, changing the settings by saving
/// <c>appsettings.json</c> as an administrator would. Umbraco keeps static state, so the tests of one class, which
/// xunit runs one at a time, hold every site.
/// </summary>
public sealed class SiteTests
{
    private const string FirstPassword = "First-configured-password91!";
    private const string ChangedPassword = "  Changed-configured-password92!  ";
    private const string RejectedPassword = "2short!";
    private const string RenamedAdministrator = "recovered@example.test";
    private const string MovedEmail = "moved@example.test";
    private const string AnyPassword = "Not the administrator's password";
    private const string Editor = "editor@example.test";
    private const string EditorPassword = "Editor-only-password93!";
    private static readonly HttpStatusCode[] Refused = [HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden];

    /// <summary>The password applies at startup and on every save, recovering a locked account with two-factor enrolment.</summary>
    [Fact]
    public async Task Configured_password_applies_at_startup_and_when_the_file_is_saved()
    {
        var root = TestSite.CreateRoot();
        try
        {
            await TestSite.WriteSettingsAsync(root, new { BreakGlass = new { AdminPassword = FirstPassword } });
            await using var site = await TestSite.StartAsync(root, TestContext.Current.CancellationToken);

            // Startup replaces the installed password, and the administrator signs in with the configured one.
            await TestSite.WaitUntilAsync(() => site.HasPasswordAsync(FirstPassword), "the configured password at startup");
            Assert.Equal(HttpStatusCode.OK, await site.LoginAsync(TestSite.Email, FirstPassword));
            Assert.Equal(HttpStatusCode.Unauthorized, await site.LoginAsync(TestSite.Email, TestSite.InstalledPassword));
            // Usernames are email addresses on a default site, so the username is left alone.
            Assert.Equal(TestSite.Email, (await site.AdministratorAsync()).UserName);

            // A second account, to show at the end that the configured password is the administrator's alone.
            var editor = await site.CreateUserAsync(Editor, EditorPassword);
            var editorBefore = await site.UserAsync(editor);
            Assert.NotNull(editorBefore.PasswordHash);

            // A locked account with two-factor enrolment is recovered by saving a new password.
            for (var attempt = 0; attempt < 6; attempt++)
                Assert.Contains(await site.LoginAsync(TestSite.Email, AnyPassword), Refused);
            Assert.True((await site.LockoutAsync()).Locked);
            await site.EnrollTwoFactorAsync();
            Assert.Equal(TestTwoFactorProvider.Name, await site.TwoFactorProvidersAsync());
            await TestSite.WriteSettingsAsync(root, new { BreakGlass = new { AdminPassword = ChangedPassword } });
            await TestSite.WaitUntilAsync(() => site.HasPasswordAsync(ChangedPassword), "the saved password");
            await TestSite.WaitUntilAsync(async () => await site.LockoutAsync() == (false, 0), "the lockout to be lifted");
            await TestSite.WaitUntilAsync(async () => await site.TwoFactorProvidersAsync() == "", "two-factor enrolment to be removed");
            // The password is used exactly as written, spaces included.
            Assert.False(await site.HasPasswordAsync(ChangedPassword.Trim()));
            Assert.Equal(HttpStatusCode.OK, await site.LoginAsync(TestSite.Email, ChangedPassword));
            var changed = await site.AdministratorAsync();

            // The same password saved again recovers the account once more and rotates nothing, so an unrelated
            // change to the file does not sign the administrator out. A save can be applied twice, so what is locked
            // or disabled here may already be recovered before the next save: only the outcome is certain.
            await site.LockAsync();
            await site.EnrollTwoFactorAsync();
            await TestSite.WriteSettingsAsync(root, new { BreakGlass = new { AdminPassword = ChangedPassword }, Unrelated = 1 });
            await TestSite.WaitUntilAsync(async () => await site.LockoutAsync() == (false, 0), "the lockout to be lifted again");
            await TestSite.WaitUntilAsync(async () => await site.TwoFactorProvidersAsync() == "", "two-factor enrolment to be removed again");
            var reapplied = await site.AdministratorAsync();
            Assert.Equal(changed.PasswordHash, reapplied.PasswordHash);
            Assert.Equal(changed.SecurityStamp, reapplied.SecurityStamp);

            // A disabled administrator is enabled again: nothing may stand between the configured password and the account.
            await site.SetApprovedAsync(Umbraco.Cms.Core.Constants.Security.SuperUserKey, false);
            await TestSite.WriteSettingsAsync(root, new { BreakGlass = new { AdminPassword = ChangedPassword }, Unrelated = 2 });
            await TestSite.WaitUntilAsync(async () => (await site.AdministratorAsync()).IsApproved, "the administrator to be enabled again");
            Assert.Equal(HttpStatusCode.OK, await site.LoginAsync(TestSite.Email, ChangedPassword));

            // Without a password nothing is recovered. An email address saved with an empty password is applied alone.
            await TestSite.WriteSettingsAsync(root, new { BreakGlass = new { AdminPassword = "", AdminEmail = MovedEmail } });
            await TestSite.WaitUntilAsync(async () => (await site.AdministratorAsync()).Email == MovedEmail, "the email address to be applied");
            Assert.Equal(TestSite.Email, (await site.AdministratorAsync()).UserName);
            // From here no save holds a valid password, so a two-factor enrolment has to stay: through a username
            // saved alone, and through a password that Umbraco rejects, which is logged.
            await site.EnrollTwoFactorAsync();
            await TestSite.WriteSettingsAsync(root, new { BreakGlass = new { AdminPassword = "", AdminUserName = MovedEmail, AdminEmail = MovedEmail } });
            await TestSite.WaitUntilAsync(async () => (await site.AdministratorAsync()).UserName == MovedEmail, "the username to be applied");
            var moved = (await site.AdministratorAsync()).SecurityStamp;
            var errors = site.Log.Errors.Count;
            await TestSite.WriteSettingsAsync(root, new { BreakGlass = new { AdminPassword = RejectedPassword, AdminUserName = MovedEmail, AdminEmail = MovedEmail } });
            await TestSite.WaitUntilAsync(() => Task.FromResult(site.Log.Errors.Count > errors), "the rejected password to be logged");
            // Saves are applied one after another, so the saves before the rejected one have finished too.
            Assert.True(await site.HasPasswordAsync(ChangedPassword));
            Assert.Equal(moved, (await site.AdministratorAsync()).SecurityStamp);
            Assert.Equal(TestTwoFactorProvider.Name, await site.TwoFactorProvidersAsync());

            // The username and email apply on reload too, and the administrator signs in with the new name.
            await TestSite.WriteSettingsAsync(root, new
            {
                BreakGlass = new { AdminPassword = ChangedPassword, AdminUserName = RenamedAdministrator, AdminEmail = RenamedAdministrator },
            });
            await TestSite.WaitUntilAsync(async () => (await site.AdministratorAsync()) is { UserName: RenamedAdministrator, Email: RenamedAdministrator },
                "the administrator to be renamed");
            await TestSite.WaitUntilAsync(async () => await site.TwoFactorProvidersAsync() == "", "two-factor enrolment to be removed after the rename");
            Assert.Equal(HttpStatusCode.OK, await site.LoginAsync(RenamedAdministrator, ChangedPassword));
            Assert.True(await site.HasPasswordAsync(ChangedPassword));

            // None of this reached the second account: it is as it was, and opens with its own password only.
            var editorAfter = await site.UserAsync(editor);
            Assert.Equal(editorBefore.PasswordHash, editorAfter.PasswordHash);
            Assert.Equal(editorBefore.SecurityStamp, editorAfter.SecurityStamp);
            Assert.Equal(Editor, editorAfter.UserName);
            Assert.Equal(Editor, editorAfter.Email);
            foreach (var password in new[] { FirstPassword, ChangedPassword })
                Assert.Equal(HttpStatusCode.Unauthorized, await site.LoginAsync(Editor, password));
            Assert.Equal(HttpStatusCode.OK, await site.LoginAsync(Editor, EditorPassword));

            // No password was logged by the package, by Umbraco or by anything else on the site.
            Assert.Contains(site.Log.Entries, entry => entry.Category.StartsWith("Umbraco.", StringComparison.Ordinal));
            foreach (var password in new[] { TestSite.InstalledPassword, FirstPassword, ChangedPassword, RejectedPassword, EditorPassword })
                Assert.DoesNotContain(site.Log.Messages, message => message.Contains(password.Trim(), StringComparison.Ordinal));
        }
        finally { TestSite.DeleteRoot(root); }
    }

    /// <summary>Debug sign-in opens a locked account with any password, and saving the settings closes and reopens it.</summary>
    [Fact]
    public async Task Debug_sign_in_needs_debug_mode_and_its_switch_while_normal_passwords_keep_working()
    {
        var root = TestSite.CreateRoot();
        try
        {
            await TestSite.WriteSettingsAsync(root, Settings(debug: true, debugSignIn: null));
            await using var site = await TestSite.StartAsync(root, TestContext.Current.CancellationToken);
            using (var scope = site.Services.CreateScope())
            {
                var major = scope.ServiceProvider.GetRequiredService<IUmbracoVersion>().Version.Major;
                var api = scope.ServiceProvider.GetRequiredService<IUmbracoApi>();
                Assert.Equal(major, api.MajorVersion);
                Assert.Equal(major == 17 ? typeof(Umbraco17Api) : typeof(Umbraco18Api), api.GetType());
                // Every name Umbraco or a site asks a sign-in manager by gives the one debug sign-in manager of the request.
                var manager = scope.ServiceProvider.GetRequiredService<DebugBackOfficeSignInManager>();
                Assert.Same(manager, scope.ServiceProvider.GetRequiredService<Umbraco.Cms.Web.Common.Security.IBackOfficeSignInManager>());
                Assert.Same(manager, scope.ServiceProvider.GetRequiredService<ICoreBackOfficeSignInManager>());
                Assert.Same(manager, scope.ServiceProvider.GetRequiredService<SignInManager<BackOfficeIdentityUser>>());
                Assert.Same(manager, scope.ServiceProvider.GetRequiredService<Umbraco.Cms.Api.Management.Security.BackOfficeSignInManager>());
                Assert.IsType<DebugPasswordChecker>(scope.ServiceProvider.GetRequiredService<IBackOfficeUserPasswordChecker>());
            }

            var administrator = Umbraco.Cms.Core.Constants.Security.SuperUserKey;
            var editor = await site.CreateUserAsync(Editor, EditorPassword);

            // Debug mode alone does not enable the bypass: the setting must be explicitly true.
            Assert.False(site.Services.GetRequiredService<IOptionsMonitor<BreakGlassSettings>>().CurrentValue.DebugSignIn);
            await AssertNormalSignInAsync(site, HttpStatusCode.OK);
            await TestSite.WriteSettingsAsync(root, Settings(debug: true, debugSignIn: true));
            await TestSite.WaitUntilAsync(() => Task.FromResult(site.Services.GetRequiredService<IOptionsMonitor<BreakGlassSettings>>().CurrentValue.DebugSignIn),
                "debug sign-in to be explicitly enabled");

            // Once enabled, any nonempty password works for an existing account, past lockout and two-factor.
            Assert.Equal(0, await site.DebugSignInAuditsByUserAsync(administrator));
            await site.EnrollTwoFactorAsync();
            await site.LockAsync();
            Assert.True((await site.LockoutAsync()).Locked);
            var before = await site.AdministratorAsync();
            Assert.Equal(HttpStatusCode.OK, await site.LoginAsync(TestSite.Email, AnyPassword));
            var after = await site.AdministratorAsync();
            Assert.Equal((false, 0), await site.LockoutAsync());
            Assert.NotEqual(before.LastLoginDate, after.LastLoginDate);
            // Debug sign-in changes neither the credentials nor the enrolment.
            Assert.Equal(before.PasswordHash, after.PasswordHash);
            Assert.Equal(TestTwoFactorProvider.Name, await site.TwoFactorProvidersAsync());
            Assert.NotEqual(HttpStatusCode.OK, await site.LoginAsync(TestSite.Email, ""));
            Assert.NotEqual(HttpStatusCode.OK, await site.LoginAsync("nobody@example.test", AnyPassword));
            // The sign-in is reported with a warning in the log, and written to the administrator's audit log. The two
            // refused sign-ins are not.
            Assert.Equal(1, site.Log.Count(LogLevel.Warning, "Debug sign-in for backoffice user", BreakGlassSettings.DebugSignInKey));
            Assert.Equal(1, await site.DebugSignInAuditsByUserAsync(administrator));

            // Any other enabled account opens the same way, and the sign-in is written to its audit log.
            Assert.Equal(0, await site.DebugSignInAuditsAsync(editor));
            Assert.Equal(HttpStatusCode.OK, await site.LoginAsync(Editor, AnyPassword));
            Assert.Equal(1, await site.DebugSignInAuditsAsync(editor));
            Assert.Equal(1, await site.DebugSignInAuditsByUserAsync(editor));

            // A disabled account stays closed whatever the password, the administrator's included, and opens again
            // once it is enabled. A refused sign-in is not audited as a debug sign-in.
            foreach (var (key, username, password) in new[] { (editor, Editor, EditorPassword), (administrator, TestSite.Email, TestSite.InstalledPassword) })
            {
                await site.SetApprovedAsync(key, false);
                Assert.False((await site.UserAsync(key)).IsApproved);
                Assert.Contains(await site.LoginAsync(username, AnyPassword), Refused);
                Assert.Contains(await site.LoginAsync(username, password), Refused);
                await site.SetApprovedAsync(key, true);
                Assert.Equal(HttpStatusCode.OK, await site.LoginAsync(username, AnyPassword));
            }
            Assert.Equal(2, await site.DebugSignInAuditsAsync(editor));
            Assert.Equal(2, await site.DebugSignInAuditsByUserAsync(administrator));

            // The switch turns it off, and the real password works as usual.
            await TestSite.WriteSettingsAsync(root, Settings(debug: true, debugSignIn: false));
            await TestSite.WaitUntilAsync(() => Task.FromResult(!site.Services.GetRequiredService<IOptionsMonitor<BreakGlassSettings>>().CurrentValue.DebugSignIn),
                "the switch to be read");
            // Two-factor enrolment is asked for again; once it is removed, the real password signs in.
            await AssertNormalSignInAsync(site, HttpStatusCode.PaymentRequired);
            await site.DisableTwoFactorAsync();
            await AssertNormalSignInAsync(site, HttpStatusCode.OK);
            Assert.Equal(HttpStatusCode.Unauthorized, await site.LoginAsync(Editor, AnyPassword));
            Assert.Equal(HttpStatusCode.OK, await site.LoginAsync(Editor, EditorPassword));

            // Outside debug mode the switch has no effect.
            await TestSite.WriteSettingsAsync(root, Settings(debug: false, debugSignIn: true));
            await TestSite.WaitUntilAsync(() => Task.FromResult(!site.Services.GetRequiredService<IOptionsMonitor<HostingSettings>>().CurrentValue.Debug),
                "debug mode to be switched off");
            Assert.True(site.Services.GetRequiredService<IOptionsMonitor<BreakGlassSettings>>().CurrentValue.DebugSignIn);
            await AssertNormalSignInAsync(site, HttpStatusCode.OK);

            // Saving debug mode back on restores explicitly enabled debug sign-in without a restart.
            await TestSite.WriteSettingsAsync(root, Settings(debug: true, debugSignIn: true));
            await TestSite.WaitUntilAsync(() => Task.FromResult(site.Services.GetRequiredService<IOptionsMonitor<HostingSettings>>().CurrentValue.Debug),
                "debug mode to be switched on");
            Assert.Equal(HttpStatusCode.OK, await site.LoginAsync(TestSite.Email, AnyPassword));

            // A switch saved with a value that is not a boolean closes debug sign-in and says so in the log, while the
            // site keeps running and the real password still signs in. Correcting the file opens it again.
            await TestSite.WriteSettingsAsync(root, new
            {
                Umbraco = new { CMS = new { Hosting = new { Debug = true } } }, BreakGlass = new { DebugSignIn = "maybe" },
            });
            await TestSite.WaitUntilAsync(() => Task.FromResult(DebugSignInSwitch(site) is null), "the invalid switch to be read");
            await AssertNormalSignInAsync(site, HttpStatusCode.OK);
            Assert.True(site.Log.Count(LogLevel.Error, "Debug sign-in is off because the BreakGlass settings are invalid") > 0);
            await TestSite.WriteSettingsAsync(root, Settings(debug: true, debugSignIn: true));
            await TestSite.WaitUntilAsync(() => Task.FromResult(DebugSignInSwitch(site) == true), "the corrected switch to be read");
            Assert.Equal(HttpStatusCode.OK, await site.LoginAsync(TestSite.Email, AnyPassword));

            // Reverse-proxied requests carrying X-Forwarded-For or Forwarded headers are refused by default,
            // even though the underlying TCP socket to Kestrel is 127.0.0.1, unless AllowRemoteDebugSignIn is true.
            var forwardedFor = new Dictionary<string, string> { ["X-Forwarded-For"] = "203.0.113.10" };
            var forwardedHeader = new Dictionary<string, string> { ["Forwarded"] = "for=203.0.113.10;proto=https" };
            var refusals = site.Log.Count(LogLevel.Warning, "Debug sign-in refused", BreakGlassSettings.AllowRemoteDebugSignInKey);
            Assert.Equal(HttpStatusCode.Unauthorized, await site.LoginAsync(TestSite.Email, AnyPassword, forwardedFor));
            Assert.Equal(HttpStatusCode.Unauthorized, await site.LoginAsync(TestSite.Email, AnyPassword, forwardedHeader));
            Assert.Equal(HttpStatusCode.OK, await site.LoginAsync(TestSite.Email, TestSite.InstalledPassword, forwardedFor));
            // Each refused request is logged once, with the setting that would allow it, so the operator can see why
            // the door stayed shut. The sign-in with the real password was refused debug sign-in as well.
            Assert.Equal(refusals + 3, site.Log.Count(LogLevel.Warning, "Debug sign-in refused", BreakGlassSettings.AllowRemoteDebugSignInKey));

            await TestSite.WriteSettingsAsync(root, Settings(debug: true, debugSignIn: true, allowRemoteDebugSignIn: true));
            await TestSite.WaitUntilAsync(() => Task.FromResult(site.Services.GetRequiredService<IOptionsMonitor<BreakGlassSettings>>().CurrentValue.AllowRemoteDebugSignIn),
                "AllowRemoteDebugSignIn to be explicitly enabled");
            Assert.Equal(HttpStatusCode.OK, await site.LoginAsync(TestSite.Email, AnyPassword, forwardedFor));
            Assert.Equal(HttpStatusCode.OK, await site.LoginAsync(TestSite.Email, AnyPassword, forwardedHeader));

            // Umbraco's own password check asks the package's checker. It vouches for an enabled account with any
            // password, and never for a disabled or locked one, which only its real password passes.
            Assert.True(await site.CheckPasswordAsync(editor, AnyPassword));
            await site.SetApprovedAsync(editor, false);
            Assert.False(await site.CheckPasswordAsync(editor, AnyPassword));
            Assert.True(await site.CheckPasswordAsync(editor, EditorPassword));
            await site.SetApprovedAsync(editor, true);
            await site.SetLockoutAsync(editor, locked: true);
            Assert.False(await site.CheckPasswordAsync(editor, AnyPassword));
            Assert.True(await site.CheckPasswordAsync(editor, EditorPassword));
            await site.SetLockoutAsync(editor, locked: false);
            Assert.True(await site.CheckPasswordAsync(editor, AnyPassword));

            // Removing the setting restores normal authentication even while debug mode stays on.
            await TestSite.WriteSettingsAsync(root, Settings(debug: true, debugSignIn: null));
            await TestSite.WaitUntilAsync(() => Task.FromResult(!site.Services.GetRequiredService<IOptionsMonitor<BreakGlassSettings>>().CurrentValue.DebugSignIn),
                "debug sign-in to default to off after removing the setting");
            await AssertNormalSignInAsync(site, HttpStatusCode.OK);

            // No password was logged, whichever password was typed and whoever wrote the message.
            foreach (var password in new[] { TestSite.InstalledPassword, AnyPassword, EditorPassword })
                Assert.DoesNotContain(site.Log.Messages, message => message.Contains(password, StringComparison.Ordinal));
        }
        finally { TestSite.DeleteRoot(root); }
    }

    /// <summary>A site whose settings could not recover the administrator does not start, so the mistake shows at once.</summary>
    [Fact]
    public async Task The_site_refuses_to_start_with_an_email_that_cannot_recover_the_administrator()
    {
        var root = TestSite.CreateRoot();
        try
        {
            await TestSite.WriteSettingsAsync(root, new { BreakGlass = new { AdminEmail = "not an address" } });
            var refused = await Assert.ThrowsAsync<OptionsValidationException>(
                () => TestSite.StartAsync(root, TestContext.Current.CancellationToken));
            Assert.Contains(BreakGlassSettings.AdminEmailKey, refused.Message, StringComparison.Ordinal);
        }
        finally { TestSite.DeleteRoot(root); }
    }

    private static object Settings(bool debug, bool? debugSignIn, bool? allowRemoteDebugSignIn = null) => (debugSignIn, allowRemoteDebugSignIn) switch
    {
        ({ } enabled, { } allowRemote) => new { Umbraco = new { CMS = new { Hosting = new { Debug = debug } } }, BreakGlass = new { DebugSignIn = enabled, AllowRemoteDebugSignIn = allowRemote } },
        ({ } enabled, null) => new { Umbraco = new { CMS = new { Hosting = new { Debug = debug } } }, BreakGlass = new { DebugSignIn = enabled } },
        _ => new { Umbraco = new { CMS = new { Hosting = new { Debug = debug } } } },
    };

    /// <summary>The switch as the site reads it now, or null while the saved settings cannot be read.</summary>
    private static bool? DebugSignInSwitch(TestSite site)
    {
        try { return site.Services.GetRequiredService<IOptionsMonitor<BreakGlassSettings>>().CurrentValue.DebugSignIn; }
        catch (InvalidOperationException) { return null; }
    }

    /// <summary>Only the real password signs in, with the status a site without the package would return.</summary>
    private static async Task AssertNormalSignInAsync(TestSite site, HttpStatusCode realPassword)
    {
        using (var scope = site.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<IBackOfficeUserManager>();
            var administrator = (await users.FindByIdAsync(Umbraco.Cms.Core.Constants.Security.SuperUserKey.ToString()))!;
            Assert.False(await users.CheckPasswordAsync(administrator, AnyPassword));
            Assert.True(await users.CheckPasswordAsync(administrator, TestSite.InstalledPassword));
        }
        Assert.Equal(HttpStatusCode.Unauthorized, await site.LoginAsync(TestSite.Email, AnyPassword));
        Assert.Equal(realPassword, await site.LoginAsync(TestSite.Email, TestSite.InstalledPassword));
        // Clear the failed attempt, so the next check starts from the same state.
        using (var scope = site.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<IBackOfficeUserManager>();
            Assert.True((await users.ResetAccessFailedCountAsync((await users.FindByIdAsync(Umbraco.Cms.Core.Constants.Security.SuperUserKey.ToString()))!)).Succeeded);
        }
    }
}
