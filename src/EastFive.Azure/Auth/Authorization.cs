using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using System.Security.Claims;
using System.Threading.Tasks;
using EastFive.Api;
using EastFive.Api.Auth;
using EastFive.Api.Azure;
using EastFive.Api.Meta.Flows;
using EastFive.Azure.Persistence.AzureStorageTables;
using EastFive.Azure.Persistence.StorageTables;
using EastFive.Collections.Generic;
using EastFive.Extensions;
using EastFive.Linq.Async;
using EastFive.Persistence;
using EastFive.Persistence.Azure.StorageTables;
using EastFive.Serialization;
using EastFive.Web.Configuration;
using Microsoft.Azure.Cosmos.Table;
using Newtonsoft.Json;

namespace EastFive.Azure.Auth
{
    [DataContract]
    [FunctionViewController(
        Route = "XAuthorization",
        ContentType = "x-application/auth-authorization",
        ContentTypeVersion = "0.1")]
    [StorageTable]
    [InstigateAuthorization]
    public struct Authorization : IReferenceable
    {
        /// <summary>
        /// How long after the login completes (the authorize write, <see cref="lastModified"/>)
        /// an authorization id may be exchanged for a session.
        /// </summary>
        public static readonly TimeSpan RedemptionWindow = TimeSpan.FromMinutes(15);

        #region Properties

        #region Base

        public Guid id => authorizationRef.id;

        public const string AuthorizationIdPropertyName = "id";
        [ApiProperty(PropertyName = AuthorizationIdPropertyName)]
        [JsonProperty(PropertyName = AuthorizationIdPropertyName)]
        [RowKey]
        [StandardParititionKey]
        [ResourceIdentifier]
        public IRef<Authorization> authorizationRef;

        [ETag]
        [JsonIgnore]
        public string eTag;

        [LastModified]
        [StorageQuery]
        public DateTime lastModified;

        #endregion

        public const string MethodPropertyName = "method";
        [ApiProperty(PropertyName = MethodPropertyName)]
        [JsonProperty(PropertyName = MethodPropertyName)]
        [Storage(Name = MethodPropertyName)]
        public IRef<Method> Method { get; set; }

        public const string LocationAuthorizationPropertyName = "location_authentication";
        [ApiProperty(PropertyName = LocationAuthorizationPropertyName)]
        [JsonProperty(PropertyName = LocationAuthorizationPropertyName)]
        [Storage(Name = LocationAuthorizationPropertyName)]
        public Uri LocationAuthentication { get; set; }

        public const string LocationAuthorizationReturnPropertyName = "location_authentication_return";
        [ApiProperty(PropertyName = LocationAuthorizationReturnPropertyName)]
        [JsonProperty(PropertyName = LocationAuthorizationReturnPropertyName)]
        [Storage(Name = LocationAuthorizationReturnPropertyName)]
        public Uri LocationAuthenticationReturn { get; set; }

        public const string LocationLogoutPropertyName = "location_logout";
        [ApiProperty(PropertyName = LocationLogoutPropertyName)]
        [JsonProperty(PropertyName = LocationLogoutPropertyName)]
        [Storage(Name = LocationLogoutPropertyName)]
        public Uri LocationLogout { get; set; }

        public const string LocationLogoutReturnPropertyName = "location_logout_return";
        [ApiProperty(PropertyName = LocationLogoutReturnPropertyName)]
        [JsonProperty(PropertyName = LocationLogoutReturnPropertyName)]
        [Storage(Name = LocationLogoutReturnPropertyName)]
        public Uri LocationLogoutReturn { get; set; }

        public const string ParametersPropertyName = "parameters";
        [JsonIgnore]
        [Storage(Name = ParametersPropertyName)]
        public IDictionary<string, string> parameters;

        [Storage]
        [StorageQuery]
        [JsonIgnore]
        public bool authorized;

        [Storage]
        [JsonIgnore]
        public bool expired;

        [Storage]
        [JsonIgnore]
        public Guid? accountIdMaybe;

        [Storage]
        [JsonIgnore]
        public IDictionary<string, string> claims;

        [Storage]
        [JsonIgnore]
        public DateTime? deleted;

