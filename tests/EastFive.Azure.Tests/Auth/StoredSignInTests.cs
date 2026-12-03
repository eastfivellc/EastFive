using System.Security.Claims;

using Xunit;
using Xunit.Sdk;

using EastFive.Api;
using EastFive.Azure.Auth;
using EastFive.Azure.Auth.Google;
using EastFive.Azure.Auth.Microsoft;
using EastFive.Azure.Persistence.AzureStorageTables;

namespace EastFive.Azure.Tests.Auth;

/// <summary>
/// What a sign-in leaves on its <see cref="Authorization"/>: a direct-link sign-in that is refused
/// stays unauthorized, and a Google or Microsoft sign-in keeps the provider's claims (subject, email,
/// names) but not its tokens or authorization code. The stored claims are all a later approval of
/// the account request reads.
/// </summary>
public class StoredSignInTests
{
    private static readonly IHttpRequest Callback =
        new EastFive.Api.HttpRequest(new Uri("https://app.example.com/auth/TestRedirect"));

    private static readonly string[] CredentialKeys = { "access_token", "id_token", "refresh_token", "code" };

    public StoredSignInTests()
    {
        TestConfiguration.Ensure();
    }

    #region Direct-link sign-in

    /// <summary>
    /// A sign-in with no authorization behind it (no <c>state</c>) creates one. No account provider
    /// is declared in this test domain, so the sign-in is refused; the authorization it created
    /// must not say it is authorized.
    /// </summary>
    [Fact]
    public async Task ARefusedDirectLinkSignIn_StaysUnauthorized()
    {
        var authorizationRef = Guid.NewGuid().AsRef<Authorization>();
        var method = new Method
        {
            authenticationId = RedemptionTestLogin.MethodId.AsRef<Method>(),
            name = "RedemptionTestLogin",
        };

        var outcome = await Redirection.AuthenticationAsync(method,
                new Dictionary<string, string> { [RedemptionTestLogin.SubjectParameter] = "direct-" + Guid.NewGuid().ToString("N") },
                RoutedTestApplication.Shared, Callback, endpoints: null!, Callback.RequestUri,
                authorizationRef.Optional(),
            (uri, accountId, modifier) => "redirected",
            () => "not-found",
            why => "could-not-connect",
            why => "refused");

        Assert.Equal("refused", outcome);
        var stored = await authorizationRef.StorageGetAsync(
            authorization => authorization,
            () => throw new XunitException("The direct-link sign-in stored no authorization."));
        Assert.False(stored.authorized, "A refused direct-link sign-in is marked authorized.");
        Assert.Null(stored.accountIdMaybe);
    }

    #endregion

    #region Stored parameters

    /// <summary>
    /// What <see cref="MicrosoftProvider.RedeemTokenAsync"/> hands on after the token exchange: the
    /// callback's form, the token response, and the id token's claims.
    /// </summary>
    private static Dictionary<string, string> RedeemedMicrosoftSignIn(string subject) => new()
    {
        ["code"] = "the-authorization-code",
        ["session_state"] = "a-session-state",
        ["response_uri"] = "https://app.example.com/auth/MicrosoftRedirect",
        ["access_token"] = "an-access-token",
        ["id_token"] = "an-id-token",
        ["refresh_token"] = "",
        ["expires_in"] = "3599",
        ["scope"] = "openid email profile",
        ["token_type"] = "Bearer",
        ["sub"] = subject,
        ["email"] = "colleen@example.com",
        ["given_name"] = "Colleen",
        ["family_name"] = "Tobe-Donohue",
        ["name"] = "Colleen Tobe-Donohue",
    };

    private static MicrosoftProvider Microsoft() =>
        new("client-id", "secret",
            new Uri("https://login.microsoftonline.com/common/oauth2/v2.0/authorize"),
            new Uri("https://login.microsoftonline.com/common/oauth2/v2.0/token"),
            "https://login.microsoftonline.com/{tenantid}/v2.0",
            keys: null!);

