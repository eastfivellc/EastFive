using System;
using System.Linq;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.ApplicationInsights;

using Newtonsoft.Json;

using EastFive;
using EastFive.Extensions;
using EastFive.Reflection;
using EastFive.Api.Azure;
using EastFive.Azure.Persistence.AzureStorageTables;
using EastFive.Persistence.Azure.StorageTables;
using EastFive.Persistence;
using EastFive.Api;
using EastFive.Web.Configuration;
using EastFive.Linq;

namespace EastFive.Azure.Auth
{
    [StorageTable]
    public class Redirection : IReferenceable
    {
        [JsonIgnore]
        public Guid id => webDataRef.id;

        [JsonIgnore]
        [RowKey]
        [StandardParititionKey]
        public IRef<Redirection> webDataRef;

        [Storage]
        public IRef<Method> method;

        [Storage]
        public IDictionary<string, string> values;

        [Storage]
        public Uri redirectedFrom;

        public static async Task<IHttpResponse> ProcessRequestAsync(
                EastFive.Azure.Auth.Method method,
                IDictionary<string, string> values,
                IApplication application, 
                IHttpRequest request,
                IInvokeApplication endpoints,
                IProvideUrl urlHelper,
            Func<Uri, Guid?, IHttpResponse> onRedirect,
            Func<string, IHttpResponse> onAuthorizationnotFound,
            Func<string, IHttpResponse> onCouldNotConnect,
            Func<string, IHttpResponse> onFailure)
        {
            //var authorizationRequestManager = application.AuthorizationRequestManager;

            var telemetry = EastFive.Azure.Monitoring.TelemetryExtensions.LoadTelemetryClient();
            telemetry.TrackEvent($"ResponseController.ProcessRequestAsync - Requesting credential manager.");

            var requestId = Guid.NewGuid();
            request.TryGetReferer(out Uri referer);
            // The callback's record keeps what the sign-in itself may store, not its credentials.
            var storedValues = await method.GetLoginProviderAsync(application,
                (name, loginProvider) => StoredParameters.ToStore(loginProvider, values),
                () => values);
            var redirection = new Redirection
            {
                webDataRef = requestId.AsRef<Redirection>(),
                method = method.authenticationId,
                values = storedValues,
                redirectedFrom = referer,
            };

            return await await redirection.StorageCreateAsync(
                discard =>
                {
                    return EastFive.Configuration.Configured.MemberValue<SessionServerConfiguration, bool, Task<IHttpResponse>>(
                        config => config.PauseRedirections, EastFive.Azure.Auth.SessionServerConfiguration.PauseRedirectionsKey,
                        async pauseRedirections =>
                        {
                            if (pauseRedirections)
                                return request.CreateResponse(System.Net.HttpStatusCode.OK, $"All logins have been paused for this system.  Request ID `{requestId}`");
                            return await ContinueAsync();
                        },
                        why => ContinueAsync(),
                        ContinueAsync);
                    
                    Task<IHttpResponse> ContinueAsync()
                    {
                        var baseUri = request.RequestUri;
                        return AuthenticationAsync(
                                method, values, application, request, endpoints,
                                request.RequestUri,
                                RefOptional<Authorization>.Empty(),
                            (uri, accountIdMaybe, modifier) =>
                            {
                                var response = onRedirect(uri, accountIdMaybe);
                                return modifier(response);
                            },
                            () => onAuthorizationnotFound("Authorization not found"),
                            onCouldNotConnect,
                            onFailure,
                            onRejectionRedirect: uri => onRedirect(uri, default(Guid?)),
                            checkSignInBrowser: true);
                    }
                },
                () => onFailure("GUID NOT UNIQUE").AsTask());
        }

