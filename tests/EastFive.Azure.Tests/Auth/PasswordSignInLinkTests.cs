using System.Web;
using Microsoft.AspNetCore.Http;
using Xunit;
using Xunit.Sdk;

using EastFive.Api;
using EastFive.Api.Core;
using EastFive.Azure.Auth;
using EastFive.Azure.Login;
using EastFive.Azure.Persistence.AzureStorageTables;
using EastFive.Serialization;

using HttpStatusCode = System.Net.HttpStatusCode;
using LoginAccount = EastFive.Azure.Login.Account;

namespace EastFive.Azure.Tests.Auth;

/// <summary>
/// The link a username-and-password form returns (<c>/api/LoginRedirection?state=…&amp;token=…</c>)
/// signs in once, shortly after the password was accepted, and is not kept with the sign-in.
/// </summary>
public class PasswordSignInLinkTests
{
    private const string Password = "correct horse battery staple";

    public PasswordSignInLinkTests()
    {
        TestConfiguration.Ensure();
    }

    [Fact]
    public async Task TheLink_SignsInOnce()
    {
        var (authentication, token) = await SignedInAsync();

        Assert.Equal("success", await RedeemAsync(authentication, token));
        Assert.Equal("invalid", await RedeemAsync(authentication, token));
    }

    [Fact]
    public async Task TheLink_IsSpent_InStorage()
    {
        var (authentication, token) = await SignedInAsync();

        Assert.Equal("success", await RedeemAsync(authentication, token));

        var stored = await authentication.StorageGetAsync(a => a, () => throw new XunitException("Gone."));
        Assert.True(string.IsNullOrEmpty(stored.token));
        Assert.NotNull(stored.authenticated);
    }

    [Fact]
    public async Task TheLink_Expires()
    {
        var (authentication, token) = await SignedInAsync();

        using (AuthorizationRedemption.UseClock(() => DateTime.UtcNow + CredentialProvider.CallbackWindow + TimeSpan.FromMinutes(1)))
            Assert.Equal("invalid", await RedeemAsync(authentication, token));
    }

    [Fact]
    public async Task TheLink_Works_WithinTheWindow()
    {
        var (authentication, token) = await SignedInAsync();

        using (AuthorizationRedemption.UseClock(() => DateTime.UtcNow + CredentialProvider.CallbackWindow - TimeSpan.FromMinutes(1)))
            Assert.Equal("success", await RedeemAsync(authentication, token));
    }

