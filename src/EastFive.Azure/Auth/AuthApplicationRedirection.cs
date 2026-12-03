using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using EastFive.Api;
using EastFive.Api.Extensions;
using EastFive.Extensions;
using EastFive.Linq;
using EastFive.Reflection;
using EastFive.Web;
using EastFive.Azure.Auth.CredentialProviders;

namespace EastFive.Azure.Auth
{
    /// <summary>
    /// Computes post-authentication redirect URIs for any <see cref="IApplication"/>
    /// without requiring an <c>IAzureApplication</c>. Ported from
    /// <c>AzureApplication.GetRedirectUriAsync</c>, with the
    /// <see cref="IResolveRedirection"/> chain discovered through the domain
    /// attribute-interface scan rather than the application instance's type.
    /// </summary>
    public static class AuthApplicationRedirection
    {
        public static async Task<TResult> GetRedirectUriAsync<TResult>(this IApplication application,
                Guid? accountIdMaybe, IDictionary<string, string> authParams,
                Method method, Authorization authorization,
                IHttpRequest request, IInvokeApplication endpoints,
                Uri baseUri, IProvideAuthorization authorizationProvider,
            Func<Uri, Func<IHttpResponse, IHttpResponse>, TResult> onSuccess,
            Func<string, string, TResult> onInvalidParameter,
            Func<TResult> onInvalidAccount,
            Func<string, TResult> onFailure)
        {
            async Task<TResult> finishUrlAsync(Uri redirect,
                KeyValuePair<string, string>[] kvps = default,
                Func<Authorization, Uri, Uri> authDecorator = default,
                ReturnSource source = ReturnSource.LoginMethod)
            {
                var (modifier, fullUri) = await application.ResolveAbsoluteUrlAsync(redirect,
                        request, accountIdMaybe, authParams);
                if (!CheckFinalAddress(source, redirect, fullUri, request, out var parameter, out var notAllowed))
                    return onInvalidParameter(parameter, notAllowed);
                foreach (var kvp in kvps.NullToEmpty())
                    fullUri = fullUri.SetQueryParam(kvp.Key, kvp.Value);

                if (authDecorator == default)
                    return onSuccess(fullUri, x => x);

                var redirectDecorated = authDecorator(authorization, fullUri);
                return onSuccess(redirectDecorated, modifier);
            }

            if (!(authorizationProvider is IProvideRedirection))
                return await await ComputeRedirectAsync(accountIdMaybe, authParams,
                        method, authorization, endpoints,
                        authorizationProvider, request,
                    (fullUri, source) => finishUrlAsync(fullUri, source: source),
                    onInvalidParameter.AsAsyncFunc(),
                    onFailure.AsAsyncFunc());

            var redirectionProvider = authorizationProvider as IProvideRedirection;
            return await await redirectionProvider.GetRedirectUriAsync(accountIdMaybe,
                    authorizationProvider, authParams,
                    method, authorization,
                    application, request, endpoints, baseUri,
                (redirectUri, kvps) => finishUrlAsync(redirectUri, kvps, SetRedirectParameters),
                async () => await await ComputeRedirectAsync(accountIdMaybe, authParams,
                        method, authorization, endpoints,
                        authorizationProvider, request,
                    (fullUri, source) => finishUrlAsync(fullUri, source: source),
                    onInvalidParameter.AsAsyncFunc(),
                    onFailure.AsAsyncFunc()),
                onInvalidParameter.AsAsyncFunc(),
                onInvalidAccount.AsAsyncFunc(),
                onFailure.AsAsyncFunc());
        }

        public static Task<(Func<IHttpResponse, IHttpResponse>, Uri)> ResolveAbsoluteUrlAsync(this IApplication application,
            Uri relativeUri, IHttpRequest request, Guid? accountIdMaybe, IDictionary<string, string> authParams)
        {
            var fullUriStart = new Uri(request.RequestUri, relativeUri);
            Func<IHttpResponse, IHttpResponse> noModifications = m => m;
            return AttributeInterfaceScope
                .AttributeInterfacesInDomain<IResolveRedirection>()
                .Concat(application.AttributeInterfacesInApplication<IResolveRedirection>(inherit: true, multiple: true))
                .Distinct(attr => attr.GetType().FullName) // Issue with duplicate attributes due to Global.asax class
                .OrderBy(attr => attr.Order)
                .Aggregate((noModifications, fullUriStart).AsTask(),
                    async (relUriTask, redirResolver) =>
                    {
                        var (modifier, fullUri) = await relUriTask;
                        var (nextModifier, nextfullUri) = await redirResolver.ResolveAbsoluteUrlAsync(fullUri,
                            request, accountIdMaybe, authParams);
                        Func<IHttpResponse, IHttpResponse> combinedModifier = (response) =>
                        {
                            var nextResponse = nextModifier(response);
                            return modifier(nextResponse);
                        };
                        return (combinedModifier, nextfullUri);
                    });
        }

