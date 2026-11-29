using System.Reflection;
using System.Security.Claims;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using NUnit.Framework;
using RelistenUserService.Authentication;
using RelistenUserService.Authentication.Authorization;
using RelistenUserService.Controllers;
using RelistenUserService.Identity.Entities;
using RelistenUserService.Sonos;

namespace RelistenUserServiceTests;

/// <summary>
/// A web session may change its username and delete its account, and nothing else
/// that native clients reach through account.manage.
/// </summary>
[TestFixture]
public sealed class TestWebAccountManagementAuthorization
{
    private static readonly ReviewedAccountAccessRule UsernameChange = new(
        RelistenScopes.AccountManage,
        IdentitySessionCapabilities.UsernameChange
    );

    private static readonly ReviewedAccountAccessRule AccountDeletion = new(
        RelistenScopes.AccountManage,
        IdentitySessionCapabilities.AccountDeletion
    );

    [Test]
    public async Task A_current_web_session_may_change_its_username_and_delete_its_account()
    {
        (await AuthorizeWeb(IdentitySessionCapabilities.AllWeb, UsernameChange)).Should().BeTrue();
        (await AuthorizeWeb(IdentitySessionCapabilities.AllWeb, AccountDeletion)).Should().BeTrue();
    }

    [Test]
    public async Task A_web_session_without_the_capability_may_not()
    {
        const IdentitySessionCapabilities libraryOnly =
            IdentitySessionCapabilities.AccountProfileRead
            | IdentitySessionCapabilities.LibraryRead
            | IdentitySessionCapabilities.FavoriteMutation;
        (await AuthorizeWeb(libraryOnly, UsernameChange)).Should().BeFalse();
        (await AuthorizeWeb(libraryOnly, AccountDeletion)).Should().BeFalse();
    }

    [Test]
    public void Username_change_and_account_deletion_use_their_own_policies()
    {
        Policy(typeof(MeController).GetMethod(nameof(MeController.Patch))!)
            .Should()
            .Be(AuthenticationConstants.UsernameChangePolicy);
        Policy(typeof(AccountDeletionsController))
            .Should()
            .Be(AuthenticationConstants.AccountDeletionPolicy);
    }

    [TestCase(typeof(ConnectedClientsController))]
    [TestCase(typeof(SonosControlController))]
    [TestCase(typeof(SonosPlaybackController))]
    public void Other_account_management_stays_native_only(Type controller)
    {
        Policy(controller).Should().Be(AuthenticationConstants.AccountManagePolicy);
    }

    private static async Task<bool> AuthorizeWeb(
        IdentitySessionCapabilities capabilities,
        ReviewedAccountAccessRule rule
    )
    {
        var account = new CurrentAccountContext();
        account.SetWeb(
            new User { Id = UserId.New(), Username = "web_user" },
            SessionId.New(),
            AuthenticationConstants.LocalWebOrigin,
            capabilities
        );
        var requirement = new ReviewedAccountAccessRequirement(rule);
        var context = new AuthorizationHandlerContext(
            [requirement],
            new ClaimsPrincipal(new ClaimsIdentity("web")),
            new DefaultHttpContext { Request = { Method = HttpMethods.Patch } }
        );
        // Web sessions never reach the native authenticator.
        await new ReviewedAccountAccessAuthorizationHandler(null!, account).HandleAsync(context);
        return context.HasSucceeded;
    }

    private static string? Policy(MemberInfo member) =>
        member.GetCustomAttribute<AuthorizeAttribute>()?.Policy;
}
