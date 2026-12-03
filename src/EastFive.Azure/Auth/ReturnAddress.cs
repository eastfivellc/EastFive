#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;

using EastFive.Api;

namespace EastFive.Azure.Auth
{
    /// <summary>
    /// Where a sign-in may send the browser back to. A return address a caller supplies (an
    /// authorization's <see cref="Authorization.LocationAuthenticationReturn"/>, a
    /// <c>REDIRECT_URI</c>, a logout return) is resolved to an absolute address and allowed only
    /// when its host is the host the request came in on, or is listed in
    /// <see cref="SessionServerConfiguration.AllowedReturnHostsKey"/>.
    ///
    /// <list type="bullet">
    /// <item>An absolute address is used as given.</item>
    /// <item>A relative address is resolved against the configured landing page
    /// (<see cref="SessionServerConfiguration.LandingPageKey"/>); a relative landing page is first
    /// resolved against the request's URI. With no landing page a relative address is unresolved,
    /// and the caller decides what that means.</item>
    /// <item>Only <c>http</c> and <c>https</c> addresses are allowed.</item>
    /// <item>A listed host matches on its name alone, on any port; so does the request's own host. A
    /// <c>localhost</c> entry therefore allows every local port. Names are compared in their ASCII
    /// (IDNA) form, case-insensitively, so <c>bücher.example</c> and <c>xn--bcher-kva.example</c> are
    /// one host; IP literals are compared as addresses.</item>
    /// <item>A protocol-relative address (<c>//host/path</c>) takes the request's scheme and is judged
    /// by its host.</item>
    /// </list>
    ///
    /// The pure members (<see cref="Resolve"/>, <see cref="IsHostAllowed"/>,
    /// <see cref="ParseHosts"/>) take everything as arguments; <see cref="Check{TResult}(Uri, Uri, Func{Uri, TResult}, Func{Uri, string, TResult}, Func{TResult})"/>
    /// reads the configuration.
    /// </summary>
    public static class ReturnAddress
    {
        /// <summary>The configuration key that lists the allowed return hosts.</summary>
        public const string AllowedReturnHostsKey = SessionServerConfiguration.AllowedReturnHostsKey;

        /// <summary>
        /// Resolves <paramref name="candidate"/> to an absolute address. Pure.
        /// </summary>
        /// <param name="candidate">The return address as supplied: absolute or relative.</param>
        /// <param name="requestUri">The URI of the request being answered (absolute).</param>
        /// <param name="landingPage">The configured landing page, absolute or relative; null when none is configured.</param>
        /// <param name="onResolved">The absolute address.</param>
        /// <param name="onUnresolved">The address is relative and there is no landing page, or there
        /// is no address. An address that cannot be read as written (see the overload that takes
        /// <c>onInvalid</c>) is unresolved here too.</param>
        public static TResult Resolve<TResult>(Uri? candidate, Uri requestUri, Uri? landingPage,
            Func<Uri, TResult> onResolved,
            Func<TResult> onUnresolved)
            => Resolve(candidate, requestUri, landingPage, onResolved, onUnresolved,
                why => onUnresolved());

        /// <summary>
        /// Resolves <paramref name="candidate"/> to an absolute address. Pure. As
        /// <see cref="Resolve{TResult}(Uri, Uri, Uri, Func{Uri, TResult}, Func{TResult})"/>, except that
        /// an address that cannot be read as written is <paramref name="onInvalid"/>: for example
        /// <c>///login</c>, a protocol-relative address with no host.
        /// </summary>
        /// <param name="onInvalid">The address cannot be read as written; the reason, which does not repeat the address.</param>
        public static TResult Resolve<TResult>(Uri? candidate, Uri requestUri, Uri? landingPage,
            Func<Uri, TResult> onResolved,
            Func<TResult> onUnresolved,
            Func<string, TResult> onInvalid)
        {
            if (candidate is null)
                return onUnresolved();
            if (!TryAsReference(candidate, requestUri, out var reference))
                return onInvalid(InvalidReason);
            if (reference.IsAbsoluteUri)
                return onResolved(reference);
            if (landingPage is null)
                return onUnresolved();
            var landingAbsolute = ResolveLandingPage(landingPage, requestUri);
            return Uri.TryCreate(landingAbsolute, reference, out var resolved)
                ? onResolved(resolved)
                : onInvalid(InvalidReason);
        }

