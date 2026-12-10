using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Threading.Tasks;

using Microsoft.IdentityModel.Tokens;

using Xunit;
using Xunit.Sdk;

using EastFive.Api;
using EastFive.Azure.Auth;
using EastFive.Azure.Auth.Google;
using EastFive.Azure.Auth.Microsoft;
using EastFive.Azure.Auth.OAuth;

[assembly: EastFive.Azure.Tests.Auth.TrimmingTestLoginProvider]

namespace EastFive.Azure.Tests.Auth;

/// <summary>
/// Who signed in comes from the provider's validated token, never from the callback request.
/// Google and Microsoft merge the request's parameters into the token's claims; a request value for
/// an identity claim (<see cref="IdentityClaims.Keys"/>) is dropped there, and again when
/// <see cref="Method.RedeemTokenAsync"/> adds back what a provider's answer left out.
/// </summary>
public class IdentityClaimMergeTests
{
    private const string ClientId = "client-id";
    private const string KeyId = "test-key";

    private static readonly RSA SigningKey = RSA.Create(2048);

    private static Keys PublishedKeys()
    {
        var parameters = SigningKey.ExportParameters(includePrivateParameters: false);
        return new Keys
        {
            keys = new[]
            {
                new Keys.Key
                {
                    kty = "RSA", kid = KeyId, use = "sig", alg = "RS256",
                    n = Base64UrlEncoder.Encode(parameters.Modulus),
                    e = Base64UrlEncoder.Encode(parameters.Exponent),
                },
            },
        };
    }

    private static string IdToken(string issuer, params (string type, string value)[] claims)
    {
        var credentials = new SigningCredentials(new RsaSecurityKey(SigningKey) { KeyId = KeyId },
            SecurityAlgorithms.RsaSha256);
        var token = new JwtSecurityToken(issuer, ClientId,
            Array.ConvertAll(claims, claim => new System.Security.Claims.Claim(claim.type, claim.value)),
            notBefore: DateTime.UtcNow.AddMinutes(-1), expires: DateTime.UtcNow.AddMinutes(5),
            signingCredentials: credentials);
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private const string GoogleIssuer = "https://accounts.google.com";

    private static GoogleProvider Google() =>
        new(ClientId, "secret",
            new Uri("https://accounts.google.com/o/oauth2/v2/auth"),
            new Uri("https://oauth2.googleapis.com/token"),
            GoogleIssuer, PublishedKeys());

    private const string TenantId = "9188040d-6c67-4c5b-b112-36a304b66dad";

    private static MicrosoftProvider Microsoft() =>
        new(ClientId, "secret",
            new Uri("https://login.microsoftonline.com/common/oauth2/v2.0/authorize"),
            new Uri("https://login.microsoftonline.com/common/oauth2/v2.0/token"),
            "https://login.microsoftonline.com/{tenantid}/v2.0", PublishedKeys());

    private static IDictionary<string, string> ParseGoogle(string idToken, IDictionary<string, string> request) =>
        Google().Parse(idToken, request,
            (subject, state, parameters) => parameters,
            why => throw new XunitException(why));

    private static IDictionary<string, string> ParseMicrosoft(string idToken, IDictionary<string, string> request) =>
        Microsoft().Parse(idToken, request,
            (subject, state, parameters) => parameters,
            why => throw new XunitException(why));

    private static Dictionary<string, string> ForgedRequest() => new()
    {
        ["state"] = Guid.NewGuid().ToString("N"),
        ["sub"] = "forged-subject",
        ["email"] = "forged@example.com",
        ["email_verified"] = "true",
        ["custom"] = "kept",
    };

    [Fact]
    public void Google_TheTokensIdentityClaims_BeatTheRequests()
    {
        var parameters = ParseGoogle(
            IdToken(GoogleIssuer, ("sub", "token-subject"), ("email", "person@example.com"),
                ("email_verified", "false")),
            ForgedRequest());

        Assert.Equal("token-subject", parameters["sub"]);
        Assert.Equal("person@example.com", parameters["email"]);
        Assert.Equal("false", parameters["email_verified"]);
        Assert.Equal("kept", parameters["custom"]);
    }

    [Fact]
    public void Google_AnIdentityClaimTheTokenLacks_IsNotTakenFromTheRequest()
    {
        var request = ForgedRequest();
        request[ClaimTypes.Email] = "forged@example.com";
        request["Email_Verified"] = "true";

        var parameters = ParseGoogle(IdToken(GoogleIssuer, ("sub", "token-subject")), request);

        Assert.Equal("token-subject", parameters["sub"]);
        Assert.DoesNotContain(parameters.Keys, key =>
            key.Equals("email", StringComparison.OrdinalIgnoreCase)
            || key.Equals("email_verified", StringComparison.OrdinalIgnoreCase)
            || key == ClaimTypes.Email);
        Assert.Equal("kept", parameters["custom"]);
        Assert.Equal(request["state"], parameters["state"]);
    }

    [Fact]
    public void Microsoft_TheTokensIdentityClaims_BeatTheRequests_AndOnesItLacksAreDropped()
    {
        var request = ForgedRequest();
        request["tid"] = "forged-tenant";
        request["preferred_username"] = "forged@example.com";

        var parameters = ParseMicrosoft(
            IdToken($"https://login.microsoftonline.com/{TenantId}/v2.0",
                ("sub", "token-subject"), ("tid", TenantId), ("email", "person@example.com")),
            request);

        Assert.Equal("token-subject", parameters["sub"]);
        Assert.Equal(TenantId, parameters["tid"]);
        Assert.Equal("person@example.com", parameters["email"]);
        Assert.False(parameters.ContainsKey("email_verified"));
        Assert.False(parameters.ContainsKey("preferred_username"));
        Assert.Equal("kept", parameters["custom"]);
    }

    [Fact]
    public async Task Redemption_AddsBackWhatTheAnswerLeftOut_ExceptIdentityClaims()
    {
        var method = Method.ByMethodName(TrimmingTestLogin.MethodName, RoutedTestApplication.Shared);
        var request = ForgedRequest();
        request[TrimmingTestLogin.SubjectParameter] = "answered-subject";

        var parameters = await method.RedeemTokenAsync(request, RoutedTestApplication.Shared,
            (subject, authorization, provider, merged) => merged,
            (authorization, extra) => throw new XunitException("Logged out."),
            why => throw new XunitException(why),
            why => throw new XunitException(why));

        Assert.Equal("answered-subject", parameters[TrimmingTestLogin.SubjectParameter]);
        Assert.Equal("kept", parameters["custom"]);
        Assert.Equal(request["state"], parameters["state"]);
        Assert.False(parameters.ContainsKey("sub"));
        Assert.False(parameters.ContainsKey("email"));
        Assert.False(parameters.ContainsKey("email_verified"));
    }
}

[AttributeUsage(AttributeTargets.Assembly)]
public sealed class TrimmingTestLoginProviderAttribute : Attribute, IProvideLoginProvider
{
    public Task<TResult> ProvideLoginProviderAsync<TResult>(
        Func<IProvideLogin, TResult> onLoaded,
        Func<string, TResult> onNotAvailable) =>
        Task.FromResult(onLoaded(new TrimmingTestLogin()));
}

/// <summary>A login method whose answer carries only the subject it was given.</summary>
public sealed class TrimmingTestLogin : IProvideLogin, IProvideLoginUnlisted
{
    public const string MethodName = "TrimmingTestLogin";
    public const string SubjectParameter = "trimmed_subject";