    private static GoogleProvider Google() =>
        new("client-id", "secret",
            new Uri("https://accounts.google.com/o/oauth2/v2/auth"),
            new Uri("https://oauth2.googleapis.com/token"),
            "https://accounts.google.com",
            keys: null!);

    /// <summary>
    /// Runs a redeemed sign-in through <see cref="Redirection.ProcessAsync"/>, which stores the
    /// authorization; refused here (no account provider), as one awaiting approval is.
    /// </summary>
    private static async Task<IDictionary<string, string>> StoredParametersAsync(IProvideLogin provider,
        IDictionary<string, string> redeemed)
    {
        var authorization = new Authorization
        {
            authorizationRef = Guid.NewGuid().AsRef<Authorization>(),
            Method = provider.Id.AsRef<Method>(),
        };
        Assert.True(await authorization.StorageCreateAsync(created => true, onAlreadyExists: () => false));

        var method = new Method { authenticationId = provider.Id.AsRef<Method>(), name = provider.Method };
        await authorization.authorizationRef.StorageUpdateAsync(
            (current, saveAsync) => Redirection.ProcessAsync(current, saveAsync,
                    method, redeemed["sub"], redeemed,
                    RoutedTestApplication.Shared, Callback, endpoints: null!, provider, Callback.RequestUri,
                (uri, accountId, modifier) => "redirected",
                why => "refused",
                    RoutedTestApplication.Shared.Telemetry),
            () => "not-found");

        return await authorization.authorizationRef.StorageGetAsync(
            stored => stored.parameters ?? new Dictionary<string, string>(),
            () => throw new XunitException("The authorization is gone."));
    }

    [Fact]
    public async Task AStoredMicrosoftSignIn_HasNoTokens_AndCanStillBeApproved()
    {
        var subject = "ms-" + Guid.NewGuid().ToString("N");
        var provider = Microsoft();

        var stored = await StoredParametersAsync(provider, RedeemedMicrosoftSignIn(subject));

        Assert.Empty(stored.Keys.Intersect(CredentialKeys));
        // Approving the account request parses the stored sign-in (Method.ParseTokenAsync) and
        // populates the account from its claims.
        Assert.Equal(subject, provider.ParseCredentailParameters(stored,
            (userKey, state) => userKey,
            why => $"failed: {why}"));
        Assert.True(provider.TryGetStandardClaimValue(ClaimTypes.Email, stored, out var email));
        Assert.Equal("colleen@example.com", email);
        Assert.True(provider.TryGetStandardClaimValue(ClaimTypes.GivenName, stored, out var given));
        Assert.Equal("Colleen", given);
    }

    [Fact]
    public async Task AStoredGoogleSignIn_HasNoTokens_AndCanStillBeApproved()
    {
        var subject = "google-" + Guid.NewGuid().ToString("N");
        var provider = Google();
        var redeemed = RedeemedMicrosoftSignIn(subject);
        redeemed.Remove("session_state");
        redeemed["response_uri"] = "https://app.example.com/auth/GoogleRedirect";

        var stored = await StoredParametersAsync(provider, redeemed);

        Assert.Empty(stored.Keys.Intersect(CredentialKeys));
        Assert.Equal(subject, provider.ParseCredentailParameters(stored,
            (userKey, state) => userKey,
            why => $"failed: {why}"));
        Assert.True(provider.TryGetStandardClaimValue(ClaimTypes.Email, stored, out var email));
        Assert.Equal("colleen@example.com", email);
    }

    /// <summary>A login method that does not opt in keeps every parameter, as before.</summary>
    [Fact]
    public async Task OtherLoginMethods_StoreTheirParametersUnchanged()
    {
        var subject = "other-" + Guid.NewGuid().ToString("N");
        var redeemed = new Dictionary<string, string>
        {
            [RedemptionTestLogin.SubjectParameter] = subject,
            ["sub"] = subject,
            ["code"] = "kept",
        };

        var stored = await StoredParametersAsync(new RedemptionTestLogin(), redeemed);

        Assert.Equal("kept", stored["code"]);
    }

    #endregion
}
