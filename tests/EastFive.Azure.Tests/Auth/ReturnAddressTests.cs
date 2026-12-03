using HttpStatusCode = System.Net.HttpStatusCode;
using System.Text;
using System.Web;

using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

using Xunit;
using Xunit.Sdk;

using EastFive.Api;
using EastFive.Api.Core;
using EastFive.Api.Framework;
using EastFive.Azure.Auth;
using EastFive.Azure.Persistence.AzureStorageTables;

namespace EastFive.Azure.Tests.Auth;

/// <summary>
/// Sign-in return addresses are checked against <see cref="SessionServerConfiguration.AllowedReturnHostsKey"/>
/// (plus the host the request came in on): when an authorization is created, and again just before
/// each redirect to an address a caller supplied. The test host allows
/// <see cref="TestConfiguration.AllowedReturnHosts"/>; requests come in on <c>app.example.com</c>.
/// </summary>
public class ReturnAddressTests
{
    private const string RequestHost = "app.example.com";
    private const string OutsideHost = "outside.example.net";
    private static readonly Uri RequestUri = new($"https://{RequestHost}/auth/TestRedirect");
    private static readonly IRef<Method> TestMethod = RedemptionTestLogin.MethodId.AsRef<Method>();

    public ReturnAddressTests()
    {
        TestConfiguration.Ensure();
    }

    #region The rule (pure)