    [Fact]
    public async Task TwoRedemptionsAtOnce_OnlyOneSignsIn()
    {
        var (authentication, token) = await SignedInAsync();

        var outcomes = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => RedeemAsync(authentication, token)));

        Assert.Single(outcomes, outcome => outcome == "success");
        Assert.All(outcomes.Where(outcome => outcome != "success"), outcome => Assert.Equal("invalid", outcome));
    }

    /// <summary>
    /// The success callback is what starts a sign-in, so it must run once, not merely be the one
    /// outcome returned: on a write conflict the storage driver reruns the update and keeps the
    /// rerun's answer, but lets the first attempt finish too.
    /// </summary>
    [Fact]
    public async Task TwoRedemptionsAtOnce_StartOnlyOneSignIn()
    {
        for (var round = 0; round < 10; round++)
        {
            var (authentication, token) = await SignedInAsync();
            var started = 0;

            await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
                new CredentialProvider(Guid.NewGuid(), "secret").RedeemTokenAsync(
                    new Dictionary<string, string> { ["state"] = authentication.id.ToString(), ["token"] = token },
                    parameters => { Interlocked.Increment(ref started); return "success"; },
                    (id, parameters) => "unauthenticated",
                    why => "invalid",
                    why => "could-not-connect",
                    why => "unspecified",
                    why => "failure"))));

            Assert.Equal(1, started);
        }
    }

    [Fact]
    public async Task SubmittingThePasswordAgain_AfterTheLinkIsSpent_GivesALinkThatWorks()
    {
        var login = await StartAsync();
        var first = await SubmitAsync(login);
        Assert.Equal("success", await RedeemAsync(login.Authentication, first));

        var second = await SubmitAsync(login);

        Assert.NotEqual(first, second);
        Assert.Equal("invalid", await RedeemAsync(login.Authentication, first));
        Assert.Equal("success", await RedeemAsync(login.Authentication, second));
    }

    /// <summary>Account creation and the direct login mint and redeem in one call, which still works.</summary>
    [Fact]
    public async Task AFreshlyMintedLink_RedeemedAtOnce_SignsIn()
    {
        var authentication = new Authentication
        {
            authenticationRef = Guid.NewGuid().AsRef<Authentication>(),
            authenticated = DateTime.UtcNow,
            userIdentification = "pw-" + Guid.NewGuid().ToString("N"),
            token = Guid.NewGuid().ToString("N"),
        };
        Assert.True(await authentication.StorageCreateAsync(created => true, onAlreadyExists: () => false));

        Assert.Equal("success", await RedeemAsync(authentication.authenticationRef, authentication.token));
    }

    [Fact]
    public void TheStoredSignIn_KeepsNeitherTheTokenNorTheLink()
    {
        var redeemed = new Dictionary<string, string>
        {
            ["account_id"] = "someone",
            ["state"] = Guid.NewGuid().ToString(),
            ["token"] = "the-link-token",
            ["referrer"] = "https://app.example.com/api/LoginRedirection?state=x&token=the-link-token",
        };

        var stored = StoredParameters.ToStore(new CredentialProvider(Guid.NewGuid(), "secret"), redeemed);

        Assert.Equal(new[] { "account_id", "state" }, stored.Keys.OrderBy(key => key));
        Assert.DoesNotContain(stored.Values, value => value.Contains("the-link-token"));
        new CredentialProvider(Guid.NewGuid(), "secret").ParseCredentailParameters(stored,
            (subject, state) => { Assert.Equal("someone", subject); return true; },
            why => throw new XunitException(why));
    }

    #region Helpers

    private sealed record Login(string User, IRef<Authentication> Authentication);

    private static async Task<(IRef<Authentication> authentication, string token)> SignedInAsync()
    {
        var login = await StartAsync();
        return (login.Authentication, await SubmitAsync(login));
    }

    /// <summary>A password account and a form record with no sign-in behind it (nothing to bind).</summary>
    private static async Task<Login> StartAsync()
    {
        var user = "pw-" + Guid.NewGuid().ToString("N");
        var account = new LoginAccount
        {
            accountRef = user.MD5HashGuid().AsRef<LoginAccount>(),
            userIdentification = user,
            password = LoginAccount.GeneratePasswordHash(user, Password),
        };
        Assert.True(await account.StorageCreateAsync(created => true, onAlreadyExists: () => false));
        var authentication = new Authentication
        {
            authenticationRef = Guid.NewGuid().AsRef<Authentication>(),
            authorizationMaybe = RefOptional<EastFive.Azure.Auth.Authorization>.Empty(),
            client = Guid.NewGuid().AsRef<Client>(),
        };
        Assert.True(await authentication.StorageCreateAsync(created => true, onAlreadyExists: () => false));
        return new Login(user, authentication.authenticationRef);
    }

    /// <summary>The form's PATCH with the right password; returns the link's token.</summary>
    private static async Task<string> SubmitAsync(Login login)
    {
        var request = Request();
        Uri? location = null;
        var response = await Authentication.UpdateAsync(login.Authentication, hold: false,
                login.User, Password,
                Array.Empty<Microsoft.Net.Http.Headers.MediaTypeHeaderValue>(),
                request,
            onUpdated: uri =>
            {
                location = uri;
                return request.CreateResponse(HttpStatusCode.Redirect);
            },
            onJsonPreferred: (parameters, contentType) => request.CreateResponse(HttpStatusCode.OK),
            onHeldup: (url, contentType) => request.CreateResponse(HttpStatusCode.OK),
            onNotFound: () => request.CreateResponse(HttpStatusCode.NotFound),
            onInvalidPassword: why => request.CreateResponse(HttpStatusCode.Conflict),
            onOtherBrowser: () => request.CreateResponse(HttpStatusCode.Forbidden));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var token = HttpUtility.ParseQueryString(location!.Query)["token"];
        Assert.False(string.IsNullOrEmpty(token), "The form returned no token.");
        return token!;
    }

    private static Task<string> RedeemAsync(IRef<Authentication> authentication, string token) =>
        new CredentialProvider(Guid.NewGuid(), "secret").RedeemTokenAsync(
            new Dictionary<string, string>
            {
                ["state"] = authentication.id.ToString(),
                ["token"] = token,
            },
            parameters => "success",
            (id, parameters) => "unauthenticated",
            why => "invalid",
            why => "could-not-connect",
            why => "unspecified",
            why => "failure");

    private static IHttpRequest Request()
    {
        var request = new DefaultHttpContext().Request;
        request.Method = "PATCH";
        request.Scheme = "https";
        request.Host = new HostString("app.example.com");
        request.Path = "/api/Authentication";
        return new CoreHttpRequest(request, razorViewEngine: null!, CancellationToken.None);
    }

    #endregion
}
