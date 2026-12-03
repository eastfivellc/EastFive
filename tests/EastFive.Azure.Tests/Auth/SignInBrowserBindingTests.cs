using HttpStatusCode = System.Net.HttpStatusCode;
using System.Collections.Concurrent;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Xunit;
using Xunit.Sdk;

using EastFive.Api;
using EastFive.Api.Core;
using EastFive.Azure.Auth;
using EastFive.Azure.OAuth.Server;
using EastFive.Azure.Persistence.AzureStorageTables;

[assembly: EastFive.Azure.Tests.Auth.BrowserBoundTestLoginProvider]

namespace EastFive.Azure.Tests.Auth;

/// <summary>
/// A sign-in finishes only in the browser that started it. Whoever starts a sign-in chooses its
/// authorization id, which is both the provider's <c>state</c> and what a session redeems, so
/// without this an attacker could start one, send someone the real provider link, and redeem the
/// id when that person signs in. Starting a sign-in (<c>POST /api/XAuthorization</c>,
/// <c>GET /oauth/authorize/login</c>) sets a per-authorization cookie and stores only its hash;
/// the provider's callback, for a method that binds (<see cref="IBindSignInToBrowser"/>), requires
/// that cookie once <see cref="SessionServerConfiguration.EnforceSignInBrowserKey"/> is on, and
/// only logs while it is off. Swaps the ambient configuration, so it runs alone.
/// </summary>
[Collection(AmbientConfigurationCollection.Name)]
public class SignInBrowserBindingTests
{
    private static readonly IRef<Method> BoundMethod = BrowserBoundTestLogin.MethodId.AsRef<Method>();

    public SignInBrowserBindingTests()
    {
        TestConfiguration.Ensure();
    }

    #region Starting a sign-in sets the cookie

    [Fact]
    public async Task Start_SetsAnHttpOnlyCrossSiteCookie_NamedForTheAuthorization()
    {
        var (authorization, setCookie) = await StartAsync();

        var attributes = setCookie.Split(';').Select(part => part.Trim().ToLowerInvariant()).ToArray();
        Assert.StartsWith(SignInBrowserBinding.CookieName(authorization.id) + "=", setCookie.Split(';')[0]);
        Assert.Contains("httponly", attributes);
        Assert.Contains("secure", attributes);
        // Microsoft returns by a cross-site form POST, which carries only a SameSite=None cookie.
        Assert.Contains("samesite=none", attributes);
        Assert.Contains("path=/", attributes);
        Assert.Contains(attributes, attribute => attribute.StartsWith("max-age="));
    }

    [Fact]
    public async Task Start_StoresOnlyAHashOfTheCookie_AndNeverReturnsIt()
    {
        var authorizationId = Guid.NewGuid();
        var response = await CallerParametersSignInTests.RouteAsync("POST", "/api/XAuthorization",
            json: CreateBody(authorizationId));
        var secret = CookieValue(SetCookieFor(response, authorizationId));
        var body = await CallerParametersSignInTests.BodyAsync(response);

        var stored = await StoredAsync(authorizationId.AsRef<Authorization>());
        Assert.False(string.IsNullOrEmpty(stored.browserBinding), "The authorization stores no binding.");
        Assert.NotEqual(secret, stored.browserBinding);
        Assert.DoesNotContain(secret, body);
        Assert.DoesNotContain(stored.browserBinding, body);
    }

    /// <summary>Two tabs, two sign-ins: each has its own cookie, so the second does not replace the first.</summary>
    [Fact]
    public async Task TwoStarts_GetTwoCookies_AndBothComplete()
    {
        var first = await StartAsync();
        var second = await StartAsync();
        Assert.NotEqual(CookieName(first.setCookie), CookieName(second.setCookie));

        var bothCookies = $"{CookiePair(first.setCookie)}; {CookiePair(second.setCookie)}";
        await WithEnforcementAsync(true, async () =>
        {
            Assert.NotEqual(RefusedForBrowser, await CallbackAsync(first.authorization, bothCookies));
            Assert.NotEqual(RefusedForBrowser, await CallbackAsync(second.authorization, bothCookies));
            return true;
        });
    }