        /// <summary>
        /// The hash of the secret in the cookie set on the browser that started this sign-in
        /// (<see cref="SignInBrowserBinding"/>). Null when no browser started it. Never serialized.
        /// </summary>
        [Storage]
        [JsonIgnore]
        public string browserBinding;

        #endregion

        #region Http Methods

        #region GET

        // As written this has vulnerabilities so removing for now.
        // ex. unauthenticated call can expire a valid authorization
        // ex. authenticated call for unrelated session can expire a valid authorization
        //
        // [Api.HttpGet]
        // public static Task<IHttpResponse> GetAsync(
        //         [QueryId(Name = AuthorizationIdPropertyName)]IRef<Authorization> authorizationRef,
        //         EastFive.Azure.Auth.SessionTokenMaybe securityMaybe,
        //     ContentTypeResponse<Authorization> onFound,
        //     NotFoundResponse onNotFound,
        //     UnauthorizedResponse onUnauthorized,
        //     BadRequestResponse onBadRequest)
        // {
        //     return authorizationRef.StorageUpdateAsync(
        //         async (authorization, saveAsync) =>
        //         {
        //             if (authorization.deleted.HasValue)
        //                 return onNotFound();
        //             if (authorization.authorized)
        //                 authorization.LocationAuthentication = default(Uri);
        //             if (!securityMaybe.sessionId.HasValue)
        //             {
        //                 if (authorization.authorized)
        //                 {
        //                     if (authorization.expired)
        //                         return onBadRequest();
        //                     if (authorization.lastModified - DateTime.UtcNow > TimeSpan.FromMinutes(1.0))
        //                         return onBadRequest();
        //                     authorization.expired = true;
        //                     await saveAsync(authorization);
        //                     return onFound(authorization);
        //                 }
        //             }
        //             return onFound(authorization);
        //         },
        //         () => onNotFound());
        // }

        #endregion

        #region POST

        [Api.Meta.Flows.WorkflowStep(
            FlowName = Workflows.AuthorizationFlow.FlowName,
            Version = Workflows.AuthorizationFlow.Version,
            Step = 2.0)]
        [Api.HttpPost]
        [Unsecured("OAuth authorization flow initialization - creates new authorization request for third-party authentication, no prior authentication required")]
        public async static Task<IHttpResponse> CreateAsync(
                [Api.Meta.Flows.WorkflowNewId]
                [Property(Name = AuthorizationIdPropertyName)]
                IRef<Authorization> authorizationRef,

                [Api.Meta.Flows.WorkflowParameter(Value = "{{AuthenticationMethod}}")]
                [Property(Name = MethodPropertyName)]
                IRef<Method> method,

                [Api.Meta.Flows.WorkflowParameter(Value = "http://example.com")]
                [Property(Name = LocationAuthorizationReturnPropertyName)]
                Uri locationAuthenticationReturn,

                [Resource]Authorization authorization,
                IApplication application, IProvideUrl urlHelper, IHttpRequest request,
            CreatedBodyResponse<Authorization> onCreated,
            AlreadyExistsResponse onAlreadyExists,
            ReferencedDocumentDoesNotExistsResponse<Method> onAuthenticationDoesNotExist,
            BadRequestResponse onReturnAddressNotAllowed)
        {
            authorization.accountIdMaybe = default;
            authorization.authorized = false;

            // The resource is what is stored, so its return addresses are the ones checked.
            if (!ReturnAddress.IsAcceptable(authorization.LocationAuthenticationReturn, request, out var notAllowed))
                return onReturnAddressNotAllowed().AddReason(notAllowed);
            if (!ReturnAddress.IsAcceptable(authorization.LocationLogoutReturn, request, out var logoutNotAllowed))
                return onReturnAddressNotAllowed().AddReason(logoutNotAllowed);

            return await await Auth.Method.ById(method, application,
                async (method) =>
                {
                    authorization.LocationAuthentication = await method.GetLoginUrlAsync(
                        application, urlHelper, authorizationRef.id);
                    // The browser that starts the sign-in is the one that may finish it. A start from
                    // another site is not bound: the caller chose this id.
                    var browserSecret = SignInBrowserBinding.StartedOnThisHost(request)
                        ? SignInBrowserBinding.Bind(ref authorization)
                        : null;

                    return await authorization.StorageCreateAsync(
                        createdId => browserSecret is null
                            ? onCreated(authorization)
                            : onCreated(authorization).SetCookie(authorizationRef.id, browserSecret),
                        () => onAlreadyExists());
                },
                () => onAuthenticationDoesNotExist().AsTask());
        }

