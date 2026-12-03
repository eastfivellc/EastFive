#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace EastFive.Azure.Auth
{
    /// <summary>
    /// A login provider whose redemption parameters carry credentials (tokens, an authorization
    /// code) that should not be kept on the <see cref="Authorization"/>. The full parameters still
    /// reach the account provider and any redirection provider during the sign-in; only what
    /// <see cref="SelectStoredParameters"/> returns is stored.
    /// </summary>
    public interface IProvideStoredParameters
    {
        /// <summary>
        /// The parameters to store on the authorization. They must still satisfy this provider's
        /// <see cref="IProvideAuthorization.ParseCredentailParameters"/> (a later approval or link
        /// re-reads them for the subject) and claim lookups.
        /// </summary>
        IDictionary<string, string> SelectStoredParameters(IDictionary<string, string> redemptionParameters);
    }

    /// <summary>What a sign-in stores on its <see cref="Authorization"/>.</summary>
    public static class StoredParameters
    {
        /// <summary>
        /// The OAuth 2.0 / OpenID Connect values that are credentials rather than claims: the
        /// tokens from the token exchange and the authorization code they were exchanged for.
        /// </summary>
        public static readonly IReadOnlyCollection<string> OAuthCredentialKeys = new[]
        {
            OAuth.TokenResponse.tokenParamAccessToken,
            OAuth.TokenResponse.tokenParamIdToken,
            OAuth.TokenResponse.tokenParamRefreshToken,
            "code",
        };

        /// <summary><paramref name="parameters"/> without <see cref="OAuthCredentialKeys"/>. Pure.</summary>
        public static IDictionary<string, string> WithoutOAuthCredentials(this IDictionary<string, string> parameters)
            => (parameters ?? new Dictionary<string, string>())
                .Where(parameter => !OAuthCredentialKeys.Contains(parameter.Key, StringComparer.OrdinalIgnoreCase))
                .ToDictionary(parameter => parameter.Key, parameter => parameter.Value);

        /// <summary>
        /// What to store for a sign-in through <paramref name="loginProvider"/>: its selection when it
        /// implements <see cref="IProvideStoredParameters"/>, otherwise every parameter.
        /// </summary>
        public static IDictionary<string, string> ToStore(object loginProvider, IDictionary<string, string> parameters)
            => loginProvider is IProvideStoredParameters selecting && parameters is not null
                ? selecting.SelectStoredParameters(parameters)
                : parameters!;
    }
}
