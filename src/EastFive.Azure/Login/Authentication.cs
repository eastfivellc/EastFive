using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;

using Newtonsoft.Json;

using EastFive.Api;
using EastFive.Linq;
using EastFive.Linq.Async;
using EastFive.Azure.Persistence.AzureStorageTables;
using EastFive.Extensions;
using EastFive.Persistence;
using EastFive.Persistence.Azure.StorageTables;
using EastFive.Security;
using EastFive.Serialization;
using Microsoft.AspNetCore.Mvc.Routing;
using System.Net.Http.Headers;
using EastFive.Api.Auth;
using EastFive.Azure.Auth;
using EastFive.Api.Meta.Flows;

namespace EastFive.Azure.Login
{
    [FunctionViewController(
        Route = "Authentication",
        ContentType = "x-application/login-authentication",
        ContentTypeVersion = "0.1")]
    [StorageTable]
    [Html(Title = "Login", Preference = -10.0)]
    public struct Authentication : IReferenceable
    {
        #region Properties

        [JsonIgnore]
        public Guid id => authenticationRef.id;

        public const string AuthenticationPropertyName = "id";
        [ApiProperty(PropertyName = AuthenticationPropertyName)]
        [JsonProperty(PropertyName = AuthenticationPropertyName)]
        [RowKey]
        [StandardParititionKey]
        [HtmlInputHidden]
        public IRef<Authentication> authenticationRef;

        [ETag]
        [JsonIgnore]
        public string eTag;

        public const string UserIdentificationPropertyName = "user_identification";
        [ApiProperty(PropertyName = UserIdentificationPropertyName)]
        [JsonProperty(PropertyName = UserIdentificationPropertyName)]
        [HtmlInput(Label = "Username or email")]
        [Storage]
        public string userIdentification;

        public const string PasswordPropertyName = "password";
        [ApiProperty(PropertyName = PasswordPropertyName)]
        [JsonProperty(PropertyName = PasswordPropertyName)]
        [HtmlInput(Label = "Password")]
        public string password;

        #region Validation of authorization paramters

        public const string AuthenticatedPropertyName = "authenticated";
        [ApiProperty(PropertyName = AuthenticatedPropertyName)]
        [JsonProperty(PropertyName = AuthenticatedPropertyName)]
        [Storage]
        public DateTime? authenticated;

        public const string TokenPropertyName = "token";
        [Storage]
        [JsonIgnore]
        public string token;

        public const string AuthorizationPropertyName = "state";
        [Storage]
        [JsonIgnore]
        public IRefOptional<Authorization> authorizationMaybe;

        public const string ClientPropertyName = "client";
        [ApiProperty(PropertyName = ClientPropertyName)]
        [JsonProperty(PropertyName = ClientPropertyName)]
        [Storage]
        public IRef<Client> client;

        public const string ValidationPropertyName = "validation";
        [ApiProperty(PropertyName = ValidationPropertyName)]
        [JsonProperty(PropertyName = ValidationPropertyName)]
        [Storage] // for auditing...?
        public string validation;

        #endregion

        //public const string AccountPropertyName = "account";
        //[HtmlLink(Label = "Create new account")]
        //[JsonIgnore]
        //public IRefOptional<Account> account;

        #endregion

        #region HTTP Methods

        [Unsecured("Login form HTML page - must be publicly accessible for users to authenticate")]
        [Api.HttpGet]
        public static async Task<IHttpResponse> GetAsync(
                [QueryParameter(Name = AuthenticationPropertyName)]IRef<Authentication> authenticationRef,
                [Accepts(Media = "text/html")]MediaTypeWithQualityHeaderValue accept,
            ContentTypeResponse<Authentication> onFound,
            HtmlResponse onHtmlWanted,
            NotFoundResponse onNotFound)
        {
            if (!accept.IsDefaultOrNull())
                return onHtmlWanted(Properties.Resources.loginHtml);
            return await authenticationRef.StorageGetAsync(
                (authentication) =>
                {
                    return onFound(authentication);
                },
                () => onNotFound());
        }

