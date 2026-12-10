#nullable enable
using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Security.Claims;

using EastFive.Extensions;
using EastFive.Linq;
using EastFive.Collections.Generic;

namespace EastFive.Azure.Auth
{
    /// <summary>
    /// The claims that say who signed in. Only a provider's validated token may supply them: a value
    /// for one of these keys that arrived on the sign-in callback's request is dropped, never merged
    /// into the parameters an account is found or linked by.
    /// </summary>
    public static class IdentityClaims
    {
        private static readonly string[] OpenIdConnectKeys =
        {
            "sub", "oid", "tid", "iss",
            "email", "email_verified",
            "preferred_username", "upn", "unique_name",
            "name", "given_name", "family_name", "middle_name", "nickname",
            "hd",
        };

        /// <summary>
        /// The OpenID Connect identity claims, and the claim types a token handler maps them to
        /// (<see cref="ClaimTypes.Email"/> and the like), which claim lookups read first.
        /// </summary>
        public static readonly IReadOnlyCollection<string> Keys = OpenIdConnectKeys
            .Concat(OpenIdConnectKeys
                .Where(JwtSecurityTokenHandler.DefaultInboundClaimTypeMap.ContainsKey)
                .Select(key => JwtSecurityTokenHandler.DefaultInboundClaimTypeMap[key]))
            .Concat(new[]
            {
                ClaimTypes.NameIdentifier, ClaimTypes.Email, ClaimTypes.Name,
                ClaimTypes.GivenName, ClaimTypes.Surname, ClaimTypes.Upn,
            })
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        private static readonly HashSet<string> KeySet = new(Keys, StringComparer.OrdinalIgnoreCase);

        /// <summary>Whether <paramref name="key"/> names an identity claim, in any letter case.</summary>
        public static bool IsIdentityClaim(string key) => key is not null && KeySet.Contains(key);

        /// <summary><paramref name="parameters"/> without any <see cref="Keys"/>. Pure.</summary>
        public static IEnumerable<KeyValuePair<string, string>> WithoutIdentityClaims(
                this IEnumerable<KeyValuePair<string, string>>? parameters)
            => (parameters ?? Enumerable.Empty<KeyValuePair<string, string>>())
                .Where(parameter => !IsIdentityClaim(parameter.Key));

        /// <summary>
        /// A validated token's claims, then the request's own parameters without any identity
        /// claim. A key the token carries keeps the token's value.
        /// </summary>
        public static IDictionary<string, string> TokenClaimsFirst(
                IEnumerable<System.Security.Claims.Claim> principalClaims,
                IEnumerable<System.Security.Claims.Claim> tokenClaims,
                IDictionary<string, string>? requestParameters)
            => principalClaims
                .Concat(tokenClaims)
                .Select(claim => claim.Type.PairWithValue(claim.Value))
                .Concat(requestParameters.WithoutIdentityClaims())
                .Distinct(parameter => parameter.Key)
                .ToDictionary();
    }
}
