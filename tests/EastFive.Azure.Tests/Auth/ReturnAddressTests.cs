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

    [Theory]
    [InlineData("https://outside.example.net/login")]
    [InlineData("//outside.example.net/login")]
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
