using System.Security.Cryptography;
using System.Text;

using Xunit;

using EastFive.Api.Tests.Harness;
using EastFive.Azure.OAuth;
using EastFive.Azure.OAuth.Server;
using EastFive.Azure.Persistence.AzureStorageTables;

namespace EastFive.Azure.Tests.OAuth;

/// <summary>
/// Authorization codes, consent requests and refresh tokens are single use. When several
/// requests present the same one at once, exactly one may proceed: the decision comes from
/// the storage write that was saved, not from the read each request started with.
/// Storage is Azurite.
/// </summary>
public class SingleUseGrantConcurrencyTests : TestSession
{
    private const int Rounds = 10;
    private const int Concurrent = 8;
    private const string AlreadyUsedCode = "The authorization code has already been used.";

    public SingleUseGrantConcurrencyTests()
    {
        TestConfiguration.Ensure();
    }

    /// <summary>
    /// Every exchange but one must stop at the single-use check. The one that passes it goes
    /// on to the remaining checks (here it ends at the sign-in lookup, since the seeded code
    /// carries no sign-in); what matters is that only one gets that far.
    /// </summary>
    [Fact]
    public async Task ConcurrentExchangesOfOneCode_OnlyOnePassesTheSingleUseCheck()
    {
        var seeded = await OAuthFixtures.SeedConfidentialClientAsync(
            grantTypes: ClientCredential.GrantTypeValues.AuthorizationCode);

        for (var round = 0; round < Rounds; round++)
        {
            var (code, verifier) = await SeedCodeAsync(seeded.Client.clientId);

            var outcomes = await Task.WhenAll(Enumerable.Range(0, Concurrent).Select(_ => Task.Run(() =>
                ExchangeAsync(seeded, code, verifier))));

            var passed = outcomes.Count(description => description != AlreadyUsedCode);
            Assert.Equal(1, passed);
        }
    }

    [Fact]
    public async Task ConcurrentApprovalsOfOneRequest_IssueOneCode()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var (requestRef, approvalKey) = await SeedConsentPendingRequestAsync();

            var redirects = await Task.WhenAll(Enumerable.Range(0, Concurrent).Select(_ => Task.Run(() =>
                ApproveAsync(requestRef, approvalKey))));