        /// <summary>
        /// The configured landing page as an absolute address: a relative landing page is resolved
        /// against <paramref name="requestUri"/>. Pure.
        /// </summary>
        public static Uri ResolveLandingPage(Uri landingPage, Uri requestUri)
        {
            var reference = TryAsReference(landingPage, requestUri, out var written) ? written : landingPage;
            return reference.IsAbsoluteUri ? reference : new Uri(requestUri, reference);
        }

        /// <summary>
        /// True when <paramref name="address"/> is an absolute <c>http</c>/<c>https</c> address whose
        /// host is <paramref name="requestUri"/>'s host or one of <paramref name="allowedHosts"/>
        /// (by name, any port; see <see cref="NormalizeHost"/>). Pure.
        /// </summary>
        public static bool IsHostAllowed(Uri address, Uri requestUri, IEnumerable<string> allowedHosts)
        {
            if (address is null || !address.IsAbsoluteUri)
                return false;
            if (!(address.Scheme == Uri.UriSchemeHttps || address.Scheme == Uri.UriSchemeHttp))
                return false;
            var host = NormalizeHost(address.IdnHost);
            if (host is null)
                return false;
            if (requestUri is not null && requestUri.IsAbsoluteUri
                    && string.Equals(host, NormalizeHost(requestUri.IdnHost), StringComparison.Ordinal))
                return true;
            return (allowedHosts ?? Enumerable.Empty<string>())
                .Select(NormalizeHost)
                .Any(allowed => string.Equals(host, allowed, StringComparison.Ordinal));
        }

        private static readonly IdnMapping Idna = new();

        /// <summary>
        /// A host in the form hosts are compared in. Pure. An IP literal (bracketed or not) is its
        /// address's canonical text; a name is its ASCII (IDNA) form, lowercased, without a trailing
        /// dot. A name IDNA rejects is compared lowercased as written. Null for an empty host.
        /// </summary>
        public static string? NormalizeHost(string? host)
        {
            if (string.IsNullOrWhiteSpace(host))
                return null;
            var trimmed = host.Trim();
            var bare = trimmed.StartsWith("[", StringComparison.Ordinal) && trimmed.EndsWith("]", StringComparison.Ordinal)
                ? trimmed[1..^1]
                : trimmed;
            if (IPAddress.TryParse(bare, out var address))
                return address.ToString();
            var name = trimmed.TrimEnd('.');
            try
            {
                return Idna.GetAscii(name).ToLowerInvariant();
            }
            catch (ArgumentException)
            {
                return name.ToLowerInvariant();
            }
        }

