using HttpStatusCode = System.Net.HttpStatusCode;
using System.Text;
using System.Xml.Linq;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

using Xunit;
using Xunit.Sdk;

using EastFive.Api;
using EastFive.Api.Bindings;
using EastFive.Api.Core;
using EastFive.Api.Framework;
using EastFive.Azure.Auth;
using EastFive.Azure.Persistence.AzureStorageTables;
using EastFive.Linq.Async;

[assembly: EastFive.Azure.Tests.Auth.SamlStandInLoginProvider]

namespace EastFive.Azure.Tests.Auth;

/// <summary>
/// A sign-in is finished only by the identity provider's own callback. <c>XAuthorization</c>
/// requests carrying <c>parameters</c> (with or without a <c>session</c>) match no action, and SAML
/// logout answers 404. Every request runs through the production router and dispatcher
/// (<see cref="Middleware.InvokeRequestAsync"/>) against Azurite.
/// </summary>
public class CallerParametersSignInTests
{
    private static readonly IRef<Method> TestMethod = RedemptionTestLogin.MethodId.AsRef<Method>();

    public CallerParametersSignInTests()
    {
        TestConfiguration.Ensure();
    }

    #region XAuthorization with caller parameters

    /// <summary>A body carrying caller parameters: an authorization, a method, and the "provider's" answer.</summary>
    private static string ParametersBody(Guid authorizationId, string subject) =>
        $$$"""{"id":"{{{authorizationId}}}","method":"{{{TestMethod.id}}}","parameters":{"{{{RedemptionTestLogin.SubjectParameter}}}":"{{{subject}}}","email":"someone@example.com"}}""";

    [Theory]
    [InlineData("PATCH", "session")]
    [InlineData("PATCH", "Session")]
    [InlineData("POST", "session")]
    [InlineData("POST", "Session")]
    [InlineData("POST", null)]
    public async Task CallerParameters_MatchNoAction_AndSignNobodyIn(string verb, string? sessionKey)
    {
        var authorization = await SeedPendingAuthorizationAsync();
        var sessionId = Guid.NewGuid();
        var query = sessionKey is null ? string.Empty : $"?{sessionKey}={sessionId}";

        var response = await RouteAsync(verb, "/api/XAuthorization" + query,
            json: ParametersBody(authorization.id, "caller-" + Guid.NewGuid().ToString("N")));

        Assert.True(response.StatusCode == HttpStatusCode.NotImplemented,
            $"{verb} {query}: {(int)response.StatusCode} {response.ReasonPhrase}");
        await AssertStillPendingAsync(authorization);
        Assert.False(await sessionId.AsRef<Session>().StorageGetAsync(session => true, () => false),
            "A session was written.");
    }

    /// <summary>
    /// The plain create still answers, and a <c>parameters</c> member in its body is not bound:
    /// <see cref="Authorization"/> is a <c>[DataContract]</c> whose <c>parameters</c> field is
    /// <c>[JsonIgnore]</c>, so nothing a caller sends is stored as a provider's answer.
    /// </summary>
    [Fact]
    public async Task ThePlainCreate_StoresNoCallerParameters()
    {
        var authorizationId = Guid.NewGuid();

        var response = await RouteAsync("POST", "/api/XAuthorization",
            json: $$$"""{"id":"{{{authorizationId}}}","method":"{{{TestMethod.id}}}","location_authentication_return":"https://app.example.com/login","parameters":{"{{{RedemptionTestLogin.SubjectParameter}}}":"caller","email":"someone@example.com"}}""");

        Assert.True(response.StatusCode == HttpStatusCode.Created,
            $"{(int)response.StatusCode} {response.ReasonPhrase}");
        var stored = await authorizationId.AsRef<Authorization>().StorageGetAsync(
            authorization => authorization,
            () => throw new XunitException("The plain create stored no authorization."));
        Assert.True(stored.parameters is null || stored.parameters.Count == 0,
            $"Stored parameters: {string.Join(", ", stored.parameters ?? new Dictionary<string, string>())}");
        Assert.False(stored.authorized);
        Assert.Null(stored.accountIdMaybe);
    }

