using System.Reflection;
using System.Security.Claims;
using Acre.Administration;
using Acre.Pages.Admin;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.RazorPages.Infrastructure;
using Microsoft.AspNetCore.Routing;
using Xunit;

namespace Acre.Tests;

/// <summary>Who may open and do what in the console.</summary>
public sealed class ConsoleAccessTests
{
    private static readonly Type[] Pages = typeof(AdminPage).Assembly.GetTypes()
        .Where(t => !t.IsAbstract && t.IsSubclassOf(typeof(PageModel)) && t.Namespace == typeof(AdminPage).Namespace).ToArray();

    private static ClaimsPrincipal Person(string? role, params Claim[] claims) =>
        new(new ClaimsIdentity([.. claims, .. role is null ? Array.Empty<Claim>() : [new Claim(ClaimTypes.Role, role)]], "test"));

    [Fact]
    public void Every_console_page_declares_its_role()
    {
        Assert.NotEmpty(Pages);
        Assert.Empty(Pages.Where(p => p.GetCustomAttribute<RequiresAttribute>() is null).Select(p => p.Name));
    }

    /// <summary>A new action has to be added here on purpose before maintainers can use it.</summary>
    [Fact]
    public void Maintainers_may_do_exactly_this()
    {
        var allowed = Pages.SelectMany(p => p.GetMethods().Where(m => m.Name.StartsWith("OnPost", StringComparison.Ordinal))
                .Where(m => ConsoleAccess.Needed(p, m) == ConsoleRole.Maintainer)
                .Select(m => p.Name.Replace("Model", "", StringComparison.Ordinal) + "." + m.Name["OnPost".Length..].Replace("Async", "", StringComparison.Ordinal)))
            .Order(StringComparer.Ordinal);
        Assert.Equal(
        [
            "Account.Codes", "Account.Enroll", "Account.Password", "Account.RemoveFactor", "Accounts.Move", "Accounts.Owner",
            "DirectoryAccount.Description", "DirectoryAccount.Owner", "DirectoryAccount.Placement", "DirectoryAccount.Schedule", "DirectoryAccount.SchedulePreview", "DirectoryAccount.Start", "Exports.Create",
            "FolderRules.Back", "FolderRules.Delete", "FolderRules.Enable", "FolderRules.Order", "FolderRules.Save", "FolderRules.Test", "Folders.Changes", "Folders.Create",
            "Folders.Delete", "Folders.Ignore", "Folders.Inherit", "Folders.Move", "Folders.Owner", "Folders.Save", "Folders.Schedule", "Folders.SchedulePreview", "Group.Changes",
            "Group.Description", "Group.Owner", "Group.Placement", "Group.Schedule", "Group.SchedulePreview", "Group.Start", "Groups.DeleteView", "Groups.Move",
            "Groups.Owner", "Groups.SaveView", "Integrations.Sync", "Operations.Retry", "Owner.Reassign", "Review.Cancel", "Review.Decide",
            "Review.Fallback", "Review.Reissue", "Review.Resolve", "Reviews.Bulk", "Reviews.CancelAll"
        ], allowed);
        Assert.All([typeof(SettingsModel), typeof(SourceModel), typeof(TrustModel), typeof(AccessModel), typeof(CertificateModel), typeof(AdministratorsModel), typeof(SignInModel)],
            page => Assert.Equal(ConsoleRole.Admin, ConsoleAccess.Needed(page, null)));
    }

    private sealed class Undeclared : PageModel;

    [Theory]
    [InlineData("Admin", typeof(SettingsModel), null, true)]
    [InlineData("Maintainer", typeof(SettingsModel), null, false)]
    [InlineData("Maintainer", typeof(IntegrationsModel), nameof(IntegrationsModel.OnPostSyncAsync), true)]
    [InlineData("Maintainer", typeof(IntegrationsModel), nameof(IntegrationsModel.OnPostTestAsync), false)]
    [InlineData("Maintainer", typeof(Undeclared), null, false)]
    [InlineData(null, typeof(IndexModel), null, false)]
    public async Task The_server_refuses_what_the_role_does_not_allow(string? role, Type page, string? handler, bool allowed)
    {
        var instance = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(page);
        var action = new PageContext(new ActionContext(new DefaultHttpContext { User = Person(role) }, new RouteData(), new CompiledPageActionDescriptor()));
        var context = new PageHandlerExecutingContext(action, [], handler is null ? null : new HandlerMethodDescriptor { MethodInfo = page.GetMethod(handler)! },
            new Dictionary<string, object?>(), instance);
        var ran = false;
        await new ConsoleAccessFilter().OnPageHandlerExecutionAsync(context, () =>
        {
            ran = true;
            return Task.FromResult(new PageHandlerExecutedContext(action, [], context.HandlerMethod, instance));
        });
        Assert.Equal(allowed, ran);
        Assert.Equal(allowed, context.Result is not ForbidResult);
    }

    [Fact]
    public void The_higher_role_wins_and_two_factor_accounts_need_their_second_factor()
    {
        var both = new ClaimsPrincipal(new ClaimsIdentity([new(ClaimTypes.Role, "Maintainer"), new(ClaimTypes.Role, "Admin")], "test"));
        Assert.Equal(ConsoleRole.Admin, both.Role());
        var on = new Claim(ConsoleAccess.TwoFactorClaim, "on");
        Assert.True(Person("Maintainer").MayEnter());
        Assert.False(Person(null).MayEnter());
        Assert.False(Person("Admin", on).MayEnter());
        Assert.True(Person("Admin", on, new Claim("amr", "mfa")).MayEnter());
    }

    [Fact]
    public void An_enrollment_ticket_belongs_to_one_account()
    {
        var tickets = new EnrollmentTicket(new EphemeralDataProtectionProvider());
        Assert.True(tickets.Accepts(tickets.Issue("a"), "a"));
        Assert.False(tickets.Accepts(tickets.Issue("a"), "b"));
        Assert.False(tickets.Accepts("nonsense", "a"));
        Assert.False(tickets.Accepts(null, "a"));
    }
}