        /// <summary>
        /// The host names in a comma-separated setting: trimmed, empty entries dropped. Pure.
        /// </summary>
        public static string[] ParseHosts(string? setting)
            => (setting ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToArray();

        /// <summary>The configured allowed return hosts (empty when the setting is absent).</summary>
        public static string[] ConfiguredHosts()
            => ParseHosts(EastFive.Configuration.Configured.Get<SessionServerConfiguration, string?>(
                config => config.AllowedReturnHosts,
                issue => null));

        /// <summary>The configured landing page, or null when none is configured.</summary>
        public static Uri? ConfiguredLandingPage()
            => SessionServerConfiguration.WithLandingPage(
                landingPage => (Uri?)landingPage,
                why => null);

        /// <summary>
        /// Resolves <paramref name="candidate"/> against the configured landing page and checks its
        /// host against the request's host and the configured allowed hosts.
        /// </summary>
        /// <param name="candidate">The return address as supplied: absolute or relative.</param>
        /// <param name="requestUri">The URI of the request being answered (absolute).</param>
        /// <param name="onAllowed">The resolved absolute address, which may be redirected to.</param>
        /// <param name="onNotAllowed">The resolved address and a reason naming the setting. An
        /// address that cannot be read as written is not allowed either: it is passed as supplied,
        /// with a reason saying so.</param>
        /// <param name="onUnresolved">See <see cref="Resolve"/>.</param>
        public static TResult Check<TResult>(Uri? candidate, Uri requestUri,
            Func<Uri, TResult> onAllowed,
            Func<Uri, string, TResult> onNotAllowed,
            Func<TResult> onUnresolved)
            => Resolve(candidate, requestUri, ConfiguredLandingPage(),
                resolved => IsHostAllowed(resolved, requestUri, ConfiguredHosts())
                    ? onAllowed(resolved)
                    : onNotAllowed(resolved, NotAllowedReason(resolved)),
                onUnresolved,
                why => onNotAllowed(candidate!, why));

        /// <summary><see cref="Check{TResult}(Uri, Uri, Func{Uri, TResult}, Func{Uri, string, TResult}, Func{TResult})"/> for the request being answered.</summary>
        public static TResult Check<TResult>(Uri? candidate, IHttpRequest request,
            Func<Uri, TResult> onAllowed,
            Func<Uri, string, TResult> onNotAllowed,
            Func<TResult> onUnresolved)
            => Check(candidate, request.RequestUri, onAllowed, onNotAllowed, onUnresolved);

        /// <summary>
        /// True when <paramref name="candidate"/> may be stored as a return address: it is absent, or
        /// it resolves to an allowed host. A relative address with no landing page to resolve it
        /// against is checked as resolved against the request, so a protocol-relative
        /// <c>//host/path</c> is judged by its host. Otherwise <paramref name="why"/> names the setting.
        /// </summary>
        public static bool IsAcceptable(Uri? candidate, IHttpRequest request, out string? why)
        {
            var (acceptable, reason) = Check<(bool, string?)>(candidate, request,
                resolved => (true, (string?)null),
                (resolved, notAllowed) => (false, notAllowed),
                () =>
                {
                    if (candidate is null)
                        return (true, null);
                    if (!TryAsReference(candidate, request.RequestUri, out var reference)
                            || !Uri.TryCreate(request.RequestUri, reference, out var againstRequest))
                        return (false, InvalidReason);
                    return IsHostAllowed(againstRequest, request.RequestUri, ConfiguredHosts())
                        ? (true, null)
                        : (false, NotAllowedReason(againstRequest));
                });
            why = reason;
            return acceptable;
        }

        /// <summary>The reason a return address was refused. It names the setting, not the address.</summary>
        public static string NotAllowedReason(Uri resolved)
            => $"The return address's host is not allowed. Add it to [{AllowedReturnHostsKey}] to allow it.";

        /// <summary>The reason an address that cannot be read as written was refused.</summary>
        private const string InvalidReason = "The return address is not a valid address.";

        /// <summary>
        /// The reference a value was written as. On Unix, .NET parses a string with
        /// <see cref="UriKind.RelativeOrAbsolute"/> that starts with <c>/</c> as an implicit
        /// <c>file://</c> URI: <c>/path</c> was meant as a relative path, and <c>//host/path</c> as a
        /// protocol-relative address, which takes <paramref name="requestUri"/>'s scheme. A relative
        /// <c>//host/path</c> is protocol-relative too. An explicit <c>file:</c> address is left as
        /// it is (and is not allowed). False when the value cannot be read that way, such as
        /// <c>///path</c>, which has no host to take the request's scheme with.
        /// </summary>
        private static bool TryAsReference(Uri uri, Uri requestUri, out Uri reference)
        {
            var written = uri.OriginalString;
            var implicitFile = uri.IsAbsoluteUri && uri.IsFile
                && !written.StartsWith(Uri.UriSchemeFile + ":", StringComparison.OrdinalIgnoreCase);
            if (implicitFile || !uri.IsAbsoluteUri)
            {
                if (written.StartsWith("//", StringComparison.Ordinal))
                    return Uri.TryCreate($"{requestUri.Scheme}:{written}", UriKind.Absolute, out reference!)
                        && !string.IsNullOrEmpty(reference.Host);
                if (implicitFile && written.StartsWith("/", StringComparison.Ordinal))
                    return Uri.TryCreate(written, UriKind.Relative, out reference!);
            }
            reference = uri;
            return true;
        }
    }
}
