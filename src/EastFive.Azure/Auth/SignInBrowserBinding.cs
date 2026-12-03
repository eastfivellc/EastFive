using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

using Microsoft.Net.Http.Headers;

using EastFive.Api;
using EastFive.Configuration;

namespace EastFive.Azure.Auth
{
    /// <summary>
    /// Ties a sign-in to the browser that started it.
    ///
    /// Whoever starts a sign-in chooses its authorization id, which is both the provider's
    /// <c>state</c> and what a session redeems. Without this, an attacker could start a sign-in, send
    /// someone the real provider link, and redeem the id once that person signs in. So starting a
    /// sign-in in a browser (<c>POST /api/XAuthorization</c>, <c>GET /oauth/authorize/login</c>)
    /// sets a cookie holding a random secret, named for the authorization so two tabs each keep
    /// their own, and stores only the secret's hash on the <see cref="Authorization"/>. The
    /// provider's callback (<see cref="Redirection.ProcessRequestAsync"/>) for a method that binds
    /// (<see cref="IBindSignInToBrowser"/>) must present it.
    ///
    /// Rollout: while <see cref="SessionServerConfiguration.EnforceSignInBrowserKey"/> is off, a
    /// callback that would be refused is logged and completed; once on, it is refused with
    /// <see cref="RefusedReason"/> and the authorization is left untouched.
    /// </summary>
    public static class SignInBrowserBinding
    {
        /// <summary>
        /// <c>__Host-</c>: the browser keeps such a cookie only when it is set by the host itself,
        /// Secure, with <c>Path=/</c> and no <c>Domain</c>, so a sibling subdomain cannot plant one.
        /// </summary>
        public const string CookiePrefix = "__Host-e5-signin-";

        /// <summary>The <c>why</c> of a refused callback, which a rejection redirect can name.</summary>
        public const string RefusedReason = "sign-in-other-browser";

        /// <summary>How long a started sign-in can wait for the person at the provider.</summary>
        public static readonly TimeSpan CookieLifetime = TimeSpan.FromHours(1);

        public const string TelemetryEventName = "SignInBrowserBinding.NotFromStartingBrowser";

        public enum Outcome
        {
            /// <summary>The method does not bind this sign-in.</summary>
            NotRequired,
            /// <summary>The browser presented this sign-in's cookie.</summary>
            Matched,
            /// <summary>No browser start bound this sign-in, but its method requires one.</summary>
            Unbound,
            /// <summary>The browser has no cookie for this sign-in.</summary>
            Missing,
            /// <summary>The browser's cookie for this sign-in holds another secret.</summary>
            Mismatched,
        }

        public static string CookieName(Guid authorizationId) => CookiePrefix + authorizationId.ToString("N");