        [WorkflowStep(
            FlowName = Workflows.PasswordLoginCreateAccount.FlowName,
            Version = Workflows.PasswordLoginCreateAccount.Version,
            Step = 2.0,
            StepName = "Start Authentication Process",
            FollowRedirects = false)]
        [Unsecured("Initial authentication endpoint - creates authentication session before credentials are provided")]
        [Api.HttpGet]
        public static async Task<IHttpResponse> GetAsync(
                //[WorkflowNewId]
                //[WorkflowVariable(
                //    Workflows.PasswordLoginCreateAccount.Variables.State,
                //    AuthorizationPropertyName)]
                [OptionalQueryParameter(Name = AuthorizationPropertyName)]
                IRefOptional<Authorization> authorizationRefOptional,

                [WorkflowParameter(
                    Value = "d989b604-1e25-4d77-b79e-fe1c7d36f833",
                    Description = "Unique and static to each client (i.e. iOS or Web)")]
                [QueryParameter(Name = ClientPropertyName)]
                IRef<Client> clientRef,

                [WorkflowNewId(Description = "No idea what this does.")]
                [OptionalQueryParameter(Name = ValidationPropertyName)]
                string validation,

                IAuthApplication application, IProvideUrl urlHelper,
            //ContentTypeResponse<Authentication> onFound,

            [WorkflowVariable(
                Workflows.PasswordLoginCreateAccount.Variables.Authorization,
                Authentication.AuthenticationPropertyName)]
            [WorkflowVariableRedirectUrl(
                VariableName = Workflows.PasswordLoginCreateAccount.Variables.AuthorizationRedirect)]
            RedirectResponse onFound,

            ReferencedDocumentNotFoundResponse<Client> onInvalidClient)
        {
            return await await clientRef.StorageGetAsync(
                (client) =>
                {
                    var authentication = new Authentication
                    {
                        authenticationRef = SecureGuid.Generate().AsRef<Authentication>(),
                        authorizationMaybe = authorizationRefOptional,
                        client = clientRef,
                    };
                    return authentication.StorageCreateAsync(
                        (entity) =>
                        {
                            var location = urlHelper.GetLocation<Authentication>(
                                auth => auth.authenticationRef.AssignQueryValue(authentication.authenticationRef),
                                application);
                            return onFound(location);
                        });
                },
                () => onInvalidClient().AsTask());
        }

        public struct AuthorizationParameters
        {
            public IRef<Authentication> state;
            public string token;
        }

        [WorkflowStep(
            FlowName = Workflows.PasswordLoginCreateAccount.FlowName,
            Version = Workflows.PasswordLoginCreateAccount.Version,
            Step = 3.0,
            StepName = "Login")]
        [Unsecured("Password-based login endpoint - authentication is performed using username/password in request body, not bearer token")]
        [Api.HttpPatch]
        [HtmlAction(Label = "Login")]
        public static async Task<IHttpResponse> UpdateAsync(
                [WorkflowParameterFromVariable(
                    Value = Workflows.PasswordLoginCreateAccount.Variables.Authorization)]
                [UpdateId(Name = AuthenticationPropertyName)]
                IRef<Authentication> authenticationRef,

                [WorkflowParameter(Value = "true")]
                [OptionalQueryParameter(Name = "hold")]
                bool? hold,

                [WorkflowParameterFromVariable(
                    Value = Workflows.PasswordLoginCreateAccount.Variables.UserId)]
                [Property(Name = UserIdentificationPropertyName)]
                string userIdentification,

                [WorkflowParameterFromVariable(
                    Value = Workflows.PasswordLoginCreateAccount.Variables.Password)]
                [Property(Name = PasswordPropertyName)]
                string password,

                [WorkflowHeaderRequired("Accept", "application/json")]
                Microsoft.Net.Http.Headers.MediaTypeHeaderValue[] acceptsTypes,

                IHttpRequest httpRequest,
            RedirectResponse onUpdated,

            [WorkflowVariable(Workflows.PasswordLoginCreateAccount.Variables.State, AuthorizationPropertyName)]
            [WorkflowVariable2(Workflows.PasswordLoginCreateAccount.Variables.Token, "token")]
            ContentTypeResponse<AuthorizationParameters> onJsonPreferred,

            ContentTypeResponse<string> onHeldup,
            NotFoundResponse onNotFound,
            GeneralConflictResponse onInvalidPassword,
            ForbiddenResponse onOtherBrowser)
        {
            return await authenticationRef.StorageUpdateAsync(
                async (authentication, saveAsync) =>
                {
                    // Before anything is saved: an identity saved here can be redeemed by whoever
                    // completes the callback, so only the browser that started the sign-in may save one.
                    if (await RefusedForBrowserAsync(authentication, httpRequest))
                        return onOtherBrowser();
                    return await await CheckCredentialsAsync(userIdentification, password,
                        async (account) =>
                        {
                            authentication.userIdentification = userIdentification;
                            authentication.authenticated = DateTime.UtcNow;
                            // Only this response carries it: the redemption requires it.
                            authentication.token = SecureGuid.Generate().ToString("N");
                            await saveAsync(authentication);
                            var authorizationUrl = new Uri(httpRequest.RequestUri, $"/api/LoginRedirection?state={authentication.authenticationRef.id}&token={authentication.token}");

                            if (hold.HasValue && hold.Value)
                            {
                                if (acceptsTypes.Any(hdr => "application/json".Equals(hdr.MediaType.ToString(), StringComparison.OrdinalIgnoreCase)))
                                {
                                    var authorizationParameters = new AuthorizationParameters
                                    {
                                        state = authentication.authenticationRef,
                                        token = authentication.token,
                                    };
                                    return onJsonPreferred(authorizationParameters);
                                }
                                return onHeldup(authorizationUrl.AbsoluteUri);
                            }
                            return onUpdated(authorizationUrl);
                        },
                        why => onInvalidPassword(why).AsTask());
                },
                () => onNotFound());
        }