        #endregion

        #region PATCH

        [Api.HttpPatch]
        public async static Task<IHttpResponse> UpdateAsync(
                [UpdateId(Name = AuthorizationIdPropertyName)]IRef<Authorization> authorizationRef,
                [Property(Name = LocationLogoutReturnPropertyName)]Uri locationLogoutReturn,
                EastFive.Azure.Auth.SessionTokenMaybe securityMaybe,
                IHttpRequest request,
            NoContentResponse onUpdated,
            GeneralConflictResponse onInvalidAuthorization,
            NotFoundResponse onNotFound,
            UnauthorizedResponse onUnauthorized,
            BadRequestResponse onReturnAddressNotAllowed)
        {
            if (!ReturnAddress.IsAcceptable(locationLogoutReturn, request, out var notAllowed))
                return onReturnAddressNotAllowed().AddReason(notAllowed);

            return await authorizationRef.StorageUpdateAsync(
                async (authorization, saveAsync) =>
                {
                    if (authorization.deleted.HasValue)
                        return onNotFound();

                    if (authorization.authorized)
                    {
                        authorization.LocationAuthentication = default(Uri);
                        if (!securityMaybe.sessionId.HasValue)
                            return onUnauthorized();
                        if (!authorization.accountIdMaybe.HasValue)
                            return onInvalidAuthorization("Authorization is not tied to an account.");
                        if (!securityMaybe.accountIdMaybe.HasValue ||
                            securityMaybe.accountIdMaybe.Value != authorization.accountIdMaybe.Value)
                            return onUnauthorized();
                    }
                    authorization.LocationLogoutReturn = locationLogoutReturn;
                    await saveAsync(authorization);
                    return onUpdated();
                },
                () => onNotFound());
        }

        #endregion

        #region DELETE

        [HttpDelete]
        public static async Task<IHttpResponse> DeleteAsync(
                [UpdateId(Name = AuthorizationIdPropertyName)]IRef<Authorization> authorizationRef,
                IProvideUrl urlHelper, AzureApplication application,
                EastFive.Azure.Auth.SessionTokenMaybe securityMaybe,
            NoContentResponse onLogoutComplete,
            AcceptedBodyResponse onExternalSessionActive,
            NotFoundResponse onNotFound,
            GeneralConflictResponse onInvalidAuthorization,
            UnauthorizedResponse onUnauthorized)
        {
            return await authorizationRef.StorageUpdateAsync(
                async (authorizationToDelete, updateAsync) =>
                {
                    authorizationToDelete.deleted = DateTime.UtcNow;
                    if (!authorizationToDelete.authorized)
                        return onLogoutComplete().AddReason("Deleted");

                    if (!authorizationToDelete.accountIdMaybe.HasValue)
                        return onInvalidAuthorization("Authorization is not tied to an account.");
                    if (!securityMaybe.accountIdMaybe.HasValue ||
                        securityMaybe.accountIdMaybe.Value != authorizationToDelete.accountIdMaybe.Value)
                        return onUnauthorized();

                    var locationLogout = await await Auth.Method.ById(authorizationToDelete.Method, application,
                        (authentication) =>
                        {
                            return authentication.GetLogoutUrlAsync(
                                application, urlHelper, authorizationRef.id);
                        },
                        () => default(Uri).AsTask());
                    authorizationToDelete.LocationLogout = locationLogout;
                    await updateAsync(authorizationToDelete);

                    bool NoRedirectRequired()
                    {
                        if (locationLogout.IsDefaultOrNull())
                            return true;
                        if (!locationLogout.IsAbsoluteUri)
                            return true;
                        if (locationLogout.AbsoluteUri.IsNullOrWhiteSpace())
                            return true;
                        return false;
                    }

                    if (NoRedirectRequired())
                        return onLogoutComplete().AddReason("Logout Complete");

                    return onExternalSessionActive(authorizationToDelete, "application/json")
                        .AddReason($"External session removal required:{locationLogout.AbsoluteUri}");
                },
                () => onNotFound());
        }