        /// <summary>
        /// The success redirect when the login method chooses none of its own: the authorization's
        /// return address, else a <c>REDIRECT_URI</c> parameter, else the landing page. The first two
        /// are supplied by the caller, so each is checked with <see cref="ReturnAddress"/> just
        /// before it is used: an address on a host that is not allowed is
        /// <paramref name="onInvalidParameter"/>, never a redirect. A relative return address with no
        /// landing page to resolve it against falls through, as it always has.
        /// <paramref name="onSuccess"/> is told where the address came from: every address is
        /// checked again once <see cref="IResolveRedirection"/> has resolved it, because a resolver
        /// may change its host (<see cref="CheckFinalAddress(ReturnSource, Uri, Uri, IHttpRequest, out string, out string)"/>).
        /// </summary>
        internal static async Task<TResult> ComputeRedirectAsync<TResult>(
                Guid? accountIdMaybe, IDictionary<string, string> authParams,
                Method method,
                Authorization authorization, IInvokeApplication endpoints,
                IProvideAuthorization authorizationProvider,
                IHttpRequest request,
            Func<Uri, ReturnSource, TResult> onSuccess,
            Func<string, string, TResult> onInvalidParameter,
            Func<string, TResult> onFailure)
        {
            if (!authorization.LocationAuthenticationReturn.IsDefaultOrNull())
            {
                var (decided, result) = ReturnAddress.Check<(bool, TResult)>(authorization.LocationAuthenticationReturn, request,
                    allowed => (true, onSuccess(SetRedirectParameters(authorization, allowed), ReturnSource.Caller)),
                    (notAllowed, why) => (true, onInvalidParameter(Authorization.LocationAuthorizationReturnPropertyName, why)),
                    () => (false, default(TResult)));
                if (decided)
                    return result;
            }

            if (null != authParams && authParams.ContainsKey(EastFive.Api.Azure.AzureApplication.ParameterRedirectUrl))
            {
                // Read as written, so a protocol-relative address takes the request's scheme. With no
                // landing page, a plain relative path stays unresolved and is refused.
                var redirectUriString = authParams[EastFive.Api.Azure.AzureApplication.ParameterRedirectUrl];
                if (!Uri.TryCreate(redirectUriString, UriKind.RelativeOrAbsolute, out var written))
                    return onInvalidParameter("REDIRECT", $"BAD URL in redirect call:{redirectUriString}");
                return ReturnAddress.Resolve(written, request.RequestUri, landingPage: null,
                    redirectUri => ReturnAddress.IsHostAllowed(redirectUri, request.RequestUri, ReturnAddress.ConfiguredHosts())
                        ? onSuccess(SetRedirectParameters(authorization, redirectUri), ReturnSource.Caller)
                        : onInvalidParameter(EastFive.Api.Azure.AzureApplication.ParameterRedirectUrl,
                            ReturnAddress.NotAllowedReason(redirectUri)),
                    () => onInvalidParameter("REDIRECT", $"BAD URL in redirect call:{redirectUriString}"),
                    why => onInvalidParameter(EastFive.Api.Azure.AzureApplication.ParameterRedirectUrl, why));
            }

            return await EastFive.Azure.Auth.SessionServerConfiguration.WithLandingPage(
                (redirectUriLandingPage) =>
                {
                    var landingPage = ReturnAddress.ResolveLandingPage(redirectUriLandingPage, request.RequestUri);
                    var redirectUrl = SetRedirectParameters(authorization, landingPage);
                    return onSuccess(redirectUrl, ReturnSource.LandingPage);
                },
                (why) => onFailure(why)).AsTask();
        }

        /// <summary>Where a success redirect's address came from.</summary>
        internal enum ReturnSource
        {
            /// <summary>The login method chose it (<see cref="IProvideRedirection"/>); not checked.</summary>
            LoginMethod,
            /// <summary>The caller supplied it: a stored return address or a <c>REDIRECT_URI</c>.</summary>
            Caller,
            /// <summary>The configured landing page.</summary>
            LandingPage,
        }

        /// <summary>
        /// True when the address a caller-supplied return resolved to (after every
        /// <see cref="IResolveRedirection"/>) is still on an allowed host; otherwise
        /// <paramref name="why"/> names the setting.
        /// </summary>
        internal static bool CheckFinalAddress(Uri finalAddress, IHttpRequest request, out string why)
        {
            var allowed = ReturnAddress.IsHostAllowed(finalAddress, request.RequestUri, ReturnAddress.ConfiguredHosts());
            why = allowed ? null : ReturnAddress.NotAllowedReason(finalAddress);
            return allowed;
        }

        /// <summary>
        /// Checks the address finally redirected to, after every <see cref="IResolveRedirection"/>.
        /// A caller-supplied address must still be on an allowed host. The configured landing page
        /// is the application's own choice and is used on any host, but once a resolver has moved it
        /// to another host, that host must be allowed. A login method's own redirect is not checked.
        /// </summary>
        /// <param name="source">Where <paramref name="redirect"/> came from.</param>
        /// <param name="redirect">The address before the resolvers ran.</param>
        /// <param name="finalAddress">The address after the resolvers ran.</param>
        /// <param name="parameter">When refused, the parameter or setting to name.</param>
        /// <param name="why">When refused, the reason, naming the allowed-hosts setting.</param>
        internal static bool CheckFinalAddress(ReturnSource source, Uri redirect, Uri finalAddress, IHttpRequest request,
            out string parameter, out string why)
        {
            parameter = source == ReturnSource.LandingPage
                ? SessionServerConfiguration.LandingPageKey
                : Authorization.LocationAuthorizationReturnPropertyName;
            why = null;
            if (source == ReturnSource.LoginMethod)
                return true;
            if (source == ReturnSource.LandingPage && IsSameHost(redirect, finalAddress))
                return true;
            return CheckFinalAddress(finalAddress, request, out why);
        }

        private static bool IsSameHost(Uri before, Uri after)
            => before.IsAbsoluteUri && after.IsAbsoluteUri
                && string.Equals(ReturnAddress.NormalizeHost(before.IdnHost), ReturnAddress.NormalizeHost(after.IdnHost),
                    StringComparison.Ordinal);

        public static Uri SetRedirectParameters(Authorization authorization, Uri redirectUri)
        {
            var redirectUrl = redirectUri
                .SetQueryParam(EastFive.Api.Azure.AzureApplication.QueryRequestIdentfier,
                    authorization.authorizationRef.id.ToString());
            return redirectUrl;
        }
    }
}