        public async static Task<TResult> AuthenticationAsync<TResult>(
                EastFive.Azure.Auth.Method authentication, IDictionary<string, string> values,
                IApplication application, IHttpRequest request,
                IInvokeApplication endpoints, Uri baseUri,
                IRefOptional<Authorization> authorizationRefToCreate,
            Func<Uri, Guid?, Func<IHttpResponse, IHttpResponse>, TResult> onRedirect,
            Func<TResult> onAuthorizationNotFound,
            Func<string, TResult> onCouldNotConnect,
            Func<string, TResult> onGeneralFailure,
            Func<Uri, TResult> onRejectionRedirect = default,
            bool checkSignInBrowser = false)
        {
            var telemetry = EastFive.Azure.Monitoring.TelemetryExtensions.LoadTelemetryClient();
            return await await authentication.RedeemTokenAsync(values, application,
                async (externalAccountKey, authorizationRefMaybe, loginProvider, extraParams) =>
                {
                    // The browser's callback (ProcessRequestAsync) must come from the browser that
                    // started the sign-in (SignInBrowserBinding). Logged while not enforced.
                    bool RefusedForBrowser(Authorization authorization)
                    {
                        if (!checkSignInBrowser)
                            return false;
                        return SignInBrowserBinding.Report(
                            SignInBrowserBinding.Check(authorization, loginProvider, request),
                            authentication.name);
                    }

                    #region Handle case where there was a direct link or a POST

                    if (!authorizationRefMaybe.HasValue)
                    {
                        var authorization = new Authorization
                        {
                            authorizationRef = authorizationRefToCreate.HasValue?
                                authorizationRefToCreate.Ref
                                :
                                new Ref<Authorization>(Security.SecureGuid.Generate()),
                            Method = authentication.authenticationId,
                            parameters = StoredParameters.ToStore(loginProvider, extraParams),
                            // Nothing has decided yet: the success paths below set it themselves.
                            authorized = false,
                        };
                        // No browser started this one, so a method that binds refuses it, before it is stored.
                        if (RefusedForBrowser(authorization))
                            return Refused(authorization, SignInBrowserBinding.RefusedReason,
                                application.GetAccountInformationProvider(), request,
                                onRejectionRedirect, onGeneralFailure);
                        return await ProcessAsync(authorization,
                                async (authorizationUpdated) =>
                                {
                                    bool created = await authorizationUpdated.StorageCreateAsync(
                                        authIdDiscard =>
                                        {
                                            return true;
                                        },
                                        () =>
                                        {
                                            //if(authorizationRefToCreate.HasValueNotNull())
                                            //    throw new Exception("Authorization to create already exists.");
                                            //throw new Exception("Duplicated update from ProcessAsync.");
                                            return false;
                                        });
                                },
                                authentication, externalAccountKey, extraParams,
                                application, request, endpoints, loginProvider, baseUri,
                            onRedirect,
                            onGeneralFailure,
                                telemetry,
                            onRejectionRedirect);
                    }

                    #endregion

                    // The update returns the response rather than running it: Authorization has an
                    // ETag, so on a write conflict the storage driver reruns the update on a fresh
                    // read and keeps the rerun's answer, but lets the first attempt finish too. A
                    // response built inside the update (redirect hooks, the caller's continuation,
                    // which may create a session) would run once per attempt.
                    var authorizationRef = authorizationRefMaybe.Ref;
                    var respond = await authorizationRef.StorageUpdateAsync<Authorization, Func<Task<TResult>>>(
                        async (authorization, saveAsync) =>
                        {
                            // Refused before anything is saved: the authorization stays as it was.
                            if (RefusedForBrowser(authorization))
                                return () => Refused(authorization, SignInBrowserBinding.RefusedReason,
                                        application.GetAccountInformationProvider(), request,
                                        onRejectionRedirect, onGeneralFailure)
                                    .AsTask();
                            return await ProcessDeferredAsync(authorization,
                                    saveAsync,
                                    authentication, externalAccountKey, extraParams,
                                    application, request, endpoints, loginProvider, baseUri,
                                onRedirect,
                                onGeneralFailure,
                                    telemetry,
                                onRejectionRedirect);
                        },
                        onNotFound: () => () => onAuthorizationNotFound().AsTask());
                    return await respond();
                },
                (authorizationRef, extraparams) => onGeneralFailure("Cannot use logout to authenticate").AsTask(),
                (why) => onCouldNotConnect(why).AsTask(),
                (why) => onGeneralFailure(why).AsTask());
        }