        #endregion

        #region ACTION

        [HttpAction("Replay")]
        [SuperAdminClaim]
        public static async Task<IHttpResponse> ReplayAsync(
                [QueryId(Name = AuthorizationIdPropertyName)] IRef<Authorization> authorizationRef,
                Api.Azure.AzureApplication application,
                IInvokeApplication endpoints,
                IHttpRequest request,
            ContentTypeResponse<Session> onReplayed,
            NotFoundResponse onNotFound,
            ForbiddenResponse onAuthorizationFailed,
            ServiceUnavailableResponse onServericeUnavailable,
            ForbiddenResponse onInvalidMethod,
            GeneralConflictResponse onFailure)
        {
            return await await authorizationRef.StorageGetAsync(
                async (authorization) =>
                {
                    var methodRef = authorization.Method;
                    return await await Auth.Method.ById(methodRef, application,
                        async (method) =>
                        {   
                            var paramsUpdated = authorization.parameters
                                .Append(authorizationRef.id.ToString().PairWithKey("state"))
                                .ToDictionary();

                            //var authorizationRequestManager = application.AuthorizationRequestManager;
                            return await await Redirection.AuthenticationAsync(
                                method,
                                paramsUpdated,
                                application, request,
                                endpoints,
                                request.RequestUri,
                                authorizationRef.Optional(),
                                async (redirect, accountIdMaybe, modifier) =>
                                {
                                    var sessionRef = Ref<Session>.SecureRef();
                                    var session = new Session()
                                    {
                                        sessionId = sessionRef,
                                        account = accountIdMaybe,
                                        authorization = authorizationRef.Optional(),
                                    };
                                    var responseCreated = await Session.CreateSessionAsync(sessionRef, authorizationRef.Optional(),
                                        session,
                                        application,
                                        rebind: true,
                                        (sessionCreated, contentType) =>
                                        {
                                            var response = onReplayed(sessionCreated, contentType: contentType);
                                            response.SetLocation(redirect);
                                            return response;
                                        },
                                        onAlreadyExists: () => onFailure("Session already exists."),
                                        (why1, why2) => onServericeUnavailable(),
                                        onFailure);
                                    var modifiedResponse = modifier(responseCreated);
                                    return modifiedResponse;
                                },
                                () => onAuthorizationFailed()
                                    .AddReason("Authorization was not found")
                                    .AsTask(), // Bad credentials
                                why => onServericeUnavailable()
                                    .AddReason(why)
                                    .AsTask(),
                                why => onAuthorizationFailed()
                                    .AddReason(why)
                                    .AsTask());
                        },
                        () => onInvalidMethod().AddReason("The method was not found.").AsTask());
                },
                () => onNotFound().AsTask());
        }

        #endregion

        #endregion

        public async Task<TResult> ParseCredentailParameters<TResult>(
                IApplication application,
            Func<string, IProvideLogin, TResult> onSuccess,
            Func<string, TResult> onFailure)
        {
            var parameters = this.parameters;
            return await Auth.Method.ById(this.Method, application, // TODO: Cleanup 
                (method) =>
                {
                    var loginProviders = application.GetLoginProviders();
                    var methodName = method.name;
                    if (!loginProviders.ContainsKey(methodName))
                        return onFailure("Method does not match any existing authentication.");

                    var loginProvider = loginProviders[method.name];
                    return loginProvider.ParseCredentailParameters(parameters,
                        (userKey, authorizationIdDiscard) =>
                        {
                            return onSuccess(userKey, loginProvider);
                        },
                        (why) => onFailure(why));
                },
                () => onFailure("Authentication not found"));
        }