    #endregion

    #region SAML logout

    /// <summary>
    /// Logout stores nothing (no <see cref="Redirection"/> row) and signs nobody in.
    /// <see cref="SamlStandInLogin"/> enables a <c>SAML</c> method here so a sign-in path would be
    /// reachable if the action took one.
    /// </summary>
    [Fact]
    public async Task SamlLogout_Answers404_AndRedeemsNothing()
    {
        var marker = "logout-" + Guid.NewGuid().ToString("N");

        var response = await RouteAsync("GET",
            $"/auth/SAMLRedirect/logout/ACPTool?SAMLResponse={marker}" +
            "&MetadataLocation=https%3A%2F%2Felsewhere.example%2Fmeta");

        Assert.True(response.StatusCode == HttpStatusCode.NotFound,
            $"{(int)response.StatusCode} {response.ReasonPhrase}");
        Assert.Equal("SAML logout is not supported.", response.ReasonPhrase);
        var redirections = await typeof(Redirection).StorageGetAll().ToArrayAsync();
        Assert.DoesNotContain(redirections.OfType<Redirection>(), redirection =>
            redirection.values?.Values.Contains(marker) ?? false);
    }

    [Fact]
    public async Task SamlMetadata_AdvertisesNoSingleLogout()
    {
        var response = await RouteAsync("GET", "/.well-known/saml-metadata?tag=ACPTool");
        Assert.True(response.StatusCode == HttpStatusCode.OK,
            $"{(int)response.StatusCode} {response.ReasonPhrase}");

        var xml = XDocument.Parse(await BodyAsync(response));
        var md = XNamespace.Get("urn:oasis:names:tc:SAML:2.0:metadata");
        Assert.Single(xml.Descendants(md + "AssertionConsumerService"));
        Assert.Empty(xml.Descendants(md + "SingleLogoutService"));
    }

    #endregion

    #region Seeding and assertions

    /// <summary>An authorization as the plain create leaves it: started, not signed in.</summary>
    private static async Task<IRef<Authorization>> SeedPendingAuthorizationAsync()
    {
        var authorization = new Authorization
        {
            authorizationRef = Guid.NewGuid().AsRef<Authorization>(),
            Method = TestMethod,
            LocationAuthenticationReturn = new Uri("https://app.example.com/login"),
        };
        Assert.True(await authorization.StorageCreateAsync(created => true, onAlreadyExists: () => false));
        return authorization.authorizationRef;
    }

    private static async Task AssertStillPendingAsync(IRef<Authorization> authorizationRef)
    {
        var stored = await authorizationRef.StorageGetAsync(
            authorization => authorization,
            () => throw new XunitException("The seeded authorization is gone."));
        Assert.False(stored.authorized, "The authorization was signed in.");
        Assert.Null(stored.accountIdMaybe);
        Assert.True(stored.parameters is null || stored.parameters.Count == 0,
            $"Stored parameters: {string.Join(", ", stored.parameters ?? new Dictionary<string, string>())}");
    }

    #endregion

    #region Requests