        /// <summary>
        /// Whether the form must refuse: its sign-in is bound to another browser
        /// (<see cref="SignInBrowserBinding.CheckBound"/>) and enforcement is on. A form with no
        /// sign-in behind it has nothing to check here; its callback is judged as unbound.
        /// </summary>
        private static Task<bool> RefusedForBrowserAsync(Authentication authentication, IHttpRequest request)
        {
            if (!authentication.authorizationMaybe.HasValue)
                return Task.FromResult(false);
            return authentication.authorizationMaybe.Ref.StorageGetAsync(
                authorization => SignInBrowserBinding.Report(
                    SignInBrowserBinding.CheckBound(authorization, request), CredentialProvider.IntegrationName),
                () => false);
        }

        /// <summary>
        /// Checks a username and password. A match whose stored hash is in an older format is
        /// stored again in the current one. An unknown username costs what a wrong password does
        /// and gets the same answer. Wrong passwords are limited per username, and checks per
        /// host (<see cref="PasswordAttempts"/>); past either, the password is not checked.
        /// </summary>
        public static async Task<TResult> CheckCredentialsAsync<TResult>(
                string userIdentification,
                string password,
            Func<Account, TResult> onValid,
            Func<string, TResult> onInvalidPassword)
        {
            var attemptsRef = PasswordAttempts.GetRef(userIdentification);
            var now = PasswordAttempts.UtcNow;
            var (hasFailures, waiting) = await PasswordAttempts.ReadAsync(attemptsRef, now);
            if (waiting || !PasswordAttempts.TryTakeHash())
                return onInvalidPassword(PasswordAttempts.TooManyAttempts);

            // The update only decides. A write conflict reruns it, so the caller's continuation
            // runs after it has committed, once.
            var (valid, account) = await userIdentification
                .MD5HashGuid()
                .AsRef<Account>()
                .StorageUpdateAsync<Account, (bool, Account)>(
                    async (account, saveAsync) =>
                    {
                        if (!account.IsPasswordValid(password, out var needsRehash))
                            return (false, account);
                        if (needsRehash)
                        {
                            account.password = Account.GeneratePasswordHash(account.userIdentification, password);
                            await saveAsync(account);
                        }
                        return (true, account);
                    },
                    () => (PasswordHash.Mismatch(password), default));

            if (!valid)
            {
                await PasswordAttempts.RecordFailureAsync(attemptsRef, now);
                return onInvalidPassword("Incorrect username or password.");
            }
            if (hasFailures)
                await PasswordAttempts.ClearAsync(attemptsRef);
            return onValid(account);
        }

        /// <summary>
        /// Forgets the wrong passwords given for <paramref name="userIdentification"/>, ending any
        /// wait. For a host that resets a password account's password itself.
        /// </summary>
        public static Task ClearAttemptsAsync(string userIdentification) =>
            PasswordAttempts.ClearAsync(PasswordAttempts.GetRef(userIdentification));

        #endregion

    }
}
