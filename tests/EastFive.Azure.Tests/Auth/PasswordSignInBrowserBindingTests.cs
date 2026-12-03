using System.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Xunit;
using Xunit.Sdk;

using EastFive.Api;
using EastFive.Api.Core;
using EastFive.Azure.Auth;
using EastFive.Azure.Login;
using EastFive.Azure.Persistence.AzureStorageTables;
using EastFive.Serialization;

using Authorization = EastFive.Azure.Auth.Authorization;
using HttpStatusCode = System.Net.HttpStatusCode;
using LoginAccount = EastFive.Azure.Login.Account;

namespace EastFive.Azure.Tests.Auth;

/// <summary>
/// A username-and-password sign-in has two steps: the form saves the person's verified identity
/// on its <see cref="Authentication"/> (<c>PATCH</c>), then <c>/api/LoginRedirection</c> redeems it.
/// Checking only the second step let an attacker who started a sign-in send someone the form, let
/// them type their password, and finish the redemption from the attacker's own browser, which
/// holds the cookie. So the form checks the browser before it saves, and the redemption needs the
/// token only that form submission returned. Swaps the ambient configuration, so it runs alone.
/// </summary>
[Collection(AmbientConfigurationCollection.Name)]
public class PasswordSignInBrowserBindingTests
{
    private const string Password = "correct horse battery staple";

    public PasswordSignInBrowserBindingTests()
    {
        TestConfiguration.Ensure();
    }

    /// <summary>The two-browser replay: the victim's password is not saved, and the attacker's callback finds nothing to redeem.</summary>
    [Fact]
    public async Task AnotherBrowsersPassword_IsNotSaved_AndCannotBeRedeemed()
    {
        var login = await StartAsync();

        var victim = await WithEnforcementAsync(true, () => SubmitAsync(login, cookie: null));

        Assert.Equal(HttpStatusCode.Forbidden, victim.status);
        var stored = await login.Authentication.StorageGetAsync(a => a, () => throw new XunitException("Gone."));
        Assert.Null(stored.authenticated);
        Assert.NotEqual("success", await RedeemAsync(login.Authentication, token: string.Empty));
        Assert.NotEqual("success", await RedeemAsync(login.Authentication, token: "anything"));
    }

    [Fact]
    public async Task TheStartingBrowser_SignsIn_AndOnlyItsTokenRedeems()
    {
        var login = await StartAsync();

        var submitted = await WithEnforcementAsync(true, () => SubmitAsync(login, login.Cookie));

        Assert.Equal(HttpStatusCode.Redirect, submitted.status);
        var token = HttpUtility.ParseQueryString(submitted.location!.Query)["token"];
        Assert.False(string.IsNullOrEmpty(token), "The form returned no token.");
        Assert.Equal("success", await RedeemAsync(login.Authentication, token!));
        Assert.Equal("invalid", await RedeemAsync(login.Authentication, string.Empty));
        Assert.Equal("invalid", await RedeemAsync(login.Authentication, "not-the-token"));
    }

    /// <summary>Until enforcement is on, the form only logs: the sign-in completes as before.</summary>
    [Fact]
    public async Task AnotherBrowsersPassword_IsSaved_WhileNotEnforced()
    {
        var login = await StartAsync();

        var submitted = await WithEnforcementAsync(false, () => SubmitAsync(login, cookie: null));

        Assert.Equal(HttpStatusCode.Redirect, submitted.status);
    }

    /// <summary>A form with no sign-in behind it has nothing to check here; its callback is judged as unbound.</summary>
    [Fact]
    public async Task AFormWithNoAuthorization_IsNotCheckedAtTheForm()
    {
        var login = await StartAsync(withAuthorization: false);

        var submitted = await WithEnforcementAsync(true, () => SubmitAsync(login, cookie: null));

        Assert.Equal(HttpStatusCode.Redirect, submitted.status);
    }

    #region Helpers

    private sealed record Login(string User, IRef<Authentication> Authentication, string? Cookie);

    /// <summary>A password account, a sign-in bound to "the starting browser", and the form's record.</summary>
    private static async Task<Login> StartAsync(bool withAuthorization = true)
    {
        var user = "pw-" + Guid.NewGuid().ToString("N");
        var account = new LoginAccount
        {
            accountRef = user.MD5HashGuid().AsRef<LoginAccount>(),
            userIdentification = user,
            password = LoginAccount.GeneratePasswordHash(user, Password),
        };
        Assert.True(await account.StorageCreateAsync(created => true, onAlreadyExists: () => false));

        string? cookie = null;
        var authorizationMaybe = RefOptional<Authorization>.Empty();
        if (withAuthorization)
        {
            var authorization = new Authorization
            {
                authorizationRef = Guid.NewGuid().AsRef<Authorization>(),
                Method = CredentialProvider.IntegrationName.MD5HashGuid().AsRef<Method>(),
                LocationAuthenticationReturn = new Uri("https://app.example.com/login"),
            };
            var secret = SignInBrowserBinding.Bind(ref authorization);
            Assert.True(await authorization.StorageCreateAsync(created => true, onAlreadyExists: () => false));
            cookie = $"{SignInBrowserBinding.CookieName(authorization.id)}={secret}";
            authorizationMaybe = authorization.authorizationRef.Optional();
        }

        var authentication = new Authentication
        {
            authenticationRef = Guid.NewGuid().AsRef<Authentication>(),
            authorizationMaybe = authorizationMaybe,
            client = Guid.NewGuid().AsRef<Client>(),
        };
        Assert.True(await authentication.StorageCreateAsync(created => true, onAlreadyExists: () => false));
        return new Login(user, authentication.authenticationRef, cookie);
    }

    /// <summary>The form's PATCH with the right password, from a browser holding <paramref name="cookie"/>.</summary>
    private static async Task<(HttpStatusCode status, Uri? location)> SubmitAsync(Login login, string? cookie)
    {
        var request = Request(cookie);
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
        return (response.StatusCode, location);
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

    private static IHttpRequest Request(string? cookie)
    {
        var request = new DefaultHttpContext().Request;
        request.Method = "PATCH";
        request.Scheme = "https";
        request.Host = new HostString("app.example.com");
        request.Path = "/api/Authentication";
        if (cookie is not null)
            request.Headers.Cookie = cookie;
        return new CoreHttpRequest(request, razorViewEngine: null!, CancellationToken.None);
    }

    private static async Task<T> WithEnforcementAsync<T>(bool enforced, Func<Task<T>> body)
    {
        var original = TestConfiguration.Values!;
        EastFive.Web.Configuration.ConfigurationExtensions.Initialize(new ConfigurationBuilder()
            .AddConfiguration(original)
            .AddInMemoryCollection(new[]
            {
                new KeyValuePair<string, string?>(SessionServerConfiguration.EnforceSignInBrowserKey,
                    enforced ? "true" : "false"),
            })
            .Build());
        try
        {
            return await body();
        }
        finally
        {
            EastFive.Web.Configuration.ConfigurationExtensions.Initialize(original);
        }
    }

    #endregion
}