    [Theory]
    [InlineData("https://app.example.com/login", true)]
    [InlineData("https://APP.example.com:8443/login", true)]
    [InlineData("https://allowed.example.com/login", true)]
    [InlineData("http://localhost:5173/login", true)]
    [InlineData("https://localhost:7064/", true)]
    [InlineData("https://outside.example.net/login", false)]
    [InlineData("https://app.example.com.outside.example.net/login", false)]
    [InlineData("https://allowed.example.com@outside.example.net/login", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("ftp://app.example.com/file", false)]
    public void TheHostDecides(string address, bool allowed)
    {
        Assert.Equal(allowed, ReturnAddress.IsHostAllowed(new Uri(address), RequestUri,
            new[] { "allowed.example.com", "localhost" }));
    }

    /// <summary>
    /// A listed internationalized name matches the address however either is spelled (Unicode or
    /// its ASCII form); IP literals still match.
    /// </summary>
    [Theory]
    [InlineData("https://bücher.example/login", "bücher.example", true)]
    [InlineData("https://xn--bcher-kva.example/login", "bücher.example", true)]
    [InlineData("https://bücher.example/login", "xn--bcher-kva.example", true)]
    [InlineData("https://BÜCHER.example/login", "bücher.example", true)]
    [InlineData("https://buecher.example/login", "bücher.example", false)]
    [InlineData("http://127.0.0.1:8080/login", "127.0.0.1", true)]
    [InlineData("http://[::1]:5173/login", "::1", true)]
    [InlineData("http://[::1]:5173/login", "[::1]", true)]
    [InlineData("http://127.0.0.2/login", "127.0.0.1", false)]
    public void ListedNamesAreCompared_InTheirAsciiForm(string address, string listed, bool allowed)
    {
        Assert.Equal(allowed, ReturnAddress.IsHostAllowed(new Uri(address), RequestUri, new[] { listed }));
    }

    /// <summary>
    /// On Unix, <c>//host/path</c> parsed as <see cref="UriKind.RelativeOrAbsolute"/> becomes an
    /// implicit <c>file://</c> URI. It was written as a protocol-relative address, so it takes the
    /// request's scheme and is judged by its host. An explicit <c>file://</c> address is refused.
    /// </summary>
    [Theory]
    [InlineData("//allowed.example.com/login", "https://allowed.example.com/login", true)]
    [InlineData("//outside.example.net/login", "https://outside.example.net/login", false)]
    public void AProtocolRelativeAddress_TakesTheRequestScheme(string written, string expected, bool allowed)
    {
        var candidate = new Uri(written, UriKind.RelativeOrAbsolute);

        var outcome = ReturnAddress.Check(candidate, RequestUri,
            resolved => $"allowed:{resolved.AbsoluteUri}",
            (resolved, why) => $"refused:{resolved.AbsoluteUri}",
            () => "unresolved");

        Assert.Equal($"{(allowed ? "allowed" : "refused")}:{expected}", outcome);
    }

    [Fact]
    public void AnExplicitFileAddress_IsRefused()
    {
        var outcome = ReturnAddress.Check(new Uri("file://allowed.example.com/login"), RequestUri,
            resolved => "allowed",
            (resolved, why) => "refused",
            () => "unresolved");

        Assert.Equal("refused", outcome);
    }

    /// <summary>
    /// <c>///login</c> parses (as an implicit <c>file:</c> URI on Unix) but has no host to take the
    /// request's scheme with. It is refused, not thrown on.
    /// </summary>
    [Fact]
    public void AnAddressWithAnEmptyAuthority_IsRefused()
    {
        var outcome = ReturnAddress.Check(new Uri("///login", UriKind.RelativeOrAbsolute), RequestUri,
            resolved => "allowed",
            (resolved, why) => "refused",
            () => "unresolved");

        Assert.Equal("refused", outcome);
    }

    [Fact]
    public void TheRequestHostIsAllowed_EvenWithNothingListed()
    {
        Assert.True(ReturnAddress.IsHostAllowed(new Uri("https://app.example.com/x"), RequestUri, Array.Empty<string>()));
        Assert.False(ReturnAddress.IsHostAllowed(new Uri("https://allowed.example.com/x"), RequestUri, Array.Empty<string>()));
    }

    [Fact]
    public void TheSettingIsCommaSeparated()
    {
        Assert.Equal(new[] { "a.example.com", "localhost", "b.example.com" },
            ReturnAddress.ParseHosts(" a.example.com, localhost,,b.example.com "));
        Assert.Empty(ReturnAddress.ParseHosts(null));
    }

    [Theory]
    [InlineData("https://app.example.com/home/", "https://app.example.com/home/login")]
    [InlineData("/home/", "https://app.example.com/home/login")]
    [InlineData("home/", "https://app.example.com/auth/home/login")]
    public void ARelativeAddress_ResolvesAgainstTheLandingPage_AndARelativeLandingPageAgainstTheRequest(
        string landingPage, string expected)
    {
        var resolved = ReturnAddress.Resolve(new Uri("login", UriKind.Relative), RequestUri,
            new Uri(landingPage, UriKind.RelativeOrAbsolute),
            uri => uri.AbsoluteUri,
            () => "unresolved");

        Assert.Equal(expected, resolved);
    }

    [Fact]
    public void AProtocolRelativeAddress_ResolvesToItsOwnHost()
    {
        var resolved = ReturnAddress.Resolve(new Uri("//outside.example.net/login", UriKind.Relative), RequestUri,
            new Uri("https://app.example.com/"),
            uri => uri,
            () => null!);

        Assert.Equal(OutsideHost, resolved.Host);
    }

    [Fact]
    public void ARelativeAddressWithoutALandingPage_IsUnresolved()
    {
        Assert.Equal("unresolved", ReturnAddress.Resolve(new Uri("/login", UriKind.Relative), RequestUri, null,
            uri => uri.AbsoluteUri,
            () => "unresolved"));
    }

    #endregion

    #region At create

    [Theory]
    [InlineData("https://app.example.com/login")]
    [InlineData("https://allowed.example.com/login")]
    [InlineData("http://localhost:5173/login")]
    [InlineData("/login")]
    public async Task Create_AcceptsAnAllowedReturnAddress(string location)
    {
        var authorizationId = Guid.NewGuid();

        var response = await CreateAsync(authorizationId, location);

        Assert.True(response.StatusCode == HttpStatusCode.Created,
            $"{(int)response.StatusCode} {response.ReasonPhrase}");
    }

    [Fact]
    public async Task Create_AcceptsAProtocolRelativeAddressOnAnAllowedHost()
    {
        var authorizationId = Guid.NewGuid();

        var response = await CreateAsync(authorizationId, "//allowed.example.com/login");

        Assert.True(response.StatusCode == HttpStatusCode.Created,
            $"{(int)response.StatusCode} {response.ReasonPhrase}");
    }

    [Theory]
    [InlineData("https://outside.example.net/login")]
    [InlineData("//outside.example.net/login")]
    [InlineData("file://allowed.example.com/login")]
    public async Task Create_RefusesAReturnAddressOnAnotherHost_NamingTheSetting(string location)
    {
        var authorizationId = Guid.NewGuid();

        var response = await CreateAsync(authorizationId, location);

        Assert.True(response.StatusCode == HttpStatusCode.BadRequest,
            $"{(int)response.StatusCode} {response.ReasonPhrase}");
        Assert.Contains(SessionServerConfiguration.AllowedReturnHostsKey, response.ReasonPhrase);
        Assert.False(await authorizationId.AsRef<Authorization>().StorageGetAsync(a => true, () => false),
            "The refused authorization was stored.");
    }

    [Fact]
    public async Task Create_RefusesALogoutReturnOnAnotherHost()
    {
        var authorizationId = Guid.NewGuid();

        var response = await RouteAsync("POST", "/api/XAuthorization",
            $$$"""{"id":"{{{authorizationId}}}","method":"{{{TestMethod.id}}}","location_authentication_return":"https://app.example.com/login","location_logout_return":"https://outside.example.net/bye"}""");

        Assert.True(response.StatusCode == HttpStatusCode.BadRequest,
            $"{(int)response.StatusCode} {response.ReasonPhrase}");
        Assert.Contains(SessionServerConfiguration.AllowedReturnHostsKey, response.ReasonPhrase);
        Assert.False(await authorizationId.AsRef<Authorization>().StorageGetAsync(a => true, () => false),
            "The refused authorization was stored.");
    }

    /// <summary>
    /// The stored authorization is what is checked: a second spelling of the return-address key
    /// cannot store an address other than the one that was checked.
    /// </summary>
    [Fact]
    public async Task Create_ChecksTheReturnAddressThatIsStored()
    {
        var authorizationId = Guid.NewGuid();

        var response = await RouteAsync("POST", "/api/XAuthorization",
            $$$"""{"id":"{{{authorizationId}}}","method":"{{{TestMethod.id}}}","location_authentication_return":"https://app.example.com/login","LOCATION_AUTHENTICATION_RETURN":"https://outside.example.net/login"}""");

        var stored = await authorizationId.AsRef<Authorization>().StorageGetAsync(
            a => (Uri?)a.LocationAuthenticationReturn, () => null);
        Assert.True(stored is null || stored.Host != OutsideHost,
            $"{(int)response.StatusCode} {response.ReasonPhrase}: stored {stored}");
    }

    [Theory]
    [InlineData("///login")]
    public async Task Create_RefusesAnAddressWithAnEmptyAuthority(string location)
    {
        var authorizationId = Guid.NewGuid();

        var response = await CreateAsync(authorizationId, location);

        Assert.True(response.StatusCode == HttpStatusCode.BadRequest,
            $"{(int)response.StatusCode} {response.ReasonPhrase}");
        Assert.False(await authorizationId.AsRef<Authorization>().StorageGetAsync(a => true, () => false),
            "The refused authorization was stored.");
    }

    [Fact]
    public async Task Update_RefusesALogoutReturnWithAnEmptyAuthority()
    {
        var authorization = await SeedAsync(new Uri("https://app.example.com/login"));

        var response = await RouteAsync("PATCH", "/api/XAuthorization",
            $$$"""{"id":"{{{authorization.id}}}","location_logout_return":"///login"}""");

        Assert.True(response.StatusCode == HttpStatusCode.BadRequest,
            $"{(int)response.StatusCode} {response.ReasonPhrase}");
        var stored = await authorization.authorizationRef.StorageGetAsync(a => a, () => throw new XunitException("gone"));
        Assert.Null(stored.LocationLogoutReturn);
    }

    [Fact]
    public async Task Update_RefusesALogoutReturnOnAnotherHost()
    {
        var authorization = await SeedAsync(new Uri("https://app.example.com/login"));

        var response = await RouteAsync("PATCH", "/api/XAuthorization",
            $$$"""{"id":"{{{authorization.id}}}","location_logout_return":"https://outside.example.net/bye"}""");

        Assert.True(response.StatusCode == HttpStatusCode.BadRequest,
            $"{(int)response.StatusCode} {response.ReasonPhrase}");
        Assert.Contains(SessionServerConfiguration.AllowedReturnHostsKey, response.ReasonPhrase);
        var stored = await authorization.authorizationRef.StorageGetAsync(a => a, () => throw new XunitException("gone"));
        Assert.Null(stored.LocationLogoutReturn);
    }

    [Fact]
    public async Task Update_AcceptsALogoutReturnOnTheRequestHost()
    {
        var authorization = await SeedAsync(new Uri("https://app.example.com/login"));

        var response = await RouteAsync("PATCH", "/api/XAuthorization",
            $$$"""{"id":"{{{authorization.id}}}","location_logout_return":"https://app.example.com/bye"}""");

        Assert.True(response.StatusCode == HttpStatusCode.NoContent,
            $"{(int)response.StatusCode} {response.ReasonPhrase}");
    }

    #endregion

    #region Before each redirect

    /// <summary>
    /// A row stored before the create-time check (or written by other code) still cannot send the
    /// browser, and its <c>request_id</c>, to another host.
    /// </summary>
    [Fact]
    public async Task Success_DoesNotRedirectToAStoredAddressOnAnotherHost()
    {
        var authorization = await SeedAsync(new Uri("https://outside.example.net/login"));

        var outcome = await SuccessRedirectAsync(authorization, authParams: new Dictionary<string, string>());

        Assert.DoesNotContain(OutsideHost, outcome);
        Assert.StartsWith("invalid:", outcome);
    }

    [Fact]
    public async Task Success_RedirectsToAnAllowedStoredAddress_WithTheRequestId()
    {
        var authorization = await SeedAsync(new Uri("https://allowed.example.com/login"));

        var outcome = await SuccessRedirectAsync(authorization, authParams: new Dictionary<string, string>());

        Assert.StartsWith("redirect:https://allowed.example.com/login", outcome);
        Assert.Contains($"request_id={authorization.id}", outcome);
    }

    [Fact]
    public async Task Success_DoesNotRedirectToARedirectUriOnAnotherHost()
    {
        var authorization = await SeedAsync(null);

        var outcome = await SuccessRedirectAsync(authorization, new Dictionary<string, string>
        {
            [EastFive.Api.Azure.AzureApplication.ParameterRedirectUrl] = "https://outside.example.net/login",
        });

        Assert.DoesNotContain(OutsideHost, outcome);
        Assert.StartsWith("invalid:", outcome);
    }

    [Fact]
    public async Task Success_RedirectsToAnAllowedRedirectUri()
    {
        var authorization = await SeedAsync(null);

        var outcome = await SuccessRedirectAsync(authorization, new Dictionary<string, string>
        {
            [EastFive.Api.Azure.AzureApplication.ParameterRedirectUrl] = "http://localhost:4200/login",
        });

        Assert.StartsWith("redirect:http://localhost:4200/login", outcome);
    }

    /// <summary>
    /// A protocol-relative <c>REDIRECT_URI</c> takes the request's scheme and is judged by its host,
    /// as a stored return address is. A plain relative path still has nothing to resolve against,
    /// and an explicit <c>file:</c> address is still refused.
    /// </summary>
    [Theory]
    [InlineData("//allowed.example.com/login", "redirect:https://allowed.example.com/login")]
    [InlineData("//outside.example.net/login", "invalid:")]
    [InlineData("/login", "invalid:")]
    [InlineData("file://allowed.example.com/login", "invalid:")]
    [InlineData("///login", "invalid:")]
    public async Task Success_JudgesARedirectUriAsItIsWritten(string redirectUri, string expectedStart)
    {
        var authorization = await SeedAsync(null);

        var outcome = await SuccessRedirectAsync(authorization, new Dictionary<string, string>
        {
            [EastFive.Api.Azure.AzureApplication.ParameterRedirectUrl] = redirectUri,
        });

        Assert.StartsWith(expectedStart, outcome);
        Assert.DoesNotContain(OutsideHost, outcome);
    }

    [Fact]
    public void Refusal_DoesNotRedirectToAnAddressOnAnotherHost()
    {
        var authorization = new Authorization
        {
            authorizationRef = Guid.NewGuid().AsRef<Authorization>(),
            LocationAuthenticationReturn = new Uri("https://outside.example.net/login"),
        };

        var outcome = Redirection.RejectionRedirect(authorization, "refused", new RedirectsEveryRefusal(),
                new EastFive.Api.HttpRequest(RequestUri),
            uri => $"redirect:{uri.AbsoluteUri}",
            () => "default");

        Assert.Equal("default", outcome);
    }

    [Fact]
    public void Refusal_RedirectsToAnAllowedAddress()
    {
        var authorization = new Authorization
        {
            authorizationRef = Guid.NewGuid().AsRef<Authorization>(),
            LocationAuthenticationReturn = new Uri("https://allowed.example.com/login"),
        };

        var outcome = Redirection.RejectionRedirect(authorization, "refused", new RedirectsEveryRefusal(),
                new EastFive.Api.HttpRequest(RequestUri),
            uri => $"redirect:{uri.AbsoluteUri}",
            () => "default");

        Assert.Equal("redirect:https://allowed.example.com/login?sign_in=refused", outcome);
    }

    #endregion

    #region Helpers

    internal static async Task<Authorization> SeedAsync(Uri? returnLocation)
    {
        var authorization = new Authorization
        {
            authorizationRef = Guid.NewGuid().AsRef<Authorization>(),
            Method = TestMethod,
            LocationAuthenticationReturn = returnLocation!,
        };
        Assert.True(await authorization.StorageCreateAsync(created => true, onAlreadyExists: () => false));
        return authorization;
    }

    /// <summary>The success redirect for a login method that chooses no redirect of its own.</summary>
    internal static Task<string> SuccessRedirectAsync(Authorization authorization, IDictionary<string, string> authParams)
        => RoutedTestApplication.Shared.GetRedirectUriAsync(Guid.NewGuid(), authParams,
                new Method { authenticationId = TestMethod, name = "RedemptionTestLogin" }, authorization,
                new EastFive.Api.HttpRequest(RequestUri), endpoints: null!, RequestUri,
                new RedemptionTestLogin(),
            (uri, modifier) => $"redirect:{uri.AbsoluteUri}",
            (parameter, why) => $"invalid:{parameter}:{why}",
            () => "invalid-account",
            why => $"failure:{why}");

    private static Task<IHttpResponse> CreateAsync(Guid authorizationId, string location)
        => RouteAsync("POST", "/api/XAuthorization",
            $$$"""{"id":"{{{authorizationId}}}","method":"{{{TestMethod.id}}}","location_authentication_return":"{{{location}}}"}""");

    internal static Task<IHttpResponse> RouteAsync(string verb, string pathAndQuery, string? json = null)
    {
        var uri = new Uri($"https://{RequestHost}" + pathAndQuery);
        var request = new DefaultHttpContext().Request;
        request.Method = verb;
        request.Scheme = uri.Scheme;
        request.Host = new HostString(uri.Host);
        request.Path = uri.AbsolutePath;
        request.QueryString = new QueryString(uri.Query);
        if (json is not null)
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            request.ContentType = "application/json";
            request.ContentLength = bytes.Length;
            request.Body = new MemoryStream(bytes);
        }
        var httpRequest = new CoreHttpRequest(request, razorViewEngine: null!, CancellationToken.None);
        return Middleware.InvokeRequestAsync(httpRequest, RoutedTestApplication.Shared,
            () => throw new XunitException($"No route matched {verb} {pathAndQuery}."));
    }