            var codesIssued = redirects.Count(location => location is not null
                && location.Query.Contains("code=", StringComparison.Ordinal));
            Assert.Equal(1, codesIssued);
        }
    }

    [Fact]
    public async Task ConcurrentRotationsOfOneRefreshToken_OnlyOneRotates()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var original = await SeedRefreshTokenAsync();
            var replacements = Enumerable.Range(0, Concurrent)
                .Select(_ => Guid.NewGuid().AsRef<OAuthRefreshTokenRecord>())
                .ToArray();

            var rotated = await Task.WhenAll(replacements.Select(replacement => Task.Run(() =>
                OAuthToken.RotateRefreshTokenAsync(original, replacement))));

            Assert.Equal(1, rotated.Count(r => r));

            var winner = replacements[Array.IndexOf(rotated, true)];
            var stored = await original.StorageGetAsync(record => record, () => throw new Exception("missing"));
            Assert.True(stored.revoked);
            Assert.Equal(winner.id, stored.replacedBy.id);
        }
    }

    /// <summary>
    /// Each caller stores its own replacement token and rotates the same old one. The callers
    /// that lose must not be left holding a usable replacement.
    /// </summary>
    [Fact]
    public async Task ConcurrentReplacementsOfOneRefreshToken_OnlyTheWinnersReplacementStaysUsable()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var original = await SeedRefreshTokenAsync();
            var replacements = Enumerable.Range(0, Concurrent)
                .Select(_ => NewRefreshToken())
                .ToArray();

            var outcomes = await Task.WhenAll(replacements.Select(replacement => Task.Run(() =>
                OAuthToken.StoreReplacementRefreshTokenAsync(replacement, original.Optional()))));

            Assert.Equal(1, outcomes.Count(o => o == OAuthToken.RefreshTokenReplacement.Issued));
            Assert.Equal(Concurrent - 1, outcomes.Count(o => o == OAuthToken.RefreshTokenReplacement.AlreadyRotated));

            var winner = replacements[Array.IndexOf(outcomes, OAuthToken.RefreshTokenReplacement.Issued)];
            var stored = await original.StorageGetAsync(record => record, () => throw new Exception("missing"));
            Assert.True(stored.revoked);
            Assert.Equal(winner.@ref.id, stored.replacedBy.id);

            for (var i = 0; i < Concurrent; i++)
            {
                var replacement = await replacements[i].@ref.StorageGetAsync(
                    record => record, () => throw new Exception("replacement missing"));
                var isWinner = outcomes[i] == OAuthToken.RefreshTokenReplacement.Issued;
                Assert.Equal(!isWinner, replacement.revoked);
            }
        }
    }

    [Fact]
    public async Task RotatingARevokedRefreshToken_DoesNotRotate()
    {
        var original = await SeedRefreshTokenAsync(revoked: true);

        Assert.False(await OAuthToken.RotateRefreshTokenAsync(
            original, Guid.NewGuid().AsRef<OAuthRefreshTokenRecord>()));
    }

    #region Seeding and drivers

    private static async Task<(string code, string verifier)> SeedCodeAsync(string clientId)
    {
        var code = OAuthServer.GenerateSecret();
        var verifier = OAuthServer.GenerateSecret() + OAuthServer.GenerateSecret();
        var challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var record = new OAuthAuthorizationCode
        {
            @ref = OAuthServer.ComputeLookupGuid(code).AsRef<OAuthAuthorizationCode>(),
            codeHash = OAuthServer.ComputeSecretHash(code),
            clientId = clientId,
            redirectUri = "https://client.example.com/callback",
            codeChallenge = challenge,
            accountId = Guid.NewGuid(),
            expiresOn = DateTime.UtcNow.AddMinutes(5),
            consumed = false,
        };
        Assert.True(await record.StorageCreateAsync(created => true, onAlreadyExists: () => false));
        return (code, verifier);
    }

    private async Task<string?> ExchangeAsync(OAuthFixtures.SeededClient seeded, string code, string verifier)
    {
        var method = typeof(OAuthToken).GetMethod(nameof(OAuthToken.TokenAsync))!;
        var request = OAuthRequests.FormPost(OAuthRequests.TokenPath,
            new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["code_verifier"] = verifier,
            },
            basic: (seeded.Client.clientId, seeded.Secret));
        var capture = await DispatchRawAsync(method, request);
        if (capture.TryGet("onError", out var errorArgs))
            return ((OAuthTokenError?)errorArgs[0])?.ErrorDescription;
        return null;
    }

    private static async Task<(IRef<OAuthAuthorizeRequest> requestRef, string approvalKey)> SeedConsentPendingRequestAsync()
    {
        var approvalKey = OAuthServer.GenerateSecret();
        var requestRef = Guid.NewGuid().AsRef<OAuthAuthorizeRequest>();
        var authorizeRequest = new OAuthAuthorizeRequest
        {
            @ref = requestRef,
            clientId = "client-" + Guid.NewGuid().ToString("N"),
            redirectUri = "https://client.example.com/callback",
            state = "s",
            codeChallenge = "challenge",
            codeChallengeMethod = OAuthServer.CodeChallengeMethodS256,
            accountId = Guid.NewGuid(),
            approvalKey = OAuthServer.ComputeSecretHash(approvalKey),
            status = OAuthAuthorizeRequest.StatusConsentPending,
            createdOn = DateTime.UtcNow,
        };
        Assert.True(await authorizeRequest.StorageCreateAsync(created => true, onAlreadyExists: () => false));
        return (requestRef, approvalKey);
    }

    private async Task<Uri?> ApproveAsync(IRef<OAuthAuthorizeRequest> requestRef, string approvalKey)
    {
        var method = typeof(OAuthAuthorize).GetMethod(nameof(OAuthAuthorize.ApproveAsync))!;
        var request = OAuthRequests.FormPost("/oauth/authorize/approve",
            new Dictionary<string, string>
            {
                [OAuthAuthorize.OAuthRequestParameterName] = requestRef.id.ToString(),
                ["approval_key"] = approvalKey,
                ["decision"] = "approve",
            });
        var capture = await DispatchRawAsync(method, request);
        if (capture.TryGet("onRedirect", out var args))
            return (Uri?)args[0];
        return null;
    }

    private static async Task<IRef<OAuthRefreshTokenRecord>> SeedRefreshTokenAsync(bool revoked = false)
    {
        var record = NewRefreshToken(revoked);
        Assert.True(await record.StorageCreateAsync(created => true, onAlreadyExists: () => false));
        return record.@ref;
    }

    private static OAuthRefreshTokenRecord NewRefreshToken(bool revoked = false)
    {
        var token = OAuthServer.GenerateSecret();
        return new OAuthRefreshTokenRecord
        {
            @ref = OAuthServer.ComputeLookupGuid(token).AsRef<OAuthRefreshTokenRecord>(),
            tokenHash = OAuthServer.ComputeSecretHash(token),
            clientId = "client-" + Guid.NewGuid().ToString("N"),
            accountId = Guid.NewGuid(),
            familyId = Guid.NewGuid(),
            sessionId = Guid.NewGuid(),
            expiresOn = DateTime.UtcNow.AddDays(1),
            revoked = revoked,
        };
    }

    #endregion
}