        public static async Task<TResult> ProcessAsync<TResult>(Authorization authorization,
                Func<Authorization, Task> saveAsync,
                Method authenticationMethod, string externalAccountKey,
                IDictionary<string, string> extraParams,
                IApplication application, IHttpRequest request,
                IInvokeApplication endpoints, IProvideLogin loginProvider,
                Uri baseUri,
            Func<Uri, Guid?, Func<IHttpResponse, IHttpResponse>, TResult> onRedirect,
            Func<string, TResult> onGeneralFailure,
            TelemetryClient telemetry,
            Func<Uri, TResult> onRejectionRedirect = default)
        {
            var respond = await ProcessDeferredAsync(authorization, saveAsync,
                    authenticationMethod, externalAccountKey, extraParams,
                    application, request, endpoints, loginProvider, baseUri,
                onRedirect,
                onGeneralFailure,
                    telemetry,
                onRejectionRedirect);
            return await respond();
        }

        /// <summary>
        /// <see cref="ProcessAsync"/>, up to and including the save: identifies the account and saves
        /// the authorization, then returns, without running it, what builds the response (the
        /// redirect hooks, <paramref name="onRedirect"/>, or the refusal). A caller inside a storage
        /// update returns it from the update and runs it once the update has committed, so the
        /// response runs once even when a write conflict reruns the update.
        /// </summary>
        internal static Task<Func<Task<TResult>>> ProcessDeferredAsync<TResult>(Authorization authorization,
                Func<Authorization, Task> saveAsync,
                Method authenticationMethod, string externalAccountKey,
                IDictionary<string, string> extraParams,
                IApplication application, IHttpRequest request,
                IInvokeApplication endpoints, IProvideLogin loginProvider,
                Uri baseUri,
            Func<Uri, Guid?, Func<IHttpResponse, IHttpResponse>, TResult> onRedirect,
            Func<string, TResult> onGeneralFailure,
            TelemetryClient telemetry,
            Func<Uri, TResult> onRejectionRedirect = default)
        {
            return AuthorizeWithAccountAsync<Func<Task<TResult>>>(
                    authorization, saveAsync,
                    authenticationMethod, externalAccountKey, extraParams,
                    application, request, loginProvider, baseUri,

                onAccountLocated: (internalAccountId, authorizationUpdated) =>
                    () => CreateLoginResponseAsync(
                                internalAccountId, extraParams,
                                authenticationMethod, authorizationUpdated,
                                application, request, endpoints, baseUri, loginProvider,
                            (url, modifier) => onRedirect(url, internalAccountId, modifier),
                            (why) => onGeneralFailure(why),
                                telemetry),

                onInterupted: (interceptionUrl, internalAccountId, authorizationUpdated) =>
                    () => onRedirect(interceptionUrl, internalAccountId, m => m).AsTask(),

                onGeneralFailure: (why, authorizationUpdated) =>
                    () => Refused(authorizationUpdated, why,
                            application.GetAccountInformationProvider(), request,
                        onRejectionRedirect,
                        onGeneralFailure).AsTask(),
                    telemetry: telemetry);
        }

        /// <summary>
        /// A refused sign-in. Only a caller that answers the browser directly passes
        /// <paramref name="onRejectionRedirect"/> (<see cref="ProcessRequestAsync"/>); then the
        /// provider may send the person back to the app (<see cref="RejectionRedirect"/>).
        /// Every other caller, including those that create a session on any redirect
        /// (<c>Authorization.ReplayAsync</c>), always gets
        /// <paramref name="onGeneralFailure"/>, so a refusal can never reach their success path.
        /// </summary>
        public static TResult Refused<TResult>(Authorization authorization, string why,
                IProvideAccountInformation accountInformation, IHttpRequest request,
            Func<Uri, TResult> onRejectionRedirect,
            Func<string, TResult> onGeneralFailure)
        {
            if (onRejectionRedirect is null)
                return onGeneralFailure(why);
            return RejectionRedirect(authorization, why, accountInformation, request,
                onRejectionRedirect,
                () => onGeneralFailure(why));
        }