    public Type CallbackController => typeof(TrimmingTestLogin);

    public Guid Id => new("0c4e9a52-7d1b-4f36-a8e5-3b2d6f9c1e70");

    public string Method => MethodName;

    public Uri GetLoginUrl(Guid state, Uri responseControllerLocation, Func<Type, Uri> controllerToLocation) =>
        new($"https://login.example.test/?state={state}");

    public Uri GetLogoutUrl(Guid state, Uri responseControllerLocation, Func<Type, Uri> controllerToLocation) =>
        new($"https://login.example.test/logout?state={state}");

    public Uri GetSignupUrl(Guid state, Uri responseControllerLocation, Func<Type, Uri> controllerToLocation) =>
        new($"https://login.example.test/signup?state={state}");

    public Task<TResult> RedeemTokenAsync<TResult>(IDictionary<string, string> responseParams,
        Func<IDictionary<string, string>, TResult> onSuccess,
        Func<Guid?, IDictionary<string, string>, TResult> onNotAuthenticated,
        Func<string, TResult> onInvalidToken,
        Func<string, TResult> onCouldNotConnect,
        Func<string, TResult> onUnspecifiedConfiguration,
        Func<string, TResult> onFailure) =>
        Task.FromResult(onSuccess(new Dictionary<string, string>
        {
            [SubjectParameter] = responseParams[SubjectParameter],
        }));

    public TResult ParseCredentailParameters<TResult>(IDictionary<string, string> responseParams,
        Func<string, IRefOptional<Authorization>, TResult> onSuccess,
        Func<string, TResult> onFailure) =>
        responseParams.TryGetValue(SubjectParameter, out var subject)
            ? onSuccess(subject, RefOptional<Authorization>.Empty())
            : onFailure("No subject.");
}