    /// <summary>Sends every refusal back to the return location with <c>sign_in=refused</c>.</summary>
    internal sealed class RedirectsEveryRefusal : IProvideAccountInformation, IProvideRejectionRedirect
    {
        public TResult DescribeRejection<TResult>(string why, Uri returnLocation, IHttpRequest request,
            Func<Uri, TResult> onRedirect,
            Func<TResult> onKeepDefault) => onRedirect(returnLocation.SetQueryParam("sign_in", "refused"));

        public Task<TResult> FindOrCreateAccountByMethodAndKeyAsync<TResult>(Method authenticationMethod,
                string externalAccountKey, Authorization authorization, IDictionary<string, string> extraParams,
                IProvideLogin loginProvider, IHttpRequest request, Func<IAccount, IAccount> populateAccount,
            Func<Guid, IDictionary<string, string>, TResult> onAccountReady,
            Func<Uri, Guid, IDictionary<string, string>, TResult> onInterceptProcess,
            Func<string, TResult> onReject) => throw new NotSupportedException();

        public Task<TResult> FindAccountByMethodAndKeyAsync<TResult>(Method authenticationMethod,
                string externalAccountKey, Authorization authorization,
            Func<Guid, IDictionary<string, string>, TResult> onAccountFound,
            Func<TResult> onReject) => throw new NotSupportedException();
    }