        public static IEnumerableAsync<(Guid id, DateTime when, IDictionary<string, string> parameters, Guid? accountIdMaybe, bool authorized)> GetMatchingAuthorizations(IRef<Method> method, int days, bool successOnly)
        {
            var since = DateTime.UtcNow.Date.AddDays(-days);
            var subQuery = successOnly ?
                TableQuery.CombineFilters(
                    TableQuery.GenerateFilterConditionForDate("Timestamp", QueryComparisons.GreaterThanOrEqual, since),
                    TableOperators.And,
                    TableQuery.GenerateFilterConditionForBool("authorized", QueryComparisons.Equal, true)
                    )
                :
                TableQuery.GenerateFilterConditionForDate("Timestamp", QueryComparisons.GreaterThanOrEqual, since);

            var query = new TableQuery<GenericTableEntity>().Where(
            TableQuery.CombineFilters(
                TableQuery.GenerateFilterConditionForGuid("method", QueryComparisons.Equal, method.id),
                TableOperators.And,
                subQuery)
            );
            var account = CloudStorageAccount.Parse(EastFive.Azure.Persistence.StorageAccount.Tables.ConnectionStringOrThrow());
            var table = account.CreateCloudTableClient().GetTableReference("authorization");

            var segment = default(TableQuerySegment<GenericTableEntity>);
            var token = default(TableContinuationToken);
            var segmentIndex = 0;
            return EnumerableAsync.Yield<(Guid, DateTime, IDictionary<string, string>, Guid?, bool)>(
                async (yieldCont, yieldBreak) =>
                {
                    while (DoesNeedRefresh())
                    {
                        if (IsCompleted())
                            return yieldBreak;
                        segment = await table.ExecuteQuerySegmentedAsync(query, token);
                        segmentIndex = 0;
                        token = segment.ContinuationToken;

                        bool IsCompleted()
                        {
                            // token is valid for another call
                            if (token != null)
                                return false;

                            // First run
                            if (segment.IsDefaultOrNull())
                                return false;

                            return true; // It's done
                        }
                    }

                    var entity = segment.Results[segmentIndex++];
                    var id = Guid.Parse(entity.RowKey);
                    var when = entity.Timestamp.DateTime;
                    var props = entity.WriteEntity(default);
                    var paramKeys = props.TryGetValue("parameters__keys", out var parameterKeysEP) ?
                        parameterKeysEP.BinaryValue.ToStringsFromUTF8ByteArray()
                        :
                        new string[] { };
                    var paramValues = props.TryGetValue("parameters__values", out var parameterValuesEp) ?
                        parameterValuesEp.BinaryValue.ToStringsFromUTF8ByteArray()
                        :
                        new string[] { };
                    var parameters = Enumerable.Range(0, paramKeys.Length).ToDictionary(i => paramKeys[i].Substring(1), i => paramValues[i].Substring(1));

                    var accountIdMaybe = default(Guid?);
                    if(props.TryGetValue(nameof(accountIdMaybe), out var accountIdEp))
                    {
                        if(accountIdEp.PropertyType == EdmType.Guid)
                            accountIdMaybe = accountIdEp.GuidValue;
                    }

                    bool? authorized = false;
                    if (props.TryGetValue(nameof(authorized), out var authorizedEp))
                    {
                        if (authorizedEp.PropertyType == EdmType.Boolean)
                            authorized = authorizedEp.BooleanValue;
                    }

                    return yieldCont((id, when, parameters, accountIdMaybe, authorized.GetValueOrDefault()));

                    bool DoesNeedRefresh()
                    {
                        if (segment.IsDefaultOrNull())
                            return true;
                        if (segment.Results.IsDefaultOrNull())
                            return true;
                        if (segmentIndex >= segment.Results.Count)
                            return true;
                        return false;
                    }
                });
        }
    }

    public class InstigateAuthorizationAttribute : Attribute, IInstigatable
    {
        public Task<IHttpResponse> Instigate(IApplication httpApp,
                IHttpRequest request, ParameterInfo parameterInfo,
            Func<object, Task<IHttpResponse>> onSuccess)
        {
            return request
                .GetSessionIdClaimsAsync(
                    async (sessionId, claims) =>
                    {
                        return await await sessionId.AsRef<Session>().StorageGetAsync(
                            async session =>
                            {
                                return await await session.authorization.StorageGetAsync(
                                    authorization => onSuccess(authorization),
                                    () => request
                                        .CreateResponse(System.Net.HttpStatusCode.Unauthorized)
                                        .AddReason("Session is not authorized.")
                                        .AsTask());
                            },
                            () => request
                                .CreateResponse(System.Net.HttpStatusCode.Unauthorized)
                                .AddReason("Session does not exist")
                                .AsTask());
                    });
        }
    }
}