        /// <summary>
        /// The <c>why</c> a provider's error return carries to <see cref="IProvideRejectionRedirect"/>:
        /// this prefix plus the OAuth <c>error</c> code (RFC 6749 §4.1.2.1: <c>access_denied</c>,
        /// <c>consent_required</c>, <c>interaction_required</c>, ...), reduced to lowercase letters,
        /// digits and underscores. A provider recognizes it with <see cref="TryParseProviderError"/>.
        /// </summary>
        public const string ProviderErrorReasonPrefix = "provider-error:";

        public static string ProviderErrorReason(string error) =>
            ProviderErrorReasonPrefix + SanitizeProviderError(error);

        /// <summary>True when <paramref name="why"/> is a provider error return; <paramref name="error"/> is its OAuth code.</summary>
        public static bool TryParseProviderError(string why, out string error)
        {
            if (why is not null && why.StartsWith(ProviderErrorReasonPrefix, StringComparison.Ordinal))
            {
                error = why.Substring(ProviderErrorReasonPrefix.Length);
                return true;
            }
            error = default;
            return false;
        }

        private static string SanitizeProviderError(string error)
        {
            var kept = new string((error ?? string.Empty).ToLowerInvariant()
                .Where(c => (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_')
                .Take(64).ToArray());
            return kept.Length == 0 ? "unknown" : kept;
        }

        /// <summary>
        /// An identity provider returned an error instead of a code: the person cancelled, or their
        /// organization requires admin consent (Microsoft's "Return to the application without
        /// granting consent"). Before this existed the redirect endpoints required a code, so such a
        /// return matched no method and the server answered 501.
        ///
        /// The authorization is found from <paramref name="state"/> (its id, as every login URL
        /// sends it) and the refusal goes through <see cref="RejectionRedirect"/> with
        /// <see cref="ProviderErrorReason"/>, so an account provider that implements
        /// <see cref="IProvideRejectionRedirect"/> sends the person back to the app with its own
        /// reason code. The authorization is not touched, so it stays unauthorized. Otherwise
        /// <paramref name="onDefault"/> gets a short readable message; the provider's
        /// <c>error_description</c> is never used, here or in a URL.
        /// </summary>
        public static async Task<TResult> ProviderErrorAsync<TResult>(string state, string error,
                IProvideAccountInformation accountInformation, IHttpRequest request,
            Func<Uri, TResult> onRedirect,
            Func<string, TResult> onDefault)
        {
            var code = SanitizeProviderError(error);
            var message = $"Sign-in did not complete ({code}). Return to the application to try again.";
            var why = ProviderErrorReasonPrefix + code;
            if (!Guid.TryParse(state, out var authorizationId))
                return onDefault(message);

            return await authorizationId.AsRef<Authorization>().StorageGetAsync(
                authorization => RejectionRedirect(authorization, why, accountInformation, request,
                    onRedirect,
                    () => onDefault(message)),
                () => onDefault(message));
        }

        /// <summary>
        /// Where a refused sign-in goes when the account provider implements
        /// <see cref="IProvideRejectionRedirect"/>: the provider is handed the authorization's
        /// return location (an absolute URI, or a relative one resolved against the configured
        /// landing page, as the success path does, see <see cref="ReturnAddress"/>) and chooses the
        /// redirect. EastFive adds no authorization id and leaves the authorization untouched.
        /// <paramref name="onDefault"/> when the provider lacks the hook or declines, there is no
        /// return location, or its host is not allowed (<see cref="ReturnAddress.Check{TResult}(Uri, IHttpRequest, Func{Uri, TResult}, Func{Uri, string, TResult}, Func{TResult})"/>).
        /// </summary>
        public static TResult RejectionRedirect<TResult>(Authorization authorization, string why,
                IProvideAccountInformation accountInformation, IHttpRequest request,
            Func<Uri, TResult> onRedirect,
            Func<TResult> onDefault)
        {
            if (accountInformation is not IProvideRejectionRedirect rejectionRedirect)
                return onDefault();

            return ReturnAddress.Check(authorization.LocationAuthenticationReturn, request,
                returnLocation => rejectionRedirect.DescribeRejection(why, returnLocation, request,
                    onRedirect,
                    onDefault),
                (notAllowed, reason) => onDefault(),
                onDefault);
        }

        public static async Task<TResult> AuthorizeWithAccountAsync<TResult>(Authorization authorization,
                Func<Authorization, Task> saveAsync,
                Method authenticationMethod, string externalAccountKey,
                IDictionary<string, string> extraParams,
                IApplication application, IHttpRequest request,
                IProvideLogin loginProvider,
                Uri baseUri,
            Func<Guid, Authorization, TResult> onAccountLocated,
            Func<Uri, Guid, Authorization, TResult> onInterupted,
            Func<string, Authorization, TResult> onGeneralFailure,
            TelemetryClient telemetry)
        {
            return await await IdentifyAccountAsync(authorization,
                authenticationMethod, externalAccountKey, extraParams,
                application, loginProvider, request,

                onLocated: async (internalAccountId, claims) =>
                {
                    authorization.parameters = StoredParameters.ToStore(loginProvider, extraParams);
                    authorization.accountIdMaybe = internalAccountId;
                    authorization.authorized = true;
                    authorization.claims = claims;
                    await saveAsync(authorization);
                    return onAccountLocated(internalAccountId, authorization);
                },

                onInterupted: async (interceptionUrl, internalAccountId, claims) =>
                {
                    authorization.parameters = StoredParameters.ToStore(loginProvider, extraParams);
                    authorization.accountIdMaybe = internalAccountId;
                    authorization.authorized = true;
                    authorization.claims = claims;
                    await saveAsync(authorization);
                    return onInterupted(interceptionUrl, internalAccountId, authorization);
                },

                onGeneralFailure: async (why) =>
                {
                    // Save params so they can be used later
                    authorization.parameters = StoredParameters.ToStore(loginProvider, extraParams);
                    await saveAsync(authorization);
                    return onGeneralFailure(why, authorization);
                },
                    telemetry: telemetry);
        }

        public static async Task<TResult> IdentifyAccountAsync<TResult>(Authorization authorization,
                Method authenticationMethod, string externalAccountKey,
                IDictionary<string, string> extraParams,
                IApplication application,
                IProvideLogin loginProvider,
                IHttpRequest request,
            Func<Guid, IDictionary<string, string>, TResult> onLocated,
            Func<Uri, Guid, IDictionary<string, string>, TResult> onInterupted,
            Func<string, TResult> onGeneralFailure,
                TelemetryClient telemetry)
        {
            var accountInfoProvider = application.GetAccountInformationProvider();
            if (accountInfoProvider == null)
            {
                return onGeneralFailure($"No {nameof(IProvideAccountInformation)} provider is declared in the domain.");
            }

            return await accountInfoProvider.FindOrCreateAccountByMethodAndKeyAsync(
                    authenticationMethod, externalAccountKey,
                    authorization, extraParams,
                    loginProvider, request,
                    PopulateAccount,
                onAccountReady: (internalAccountId, claims) =>
                {
                    return onLocated(internalAccountId, claims);
                },
                onInterceptProcess:(url, internalAccountId, claims) =>
                {
                    return onInterupted(url, internalAccountId, claims);
                },
                onReject:onGeneralFailure);

            IAccount PopulateAccount(IAccount account)
            {
                account.AccountLinks = new AccountLinks
                {
                    accountLinks = new AccountLink[]
                    {
                        new AccountLink()
                        {
                            externalAccountKey = externalAccountKey,
                            method = authenticationMethod.authenticationId,
                        }
                    }
                };

                if (!(loginProvider is IProvideClaims))
                    return account;
                var claimProvider = (IProvideClaims)loginProvider;

                var accountPopulatedFromClaims = claimProvider.PopulateResourceFromClaims(account, extraParams);
                return accountPopulatedFromClaims;
            }
        }

        

        //public static async Task<TResult> LegacyAccountMappingAsync<TResult>(Authorization authorization,
        //        Method authenticationMethod, string externalAccountKey,
        //        IDictionary<string, string> extraParams,
        //        IAzureApplication application,
        //        IProvideLogin loginProvider,
        //        Uri baseUri,
        //    Func<Guid, Func<bool, Task<TResult>>, TResult> onLocated,
        //    Func<Guid, TResult> onCreated,
        //    Func<TResult> onSelfServe,
        //    Func<Uri, TResult> onInterupted,
        //    Func<string, TResult> onGeneralFailure,
        //        TelemetryClient telemetry)
        //{
        //    return await await AccountMapping.FindByMethodAndKeyAsync(
        //            authenticationMethod.authenticationId, externalAccountKey,
        //            authorization,
        //            // Found
        //        internalAccountId =>
        //        {
        //            return onLocated(
        //                    internalAccountId,
        //                    (isAccountInvalid) => OnNotFound(isAccountInvalid))
        //                .AsTask();
        //        },
        //        () => OnNotFound(false));

        //    async Task<TResult> OnNotFound(bool isAccountInvalid)
        //    {
        //        return await await UnmappedCredentialAsync(externalAccountKey, extraParams,
        //                    authenticationMethod, authorization,
        //                    loginProvider, application, baseUri,

        //                // Create mapping
        //                (internalAccountId) =>
        //                {
        //                    return AccountMapping.CreateByMethodAndKeyAsync(
        //                            authorization, externalAccountKey, internalAccountId,
        //                        () =>
        //                        {
        //                            return onCreated(internalAccountId);
        //                        },
        //                        () =>
        //                        {
        //                            return onLocated(internalAccountId, default);
        //                        },
        //                            isAccountInvalid);
        //                },

        //                // Allow self serve
        //                () =>
        //                {
        //                    return onSelfServe().AsTask();
        //                },

        //                // Intercept process
        //                (interceptionUrl) =>
        //                {
        //                    return onInterupted(interceptionUrl).AsTask();
        //                },

        //                // Failure
        //                (why) =>
        //                {
        //                    return onGeneralFailure(why).AsTask();
        //                },
        //                telemetry);
        //    }
        //}

        internal const string RedirectSelectedEventName = "CreateResponse - redirectUrlSelected";

        /// <summary>
        /// The redirect address's host and path for telemetry, never its query or fragment, which
        /// can carry sign-in identifiers that don't belong in telemetry.
        /// </summary>
        internal static IDictionary<string, string> RedirectSelectedEventProperties(Uri redirectUrl)
            => redirectUrl.IsAbsoluteUri
                ? new Dictionary<string, string>
                {
                    { "host", redirectUrl.Host },
                    { "path", redirectUrl.AbsolutePath },
                }
                : new Dictionary<string, string>
                {
                    { "path", redirectUrl.OriginalString.Split('?', '#')[0] },
                };

        public static Task<TResult> CreateLoginResponseAsync<TResult>(
                Guid? accountId, IDictionary<string, string> extraParams,
                Method method, Authorization authorization,
                IApplication application,
                IHttpRequest request, IInvokeApplication endpoints,
                Uri baseUrl,
                IProvideAuthorization authorizationProvider,
            Func<Uri, Func<IHttpResponse, IHttpResponse>, TResult> onRedirect,
            Func<string, TResult> onBadResponse,
            TelemetryClient telemetry)
        {
            return application.GetRedirectUriAsync(
                    accountId, extraParams,
                    method, authorization,
                    request, endpoints,
                    baseUrl,
                    authorizationProvider,
                (redirectUrlSelected, modifier) =>
                {
                    telemetry.TrackEvent(RedirectSelectedEventName, RedirectSelectedEventProperties(redirectUrlSelected));
                    return onRedirect(redirectUrlSelected, modifier);
                },
                (paramName, why) =>
                {
                    var message = $"Invalid parameter while completing login: {paramName} - {why}";
                    telemetry.TrackException(new Exception(message));
                    return onBadResponse(message);
                },
                () =>
                {
                    var message = $"Invalid account while completing login";
                    telemetry.TrackException(new Exception(message));
                    return onBadResponse(message);
                },
                (why) =>
                {
                    var message = $"General failure while completing login: {why}";
                    telemetry.TrackException(new Exception(message));
                    return onBadResponse(message);
                });
        }

        //private static Task<TResult> UnmappedCredentialAsync<TResult>(
        //        string subject, IDictionary<string, string> extraParams,
        //        EastFive.Azure.Auth.Method authentication, Authorization authorization,
        //        IProvideAuthorization authorizationProvider,
        //        IAuthApplication application,
        //        Uri baseUri,
        //    Func<Guid, TResult> createMapping,
        //    Func<TResult> onAllowSelfServe,
        //    Func<Uri, TResult> onInterceptProcess,
        //    Func<string, TResult> onFailure,
        //    TelemetryClient telemetry)
        //{
        //    return application.OnUnmappedUserAsync(subject, extraParams,
        //            authentication, authorization, authorizationProvider, baseUri,
        //        (accountId) => createMapping(accountId),
        //        () => onAllowSelfServe(),
        //        (callback) => onInterceptProcess(callback),
        //        () =>
        //        {
        //            var message = "Token is not connected to a user in this system";
        //            telemetry.TrackException(new ResponseException(message));
        //            return onFailure(message);
        //        });
        //}

        //public static async Task<TResult> MapAccountAsync<TResult>(Authorization authorization,
        //    Guid internalAccountId, string externalAccountKey,
        //    IInvokeApplication endpoints,
        //    Uri baseUri,
        //    AzureApplication application, IHttpRequest request,
        //    Func<Uri, TResult> onRedirect,
        //    Func<string, TResult> onFailure,
        //    TelemetryClient telemetry)
        //{
        //    // applies when intercept process is used
        //    if (authorization.accountIdMaybe.IsDefault())
        //    {
        //        authorization = await authorization.authorizationRef.StorageUpdateAsync(
        //            async (a, saveAsync) =>
        //            {
        //                a.accountIdMaybe = internalAccountId;
        //                await saveAsync(a);
        //                return a;
        //            });
        //    }

        //    return await await AccountMapping.CreateByMethodAndKeyAsync(authorization, externalAccountKey,
        //        internalAccountId,
        //        ProcessAsync,
        //        ProcessAsync);

        //    async Task<TResult> ProcessAsync()
        //    {
        //        return await await Method.ById(authorization.Method, application,
        //                async method =>
        //                {
        //                    return await await method.GetLoginProviderAsync(application,
        //                        (loginProviderMethodName, loginProvider) =>
        //                        {
        //                            return CreateLoginResponseAsync(
        //                                   internalAccountId, authorization.parameters,
        //                                   method, authorization,
        //                                   application, request, endpoints, baseUri, loginProvider,
        //                               (url, modifier) => onRedirect(url),
        //                               onFailure,
        //                                telemetry);
        //                        },
        //                        () =>
        //                        {
        //                            return onFailure("Login provider is no longer supported by the system").AsTask();
        //                        });
        //                },
        //                () => onFailure("Method no longer suppored.").AsTask());
        //    }
        //}
    }
}