    #endregion
}

/// <summary>
/// A RELATIVE landing page (<see cref="SessionServerConfiguration.LandingPageKey"/>) with a relative
/// return address: both the success redirect and the refusal redirect resolve the landing page
/// against the request first. Swaps the ambient configuration, so it runs alone.
/// </summary>
[Collection(AmbientConfigurationCollection.Name)]
public class RelativeLandingPageTests
{
    public RelativeLandingPageTests()
    {
        TestConfiguration.Ensure();
    }

    private static T WithLandingPage<T>(string landingPage, Func<T> body)
        => WithLandingPageAsync(landingPage, () => Task.FromResult(body())).GetAwaiter().GetResult();

    private static async Task<T> WithLandingPageAsync<T>(string landingPage, Func<Task<T>> body)
    {
        var original = TestConfiguration.Values!;
        EastFive.Web.Configuration.ConfigurationExtensions.Initialize(new ConfigurationBuilder()
            .AddConfiguration(original)
            .AddInMemoryCollection(new[]
            {
                new KeyValuePair<string, string?>(SessionServerConfiguration.LandingPageKey, landingPage),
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

    [Theory]
    [InlineData("/home/")]
    [InlineData("home/")]
    public async Task Success_ResolvesARelativeLandingPageAgainstTheRequest(string landingPage)
    {
        var authorization = await ReturnAddressTests.SeedAsync(new Uri("login", UriKind.Relative));

        var outcome = await WithLandingPageAsync(landingPage,
            () => ReturnAddressTests.SuccessRedirectAsync(authorization, new Dictionary<string, string>()));

        Assert.StartsWith("redirect:https://app.example.com/", outcome);
        var redirect = new Uri(outcome["redirect:".Length..]);
        Assert.EndsWith("home/login", redirect.AbsolutePath);
        Assert.Equal(authorization.id.ToString(), HttpUtility.ParseQueryString(redirect.Query)["request_id"]);
    }

    [Theory]
    [InlineData("/home/")]
    [InlineData("home/")]
    public void Refusal_ResolvesARelativeLandingPageAgainstTheRequest(string landingPage)
    {
        var authorization = new Authorization
        {
            authorizationRef = Guid.NewGuid().AsRef<Authorization>(),
            LocationAuthenticationReturn = new Uri("login", UriKind.Relative),
        };

        var outcome = WithLandingPage(landingPage,
            () => Redirection.RejectionRedirect(authorization, "refused", new ReturnAddressTests.RedirectsEveryRefusal(),
                    new EastFive.Api.HttpRequest(new Uri("https://app.example.com/auth/TestRedirect")),
                uri => $"redirect:{uri.AbsoluteUri}",
                () => "default"));

        Assert.StartsWith("redirect:https://app.example.com/", outcome);
        Assert.Contains("home/login?sign_in=refused", outcome);
    }
}

/// <summary>
/// A redirection base the browser selects with its <c>e5-redirect-base</c> cookie
/// (<see cref="PreserverRedirectionAttribute"/>) is applied after the return address is checked.
/// The address that is finally redirected to, with its <c>request_id</c>, is checked again, so a
/// configured base on a host that is not allowed cannot carry the sign-in there. Swaps the ambient
/// configuration (the redirection rules are read when the attribute is built), so it runs alone.
/// </summary>
[Collection(AmbientConfigurationCollection.Name)]
public class RedirectBaseReturnAddressTests
{
    private const string Rules =
        "[{\"Key\":\"elsewhere\",\"Value\":\"https://outside.example.net/\"},{\"Key\":\"partner\",\"Value\":\"https://allowed.example.com/\"}]";

    public RedirectBaseReturnAddressTests()
    {
        TestConfiguration.Ensure();
    }

    private static Task<string> WithRulesAsync(Func<Task<string>> body)
        => WithRulesAsync("https://app.example.com/", body);

    private static async Task<string> WithRulesAsync(string landingPage, Func<Task<string>> body)
    {
        var original = TestConfiguration.Values!;
        EastFive.Web.Configuration.ConfigurationExtensions.Initialize(new ConfigurationBuilder()
            .AddConfiguration(original)
            .AddInMemoryCollection(new[]
            {
                new KeyValuePair<string, string?>(SessionServerConfiguration.RedirectionsKey, Rules),
                new KeyValuePair<string, string?>(SessionServerConfiguration.LandingPageKey, landingPage),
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

    private static IHttpRequest CallbackWithCookie(string? redirectBase)
    {
        var request = new DefaultHttpContext().Request;
        request.Method = "GET";
        request.Scheme = "https";
        request.Host = new HostString("app.example.com");
        request.Path = "/auth/TestRedirect";
        if (redirectBase is not null)
            request.Headers.Cookie = $"e5-redirect-base={redirectBase}";
        return new CoreHttpRequest(request, razorViewEngine: null!, CancellationToken.None);
    }

    /// <summary>Through the application's own redirect (<c>AzureApplication.GetRedirectUriAsync</c>) or the shared one.</summary>
    private static Task<string> RedirectAsync(bool viaApplication, Authorization authorization, IHttpRequest request)
    {
        var application = new RedirectBaseTestApplication(TestConfiguration.Values!);
        var method = new Method { authenticationId = RedemptionTestLogin.MethodId.AsRef<Method>(), name = "RedemptionTestLogin" };
        Func<Uri, Func<IHttpResponse, IHttpResponse>, string> onSuccess = (uri, modifier) => $"redirect:{uri.AbsoluteUri}";
        Func<string, string, string> onInvalid = (parameter, why) => $"invalid:{parameter}";
        return viaApplication
            ? application.GetRedirectUriAsync(Guid.NewGuid(), new Dictionary<string, string>(), method, authorization,
                    request, endpoints: null!, request.RequestUri, new RedemptionTestLogin(),
                onSuccess, onInvalid, () => "invalid-account", why => $"failure:{why}")
            : AuthApplicationRedirection.GetRedirectUriAsync(application, Guid.NewGuid(), new Dictionary<string, string>(),
                    method, authorization, request, endpoints: null!, request.RequestUri, new RedemptionTestLogin(),
                onSuccess, onInvalid, () => "invalid-account", why => $"failure:{why}");
    }

    [Theory]
    [InlineData(true, "https://allowed.example.com/login")]
    [InlineData(false, "https://allowed.example.com/login")]
    [InlineData(true, "login")]
    [InlineData(false, "login")]
    public async Task ABaseOnAHostThatIsNotAllowed_IsNotRedirectedTo(bool viaApplication, string returnAddress)
    {
        var authorization = await ReturnAddressTests.SeedAsync(new Uri(returnAddress, UriKind.RelativeOrAbsolute));

        var outcome = await WithRulesAsync(() => RedirectAsync(viaApplication, authorization, CallbackWithCookie("elsewhere")));

        Assert.DoesNotContain("outside.example.net", outcome);
        Assert.StartsWith("invalid:", outcome);
    }

    /// <summary>
    /// With no return address the landing page is used. A base that moves it, and its
    /// <c>request_id</c>, to a host that is not allowed is refused as well.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ABaseOnAHostThatIsNotAllowed_DoesNotMoveTheLandingPage(bool viaApplication)
    {
        var authorization = await ReturnAddressTests.SeedAsync(null);

        var outcome = await WithRulesAsync(() => RedirectAsync(viaApplication, authorization, CallbackWithCookie("elsewhere")));

        Assert.DoesNotContain("outside.example.net", outcome);
        Assert.StartsWith("invalid:", outcome);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ABaseOnAnAllowedHost_MovesTheLandingPage(bool viaApplication)
    {
        var authorization = await ReturnAddressTests.SeedAsync(null);

        var outcome = await WithRulesAsync(() => RedirectAsync(viaApplication, authorization, CallbackWithCookie("partner")));

        Assert.StartsWith("redirect:https://allowed.example.com/", outcome);
        Assert.Contains($"request_id={authorization.id}", outcome);
    }

    /// <summary>
    /// The configured landing page is the application's own choice: it is used on any host while no
    /// resolver moves it.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnUnmovedLandingPage_IsRedirectedTo_OnAnyHost(bool viaApplication)
    {
        var authorization = await ReturnAddressTests.SeedAsync(null);

        var outcome = await WithRulesAsync("https://unlisted.example.org/home",
            () => RedirectAsync(viaApplication, authorization, CallbackWithCookie(null)));

        Assert.StartsWith("redirect:https://unlisted.example.org/home", outcome);
        Assert.Contains($"request_id={authorization.id}", outcome);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ABaseOnAnAllowedHost_IsRedirectedTo(bool viaApplication)
    {
        var authorization = await ReturnAddressTests.SeedAsync(new Uri("https://app.example.com/login"));

        var outcome = await WithRulesAsync(() => RedirectAsync(viaApplication, authorization, CallbackWithCookie("partner")));

        Assert.StartsWith("redirect:https://allowed.example.com/login", outcome);
        Assert.Contains($"request_id={authorization.id}", outcome);
    }
}

/// <summary>An Azure application that declares <see cref="PreserverRedirectionAttribute"/>.</summary>
[PreserverRedirection]
public sealed class RedirectBaseTestApplication : EastFive.Api.Azure.AzureApplication
{
    public RedirectBaseTestApplication(IConfiguration configuration) : base(configuration) { }
}