    [Fact]
    public async Task OAuthLogin_SetsTheCookie_ForTheSignInItStarts()
    {
        var requestRef = Guid.NewGuid().AsRef<OAuthAuthorizeRequest>();
        var pending = new OAuthAuthorizeRequest
        {
            @ref = requestRef,
            clientId = "client",
            redirectUri = "https://client.example.com/callback",
            status = OAuthAuthorizeRequest.StatusPending,
            createdOn = DateTime.UtcNow,
        };
        Assert.True(await pending.StorageCreateAsync(created => true, onAlreadyExists: () => false));

        var response = await CallerParametersSignInTests.RouteAsync("GET",
            $"/oauth/authorize/login?{OAuthAuthorize.OAuthRequestParameterName}={requestRef.id}&method={BoundMethod.id}");

        var setCookie = Assert.Single(SetCookies(response),
            cookie => cookie.StartsWith(SignInBrowserBinding.CookiePrefix));
        var authorizationId = Guid.ParseExact(CookieName(setCookie)[SignInBrowserBinding.CookiePrefix.Length..], "N");
        var stored = await StoredAsync(authorizationId.AsRef<Authorization>());
        Assert.False(string.IsNullOrEmpty(stored.browserBinding), "The OAuth sign-in stores no binding.");
    }

    #endregion

    /// <summary>Google's and Microsoft's sign-ins all bind: their callbacks are reached by a browser.</summary>
    [Fact]
    public void GoogleAndMicrosoft_BindEverySignIn()
    {
        var google = new EastFive.Azure.Auth.Google.GoogleProvider("client-id", "secret",
            new Uri("https://accounts.google.com/o/oauth2/v2/auth"),
            new Uri("https://oauth2.googleapis.com/token"),
            "https://accounts.google.com", keys: null!);
        var microsoft = new EastFive.Azure.Auth.Microsoft.MicrosoftProvider("client-id", "secret",
            new Uri("https://login.microsoftonline.com/common/oauth2/v2.0/authorize"),
            new Uri("https://login.microsoftonline.com/common/oauth2/v2.0/token"),
            "https://login.microsoftonline.com/{tenantid}/v2.0", keys: null!);
        var anySignIn = new Authorization { authorizationRef = Guid.NewGuid().AsRef<Authorization>() };

        Assert.True(Assert.IsAssignableFrom<IBindSignInToBrowser>(google).RequiresBrowser(anySignIn));
        Assert.True(Assert.IsAssignableFrom<IBindSignInToBrowser>(microsoft).RequiresBrowser(anySignIn));
    }

    /// <summary>
    /// The username-and-password page is the provider link too: someone else's browser could open
    /// a sign-in an attacker started and type their password into it, so it binds every sign-in.
    /// </summary>
    [Fact]
    public void ThePasswordProvider_BindsEverySignIn()
    {
        var password = new EastFive.Azure.Login.CredentialProvider(Guid.NewGuid(), "secret");
        var anySignIn = new Authorization { authorizationRef = Guid.NewGuid().AsRef<Authorization>() };

        Assert.True(Assert.IsAssignableFrom<IBindSignInToBrowser>(password).RequiresBrowser(anySignIn));
    }