        /// <summary>
        /// Whether a sign-in whose id the CALLER chose (<c>POST /api/XAuthorization</c>) was started
        /// by a page on this host. A cross-site page could otherwise make a victim's browser start a
        /// sign-in with an id the attacker knows and plant its cookie there, so such a start is not
        /// bound (its callback is then refused as <see cref="Outcome.Unbound"/> once enforced).
        /// <c>Sec-Fetch-Site</c> decides when the browser sends it (<c>same-origin</c>, or <c>none</c>
        /// for one the person started themselves); otherwise an <c>Origin</c> on another host refuses;
        /// with neither, the caller is not a browser acting for someone else. A sign-in whose id the
        /// server chooses is bound regardless: no one else knows the id.
        /// </summary>
        public static bool StartedOnThisHost(IHttpRequest request)
        {
            var fetchSite = request.GetHeaders("Sec-Fetch-Site")?.FirstOrDefault();
            if (!string.IsNullOrEmpty(fetchSite))
                return fetchSite.Equals("same-origin", StringComparison.OrdinalIgnoreCase)
                    || fetchSite.Equals("none", StringComparison.OrdinalIgnoreCase);
            var origin = request.GetHeaders("Origin")?.FirstOrDefault();
            if (string.IsNullOrEmpty(origin))
                return true;
            return Uri.TryCreate(origin, UriKind.Absolute, out var originUri)
                && originUri.Host.Equals(request.RequestUri.Host, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Binds <paramref name="authorization"/> to a new secret, returned for <see cref="SetCookie"/>.</summary>
        public static string Bind(ref Authorization authorization)
        {
            var secret = Base64Url(RandomNumberGenerator.GetBytes(32));
            authorization.browserBinding = Hash(secret);
            return secret;
        }

        /// <summary>
        /// Sets the cookie for a sign-in on <paramref name="response"/>. <c>SameSite=None</c> because
        /// Microsoft returns by a cross-site form POST, which carries no Lax cookie; <c>HttpOnly</c> and
        /// <c>Secure</c> so no script and no plain-http request sees it.
        /// </summary>
        public static IHttpResponse SetCookie(this IHttpResponse response, Guid authorizationId, string secret)
        {
            var cookie = $"{CookieName(authorizationId)}={secret}; Max-Age={(int)CookieLifetime.TotalSeconds}; " +
                "Path=/; Secure; HttpOnly; SameSite=None";
            response.Headers["Set-Cookie"] = response.Headers.TryGetValue("Set-Cookie", out var existing)
                ? existing.Append(cookie).ToArray()
                : new[] { cookie };
            return response;
        }

        /// <summary>Whether <paramref name="request"/>, a provider's callback, comes from the browser that started <paramref name="authorization"/>.</summary>
        public static Outcome Check(Authorization authorization, IProvideLogin loginProvider, IHttpRequest request)
        {
            if (loginProvider is not IBindSignInToBrowser binding || !binding.RequiresBrowser(authorization))
                return Outcome.NotRequired;
            return CheckBound(authorization, request);
        }

        /// <summary>
        /// Whether <paramref name="request"/> comes from the browser bound to <paramref name="authorization"/>,
        /// for a step that always requires it (the password form, before it saves an identity).
        /// </summary>
        public static Outcome CheckBound(Authorization authorization, IHttpRequest request)
        {
            if (string.IsNullOrEmpty(authorization.browserBinding))
                return Outcome.Unbound;
            if (!TryReadCookie(request, CookieName(authorization.id), out var secret))
                return Outcome.Missing;
            return Matches(secret, authorization.browserBinding) ? Outcome.Matched : Outcome.Mismatched;
        }

        public static bool Refuses(Outcome outcome) =>
            outcome is Outcome.Unbound or Outcome.Missing or Outcome.Mismatched;

        /// <summary>
        /// Logs an outcome that refuses (telemetry <see cref="TelemetryEventName"/>) and answers whether
        /// to act on it: only once <see cref="Enforced"/>. False for an outcome that does not refuse.
        /// </summary>
        public static bool Report(Outcome outcome, string methodName)
        {
            if (!Refuses(outcome))
                return false;
            var enforced = Enforced();
            EastFive.Azure.Monitoring.TelemetryExtensions.LoadTelemetryClient().TrackEvent(TelemetryEventName,
                new Dictionary<string, string>
                {
                    ["outcome"] = outcome.ToString(),
                    ["method"] = methodName,
                    ["enforced"] = enforced.ToString(),
                });
            return enforced;
        }

        public static bool Enforced() =>
            Configured.Get<SessionServerConfiguration, bool>(config => config.EnforceSignInBrowser, _ => false);

        private static bool TryReadCookie(IHttpRequest request, string name, out string value)
        {
            // Read from the header, not IHttpRequest.ReadCookie, which not every request type implements.
            var headers = request.GetHeaders(HeaderNames.Cookie)?.ToList() ?? new List<string>();
            if (CookieHeaderValue.TryParseList(headers, out var cookies))
            {
                var match = cookies.FirstOrDefault(cookie => cookie.Name.Equals(name, StringComparison.Ordinal));
                if (match is not null && match.Value.HasValue)
                {
                    value = match.Value.Value;
                    return true;
                }
            }
            value = default;
            return false;
        }

        private static string Hash(string secret) =>
            Base64Url(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

        private static bool Matches(string secret, string storedHash) =>
            CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(Hash(secret)),
                Encoding.ASCII.GetBytes(storedHash));

        private static string Base64Url(byte[] bytes) =>
            Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