    /// <summary>
    /// A genuine ASP.NET Core request (so the framework can instigate <c>IProvideUrl</c>), routed
    /// and dispatched as production does. A request that matches no route at all fails the test:
    /// every shape here must reach the router's candidates.
    /// </summary>
    internal static Task<IHttpResponse> RouteAsync(string verb, string pathAndQuery, string? json = null,
        string? cookie = null, IDictionary<string, string>? headers = null)
    {
        var uri = new Uri("https://app.example.com" + pathAndQuery);
        var request = new DefaultHttpContext().Request;
        request.Method = verb;
        request.Scheme = uri.Scheme;
        request.Host = new HostString(uri.Host);
        request.Path = uri.AbsolutePath;
        request.QueryString = new QueryString(uri.Query);
        if (cookie is not null)
            request.Headers.Cookie = cookie;
        foreach (var (name, value) in headers ?? new Dictionary<string, string>())
            request.Headers[name] = value;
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

    internal static async Task<string> BodyAsync(IHttpResponse response)
    {
        using var stream = new MemoryStream();
        await response.WriteResponseAsync(stream);
        // The writer closes the stream and leads with its encoding's byte-order mark, which the
        // reader drops.
        using var reader = new StreamReader(new MemoryStream(stream.ToArray()), Encoding.UTF8,
            detectEncodingFromByteOrderMarks: true);
        return await reader.ReadToEndAsync();
    }

    #endregion
}

/// <summary>
/// An Azure application whose route table holds EastFive.Azure's controllers, with real response
/// delegates (no branch capture) so status codes are what a caller would see.
/// </summary>
[FrameworkInstigators]
[StandardStringBindings]
[StandardJTokenBindings]
public sealed class RoutedTestApplication : EastFive.Api.Azure.AzureApplication
{
    private static readonly Lazy<RoutedTestApplication> instance = new(() =>
        new RoutedTestApplication(new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
            .AddEnvironmentVariables()
            .Build()));

    /// <summary>
    /// Runs the host's start-up callback, which locates the controllers the route table is built
    /// from and registers the Azure instigators. The builder is unused by it.
    /// </summary>
    public RoutedTestApplication(IConfiguration configuration) : base(configuration)
    {
        ConfigureCallback(new ApplicationBuilder(new ServiceCollection().BuildServiceProvider()),
            env: null!, razorViewEngine: null!);
    }

    public static RoutedTestApplication Shared => instance.Value;
}

/// <summary>Registers <see cref="SamlStandInLogin"/> through the domain attribute scan.</summary>
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class SamlStandInLoginProviderAttribute : Attribute, IProvideLoginProvider
{
    public Task<TResult> ProvideLoginProviderAsync<TResult>(
        Func<IProvideLogin, TResult> onLoaded,
        Func<string, TResult> onNotAvailable) =>
        Task.FromResult(onLoaded(new SamlStandInLogin()));
}

/// <summary>
/// A login method named like the SAML provider (which this test host leaves unconfigured), so
/// the SAML routes find a method. It redeems nothing.
/// </summary>
public sealed class SamlStandInLogin : IProvideLogin, IProvideLoginUnlisted
{
    public Type CallbackController => typeof(SAMLRedirect);

    public Guid Id { get; } = new("c1d0a8e2-6b3f-4f57-9a1e-2d4c8b7e5f60");

    public string Method => EastFive.Azure.Auth.CredentialProviders.SAMLProvider.IntegrationName;

    public Uri GetLoginUrl(Guid state, Uri responseControllerLocation, Func<Type, Uri> controllerToLocation) =>
        new($"https://saml.example.test/?state={state}");

    public Uri GetLogoutUrl(Guid state, Uri responseControllerLocation, Func<Type, Uri> controllerToLocation) =>
        new($"https://saml.example.test/logout?state={state}");

    public Uri GetSignupUrl(Guid state, Uri responseControllerLocation, Func<Type, Uri> controllerToLocation) =>
        new($"https://saml.example.test/signup?state={state}");

    public Task<TResult> RedeemTokenAsync<TResult>(IDictionary<string, string> responseParams,
        Func<IDictionary<string, string>, TResult> onSuccess,
        Func<Guid?, IDictionary<string, string>, TResult> onNotAuthenticated,
        Func<string, TResult> onInvalidToken,
        Func<string, TResult> onCouldNotConnect,
        Func<string, TResult> onUnspecifiedConfiguration,
        Func<string, TResult> onFailure) =>
        Task.FromResult(onInvalidToken("The stand-in redeems nothing."));

    public TResult ParseCredentailParameters<TResult>(IDictionary<string, string> responseParams,
        Func<string, IRefOptional<Authorization>, TResult> onSuccess,
        Func<string, TResult> onFailure) =>
        onFailure("The stand-in redeems nothing.");
}