    /// <summary>
    /// A <c>__Host-</c> cookie: the browser refuses one set with a <c>Domain</c>, so a sibling
    /// subdomain cannot plant a sign-in's cookie for the API's host.
    /// </summary>
    [Fact]
    public async Task TheCookie_IsAHostOnlyCookie()
    {
        var (authorization, setCookie) = await StartAsync();

        Assert.StartsWith("__Host-", SignInBrowserBinding.CookieName(authorization.id));
        Assert.DoesNotContain(setCookie.Split(';'), part => part.Trim().StartsWith("domain=", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The caller chooses an <c>XAuthorization</c> id. If another site could make the victim's
    /// browser start one (a cross-site form POST), it would plant the cookie for an id it knows,
    /// so a start the browser reports as cross-site binds nothing.
    /// </summary>
    [Theory]
    [InlineData("Sec-Fetch-Site", "cross-site")]
    [InlineData("Sec-Fetch-Site", "same-site")]
    [InlineData("Origin", "https://attacker.example")]
    public async Task ACrossSiteStart_BindsNothing_AndItsCallbackIsRefused(string header, string value)
    {
        var authorizationId = Guid.NewGuid();
        var response = await CallerParametersSignInTests.RouteAsync("POST", "/api/XAuthorization",
            json: CreateBody(authorizationId),
            headers: new Dictionary<string, string> { [header] = value });
        Assert.True(response.StatusCode == HttpStatusCode.Created,
            $"{(int)response.StatusCode} {response.ReasonPhrase}");

        Assert.DoesNotContain(SetCookies(response), cookie => cookie.StartsWith(SignInBrowserBinding.CookiePrefix));
        var stored = await StoredAsync(authorizationId.AsRef<Authorization>());
        Assert.True(string.IsNullOrEmpty(stored.browserBinding), "A cross-site start was bound.");
        var outcome = await WithEnforcementAsync(true,
            () => CallbackAsync(authorizationId.AsRef<Authorization>(), cookie: null));
        Assert.Equal(RefusedForBrowser, outcome);
    }

    [Theory]
    [InlineData("Sec-Fetch-Site", "same-origin")]
    [InlineData("Origin", "https://app.example.com")]
    public async Task ASameOriginStart_Binds(string header, string value)
    {
        var authorizationId = Guid.NewGuid();
        var response = await CallerParametersSignInTests.RouteAsync("POST", "/api/XAuthorization",
            json: CreateBody(authorizationId),
            headers: new Dictionary<string, string> { [header] = value });

        SetCookieFor(response, authorizationId);
        var stored = await StoredAsync(authorizationId.AsRef<Authorization>());
        Assert.False(string.IsNullOrEmpty(stored.browserBinding));
    }

    /// <summary>The account-request launch starts a provider sign-in too (a server-chosen id).</summary>
    [Fact]
    public async Task AccountRequestLaunch_SetsTheCookie_ForTheSignInItStarts()
    {
        var response = await CallerParametersSignInTests.RouteAsync("GET",
            $"/api/AccountRequest/{AccountRequest.LaunchAction}?method={BoundMethod.id}");

        var setCookie = Assert.Single(SetCookies(response),
            cookie => cookie.StartsWith(SignInBrowserBinding.CookiePrefix));
        var authorizationId = Guid.ParseExact(CookieName(setCookie)[SignInBrowserBinding.CookiePrefix.Length..], "N");
        var stored = await StoredAsync(authorizationId.AsRef<Authorization>());
        Assert.False(string.IsNullOrEmpty(stored.browserBinding), "The launched sign-in stores no binding.");
    }

    #region The callback, enforced

    [Fact]
    public async Task Callback_WithItsCookie_Completes()
    {
        var (authorization, setCookie) = await StartAsync();

        var outcome = await WithEnforcementAsync(true, () => CallbackAsync(authorization, CookiePair(setCookie)));

        Assert.NotEqual(RefusedForBrowser, outcome);
    }

    /// <summary>The attack: the person signs in at the provider, but their browser never started this sign-in.</summary>
    [Fact]
    public async Task Callback_WithoutTheCookie_IsRefused_AndLeavesTheAuthorizationUntouched()
    {
        var (authorization, _) = await StartAsync();

        var outcome = await WithEnforcementAsync(true, () => CallbackAsync(authorization, cookie: null));

        Assert.Equal(RefusedForBrowser, outcome);
        var stored = await StoredAsync(authorization);
        Assert.False(stored.authorized);
        Assert.Null(stored.accountIdMaybe);
        Assert.True(stored.parameters is null || stored.parameters.Count == 0,
            "The refused callback stored the provider's answer.");
    }

    [Fact]
    public async Task Callback_WithAnotherSignInsCookieValue_IsRefused()
    {
        var (authorization, _) = await StartAsync();
        var (_, otherSetCookie) = await StartAsync();
        var forged = $"{SignInBrowserBinding.CookieName(authorization.id)}={CookieValue(otherSetCookie)}";

        var outcome = await WithEnforcementAsync(true, () => CallbackAsync(authorization, forged));

        Assert.Equal(RefusedForBrowser, outcome);
    }

    /// <summary>A method that binds requires the cookie however its sign-in was started.</summary>
    [Fact]
    public async Task Callback_ForASignInNoBrowserWasBoundTo_IsRefused()
    {
        var authorization = await SeedUnboundAsync();

        var outcome = await WithEnforcementAsync(true, () => CallbackAsync(authorization, cookie: null));

        Assert.Equal(RefusedForBrowser, outcome);
    }

    /// <summary>
    /// A callback with no <c>state</c> creates its authorization as it signs in; for a method that
    /// binds, no browser started it, so it is refused like any unbound sign-in.
    /// </summary>
    [Fact]
    public async Task ACallbackWithNoState_IsChecked()
    {
        var request = Request(cookie: null);
        var method = new Method { authenticationId = BoundMethod, name = BrowserBoundTestLogin.Name };
        var values = new Dictionary<string, string>
        {
            [BrowserBoundTestLogin.SubjectParameter] = "direct-" + Guid.NewGuid().ToString("N"),
        };
        var created = Guid.NewGuid().AsRef<Authorization>();

        var outcome = await WithEnforcementAsync(true, () => Redirection.AuthenticationAsync(method, values,
                RoutedTestApplication.Shared, request, endpoints: null!, request.RequestUri,
                created.Optional(),
            (uri, accountId, modifier) => "redirected",
            () => "not-found",
            why => "could-not-connect",
            why => "refused:" + why,
            checkSignInBrowser: true));

        Assert.Equal(RefusedForBrowser, outcome);
        Assert.False(await created.StorageGetAsync(stored => true, () => false),
            "The refused callback stored an authorization.");
    }

    /// <summary>The provider exempts a sign-in the server started itself (an EHR launch, for one).</summary>
    [Fact]
    public async Task Callback_ForAServerStartedSignIn_NeedsNoCookie()
    {
        var authorization = await SeedUnboundAsync();
        BrowserBoundTestLogin.ServerStarted.TryAdd(authorization.id, true);

        var outcome = await WithEnforcementAsync(true, () => CallbackAsync(authorization, cookie: null));

        Assert.NotEqual(RefusedForBrowser, outcome);
    }

    [Fact]
    public async Task Callback_ForAMethodThatDoesNotBind_NeedsNoCookie()
    {
        var method = new Method
        {
            authenticationId = RedemptionTestLogin.MethodId.AsRef<Method>(),
            name = "RedemptionTestLogin",
        };
        var request = Request(cookie: null);

        var outcome = await WithEnforcementAsync(true, () => Redirection.AuthenticationAsync(method,
                new Dictionary<string, string> { [RedemptionTestLogin.SubjectParameter] = "unbound-" + Guid.NewGuid().ToString("N") },
                RoutedTestApplication.Shared, request, endpoints: null!, request.RequestUri,
                Guid.NewGuid().AsRef<Authorization>().Optional(),
            (uri, accountId, modifier) => "redirected",
            () => "not-found",
            why => "could-not-connect",
            why => "refused:" + why,
            checkSignInBrowser: true));

        Assert.NotEqual(RefusedForBrowser, outcome);
    }

    /// <summary>
    /// Only the browser's callback is checked: <c>Authorization.ReplayAsync</c> and other server-side
    /// callers of <see cref="Redirection.AuthenticationAsync"/> carry no browser.
    /// </summary>
    [Fact]
    public async Task ServerSideAuthentication_IsNotChecked()
    {
        var (authorization, _) = await StartAsync();

        var outcome = await WithEnforcementAsync(true,
            () => CallbackAsync(authorization, cookie: null, checkSignInBrowser: false));

        Assert.NotEqual(RefusedForBrowser, outcome);
    }

    /// <summary>The callback route path: <see cref="Redirection.ProcessRequestAsync"/> checks.</summary>
    [Fact]
    public async Task ProcessRequest_ChecksTheBrowser()
    {
        var (authorization, _) = await StartAsync();
        var request = Request(cookie: null);
        var method = new Method { authenticationId = BoundMethod, name = BrowserBoundTestLogin.Name };

        var outcome = await WithEnforcementAsync(true, async () =>
        {
            var response = await Redirection.ProcessRequestAsync(method, CallbackValues(authorization),
                    RoutedTestApplication.Shared, request, endpoints: null!, urlHelper: null!,
                (uri, accountId) => request.CreateRedirectResponse(uri),
                why => request.CreateResponse(HttpStatusCode.NotFound, why),
                why => request.CreateResponse(HttpStatusCode.BadGateway, why),
                why => request.CreateResponse(HttpStatusCode.Forbidden).AddReason(why));
            return response.ReasonPhrase;
        });

        Assert.Equal(SignInBrowserBinding.RefusedReason, outcome);
    }

    #endregion

    #region Not yet enforced

    /// <summary>Until the setting is on, a callback without the cookie is logged, not refused.</summary>
    [Fact]
    public async Task Callback_WithoutTheCookie_CompletesWhileNotEnforced()
    {
        var (authorization, _) = await StartAsync();

        var outcome = await WithEnforcementAsync(false, () => CallbackAsync(authorization, cookie: null));

        Assert.NotEqual(RefusedForBrowser, outcome);
    }

    #endregion

    #region Helpers

    private static readonly string RefusedForBrowser = "refused:" + SignInBrowserBinding.RefusedReason;

    private static string CreateBody(Guid authorizationId) =>
        $$$"""{"id":"{{{authorizationId}}}","method":"{{{BoundMethod.id}}}","location_authentication_return":"https://app.example.com/login"}""";

    /// <summary>Starts a sign-in as the page does, returning its authorization and the cookie set for it.</summary>
    private static async Task<(IRef<Authorization> authorization, string setCookie)> StartAsync()
    {
        var authorizationId = Guid.NewGuid();
        var response = await CallerParametersSignInTests.RouteAsync("POST", "/api/XAuthorization",
            json: CreateBody(authorizationId));
        Assert.True(response.StatusCode == HttpStatusCode.Created,
            $"{(int)response.StatusCode} {response.ReasonPhrase}");
        return (authorizationId.AsRef<Authorization>(), SetCookieFor(response, authorizationId));
    }

    /// <summary>An authorization for the binding method that no browser start created.</summary>
    private static async Task<IRef<Authorization>> SeedUnboundAsync()
    {
        var authorization = new Authorization
        {
            authorizationRef = Guid.NewGuid().AsRef<Authorization>(),
            Method = BoundMethod,
            LocationAuthenticationReturn = new Uri("https://app.example.com/login"),
        };
        Assert.True(await authorization.StorageCreateAsync(created => true, onAlreadyExists: () => false));
        return authorization.authorizationRef;
    }

    private static Dictionary<string, string> CallbackValues(IRef<Authorization> authorization) => new()
    {
        [BrowserBoundTestLogin.SubjectParameter] = "bound-" + Guid.NewGuid().ToString("N"),
        [BrowserBoundTestLogin.StateParameter] = authorization.id.ToString(),
    };

    /// <summary>The provider's callback for <paramref name="authorization"/>, from a browser holding <paramref name="cookie"/>.</summary>
    private static Task<string> CallbackAsync(IRef<Authorization> authorization, string? cookie,
        bool checkSignInBrowser = true)
    {
        var request = Request(cookie);
        var method = new Method { authenticationId = BoundMethod, name = BrowserBoundTestLogin.Name };
        return Redirection.AuthenticationAsync(method, CallbackValues(authorization),
                RoutedTestApplication.Shared, request, endpoints: null!, request.RequestUri,
                RefOptional<Authorization>.Empty(),
            (uri, accountId, modifier) => "redirected",
            () => "not-found",
            why => "could-not-connect",
            why => "refused:" + why,
            checkSignInBrowser: checkSignInBrowser);
    }

    private static IHttpRequest Request(string? cookie)
    {
        var request = new DefaultHttpContext().Request;
        request.Method = "GET";
        request.Scheme = "https";
        request.Host = new HostString("app.example.com");
        request.Path = "/auth/BrowserBoundRedirect";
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

    private static Task<Authorization> StoredAsync(IRef<Authorization> authorization) =>
        authorization.StorageGetAsync(
            stored => stored,
            () => throw new XunitException("The authorization was not stored."));

    private static IEnumerable<string> SetCookies(IHttpResponse response) =>
        response.Headers.TryGetValue("Set-Cookie", out var values) ? values : Array.Empty<string>();

    private static string SetCookieFor(IHttpResponse response, Guid authorizationId) =>
        Assert.Single(SetCookies(response),
            cookie => cookie.StartsWith(SignInBrowserBinding.CookieName(authorizationId) + "="));

    private static string CookiePair(string setCookie) => setCookie.Split(';')[0].Trim();

    private static string CookieName(string setCookie) => CookiePair(setCookie).Split('=', 2)[0];

    private static string CookieValue(string setCookie) => CookiePair(setCookie).Split('=', 2)[1];

    #endregion
}

/// <summary>Registers <see cref="BrowserBoundTestLogin"/> through the domain attribute scan.</summary>
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class BrowserBoundTestLoginProviderAttribute : Attribute, IProvideLoginProvider
{
    public Task<TResult> ProvideLoginProviderAsync<TResult>(
        Func<IProvideLogin, TResult> onLoaded,
        Func<string, TResult> onNotAvailable) =>
        Task.FromResult(onLoaded(new BrowserBoundTestLogin()));
}

/// <summary>
/// A login method that binds its sign-ins to the browser (as Google's and Microsoft's do), and whose
/// callback names its authorization in <see cref="StateParameter"/>. A sign-in listed in
/// <see cref="ServerStarted"/> is exempt, as a server-started EHR launch is.
/// </summary>
public sealed class BrowserBoundTestLogin : IProvideLogin, IProvideLoginUnlisted, IBindSignInToBrowser
{
    public static readonly Guid MethodId = new("9c41e6a2-3b7d-4f58-a0c2-6d1e8b5f4a73");
    public const string Name = "BrowserBoundTestLogin";
    public const string SubjectParameter = "subject";
    public const string StateParameter = "state";

    public static readonly ConcurrentDictionary<Guid, bool> ServerStarted = new();

    public Type CallbackController => typeof(BrowserBoundTestLogin);

    public Guid Id => MethodId;

    public string Method => Name;

    public bool RequiresBrowser(Authorization authorization) =>
        !ServerStarted.ContainsKey(authorization.id);

    public Uri GetLoginUrl(Guid state, Uri responseControllerLocation, Func<Type, Uri> controllerToLocation) =>
        new($"https://login.example.test/bound?state={state}");

    public Uri GetLogoutUrl(Guid state, Uri responseControllerLocation, Func<Type, Uri> controllerToLocation) =>
        new($"https://login.example.test/bound/logout?state={state}");

    public Uri GetSignupUrl(Guid state, Uri responseControllerLocation, Func<Type, Uri> controllerToLocation) =>
        new($"https://login.example.test/bound/signup?state={state}");

    public Task<TResult> RedeemTokenAsync<TResult>(IDictionary<string, string> responseParams,
        Func<IDictionary<string, string>, TResult> onSuccess,
        Func<Guid?, IDictionary<string, string>, TResult> onNotAuthenticated,
        Func<string, TResult> onInvalidToken,
        Func<string, TResult> onCouldNotConnect,
        Func<string, TResult> onUnspecifiedConfiguration,
        Func<string, TResult> onFailure) =>
        Task.FromResult(onSuccess(responseParams));

    public TResult ParseCredentailParameters<TResult>(IDictionary<string, string> responseParams,
        Func<string, IRefOptional<Authorization>, TResult> onSuccess,
        Func<string, TResult> onFailure)
    {
        if (responseParams is null || !responseParams.TryGetValue(SubjectParameter, out var subject))
            return onFailure("No subject.");
        return responseParams.TryGetValue(StateParameter, out var state) && Guid.TryParse(state, out var id)
            ? onSuccess(subject, id.AsRef<Authorization>().Optional())
            : onSuccess(subject, RefOptional<Authorization>.Empty());
    }
}
