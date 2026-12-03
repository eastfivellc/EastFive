using EastFive.Api.Azure;
using EastFive.Azure.Auth;
using EastFive.Azure.Auth.CredentialProviders;
using EastFive.Azure.Persistence.AzureStorageTables;
using EastFive.Extensions;
using EastFive.Serialization;
using EastFive.Web.Configuration;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;

namespace EastFive.Azure.Login
{
    public class CredentialProvider : IProvideLogin, Auth.IProvideSession, IProvideLoginManagement,
        Auth.IBindSignInToBrowser, Auth.IProvideStoredParameters
    {
        public const string IntegrationName = "Login";

        /// <summary>
        /// Every sign-in finishes in the browser that started it (<see cref="Auth.SignInBrowserBinding"/>):
        /// the login page is the provider link, so another browser could otherwise open a sign-in
        /// someone else started and complete it with its own password.
        /// </summary>
        public bool RequiresBrowser(Auth.Authorization authorization) => true;
        public virtual string Method => IntegrationName;
        public Guid Id => System.Text.Encoding.UTF8.GetBytes(Method).MD5HashGuid();

        #region Initialization

        // For easy environment management
        public const string referrerKey = "referrer";

        // Authorization
        private const string tokenKey = "token";
        private const string stateKey = "state";
        public const string accountIdKey = "account_id";

        // API Access
        public const string accessTokenKey = "access_token";
        public const string refreshTokenKey = "refresh_token";

        private readonly Guid clientId;
        private readonly string clientSecret;

        public CredentialProvider(Guid clientKey, string clientSecret)
        {
            this.clientId = clientKey;
            this.clientSecret = clientSecret;
        }

        //[IntegrationName(IntegrationName)]
        //public static async Task<TResult> InitializeAsync<TResult>(
        //    Func<IProvideAuthorization, TResult> onProvideAuthorization,
        //    Func<TResult> onProvideNothing,
        //    Func<string, TResult> onFailure)
        //{
        //    return await LoadFromConfig(
        //        (provider) => onProvideAuthorization(provider),
        //        (why) => onFailure(why)).AsTask();
        //}

        #endregion

        #region IProvideAuthorization

        public async Task<TResult> RedeemTokenAsync<TResult>(IDictionary<string, string> tokenParameters,
            Func<IDictionary<string, string>, TResult> onSuccess,
            Func<Guid?, IDictionary<string, string>, TResult> onUnauthenticated,
            Func<string, TResult> onInvalidCredentials,
            Func<string, TResult> onCouldNotConnect,
            Func<string, TResult> onUnspecifiedConfiguration,
            Func<string, TResult> onFailure)
        {
            if (!tokenParameters.ContainsKey(CredentialProvider.tokenKey))
                return onInvalidCredentials($"Parameter with name [{CredentialProvider.tokenKey}] was not provided");
            var accessToken = tokenParameters[CredentialProvider.tokenKey];

            if (!tokenParameters.ContainsKey(CredentialProvider.stateKey))
                return onInvalidCredentials($"Parameter with name [{CredentialProvider.stateKey}] was not provided");
            var stateLookup = tokenParameters[CredentialProvider.stateKey];

            if (!Guid.TryParse(stateLookup, out var authenticationId))
                return onInvalidCredentials($"`stateLookup` is not a valid {typeof(Authentication).FullName}");

            try
            {
                // Checked and spent in one conditional write: of two redemptions of the same link,
                // only one finds the token. The write returns the callback to run instead of running
                // it: on a conflict the storage driver reruns this and keeps the rerun's answer, but
                // lets the first attempt finish too, so a callback run in here could run twice.
                var outcome = await authenticationId.AsRef<Authentication>().StorageUpdateAsync<Authentication, Func<TResult>>(
                        async (authentication, saveAsync) =>
                        {
                            var subject = authentication.userIdentification;
                            var state = authentication.authorizationMaybe.GetIdMaybeNullSafe();
                            var extraParams = new Dictionary<string, string>
                            {
                                {  CredentialProvider.accountIdKey, subject },
                                {  CredentialProvider.stateKey, state.HasValue? state.Value.ToString() : null },
                            };
                            if (!authentication.authenticated.HasValue)
                                return () => onUnauthenticated(default(Guid?), extraParams);
                            // Only the form submission that saved this identity got its token.
                            if (!TokenMatches(accessToken, authentication.token))
                                return () => onInvalidCredentials("The sign-in's token does not match.");
                            if (AuthorizationRedemption.UtcNow - authentication.authenticated.Value > CallbackWindow)
                                return () => onInvalidCredentials("The sign-in link has expired. Sign in again.");

                            // Spent: the same link cannot sign in again.
                            authentication.token = null;
                            await saveAsync(authentication);
                            return () => onSuccess(extraParams);
                        },
                        () => () => onInvalidCredentials($"`stateLookup` is not a valid {typeof(Authentication).FullName}"));
                return outcome();
            }
            catch (Exception ex)
            {
                return onCouldNotConnect(ex.Message);
            }
        }

        /// <summary>
        /// How long after the password is accepted (<see cref="Authentication.authenticated"/>) its
        /// sign-in link can be redeemed. The browser follows it within seconds.
        /// </summary>
        public static readonly TimeSpan CallbackWindow = TimeSpan.FromMinutes(5);

        /// <summary>
        /// The sign-in link's <c>token</c> and the full callback address (<c>referrer</c>) are not
        /// stored with the sign-in. Approval and linking re-read only <c>account_id</c>.
        /// </summary>
        public IDictionary<string, string> SelectStoredParameters(IDictionary<string, string> redemptionParameters)
            => (redemptionParameters ?? new Dictionary<string, string>())
                .Where(parameter => !StoredLinkKeys.Contains(parameter.Key, StringComparer.OrdinalIgnoreCase))
                .ToDictionary(parameter => parameter.Key, parameter => parameter.Value)
                .WithoutOAuthCredentials();

        private static readonly string[] StoredLinkKeys = new[] { tokenKey, referrerKey };

        private static bool TokenMatches(string presented, string stored) =>
            !string.IsNullOrEmpty(stored) && !string.IsNullOrEmpty(presented)
                && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                    System.Text.Encoding.UTF8.GetBytes(presented),
                    System.Text.Encoding.UTF8.GetBytes(stored));

                public TResult ParseCredentailParameters<TResult>(IDictionary<string, string> tokenParameters,
            Func<string, IRefOptional<Authorization>, TResult> onSuccess,
            Func<string, TResult> onFailure)
        {
            if (!tokenParameters.TryGetValue(CredentialProvider.accountIdKey, out string subject))
                return onFailure($"Parameter with name [{CredentialProvider.accountIdKey}] was not provided");

            var state = GetState();

            return onSuccess(subject, state);

            IRefOptional<Authorization> GetState()
            {
                if (!tokenParameters.TryGetValue(CredentialProvider.stateKey, out string stateValue))
                    return RefOptional<Authorization>.Empty();

                RefOptional<Authorization>.TryParse(stateValue, out IRefOptional<Authorization> stateId);
                return stateId;
            }
        }

        #endregion

        #region IProvideLogin

        public Type CallbackController => typeof(Redirection);

        public Uri GetLoginUrl(Guid state, Uri responseControllerLocation, Func<Type, Uri> controllerToLocation)
        {
            var baseLoginUrl = controllerToLocation(typeof(Authentication));
            var validation = state.ToByteArray().Concat(this.clientSecret.FromBase64String()).ToArray().MD5HashGuid();
            var url = new Uri(baseLoginUrl, 
                $"?{Authentication.AuthorizationPropertyName}={state}" + 
                $"&{Authentication.ClientPropertyName}={clientId}" + 
                $"&{Authentication.ValidationPropertyName}={validation}");
            return url;
        }

        public Uri GetLogoutUrl(Guid state, Uri responseControllerLocation, Func<Type, Uri> controllerToLocation)
        {
            return default(Uri);
        }

        public Uri GetSignupUrl(Guid state, Uri responseControllerLocation, Func<Type, Uri> controllerToLocation)
        {
            return default(Uri);
        }

        #endregion

        #region IProvideSession

        public Task<bool> SupportsSessionAsync(Auth.Session session)
        {
            return true.AsTask();
        }

        #endregion

        #region IProvideLoginManagement

        public Task<TResult> CreateAuthorizationAsync<TResult>(string displayName, string userId,
                bool isEmail, string secret, bool forceChange,
            Func<Guid, TResult> onSuccess,
            Func<Guid, TResult> usernameAlreadyInUse,
            Func<TResult> onPasswordInsufficent,
            Func<string, TResult> onServiceNotAvailable,
            Func<TResult> onServiceNotSupported,
            Func<string, TResult> onFailure)
        {
            throw new NotImplementedException();
        }

        public Task<TResult> GetAuthorizationAsync<TResult>(Guid loginId,
            Func<LoginInfo, TResult> onSuccess,
            Func<TResult> onNotFound,
            Func<string, TResult> onServiceNotAvailable,
            Func<TResult> onServiceNotSupported,
            Func<string, TResult> onFailure)
        {
            throw new NotImplementedException();
        }

        public Task<TResult> GetAllAuthorizationsAsync<TResult>(
            Func<LoginInfo[], TResult> onFound, Func<string, TResult> onServiceNotAvailable,
            Func<TResult> onServiceNotSupported, Func<string, TResult> onFailure)
        {
            throw new NotImplementedException();
        }

        public Task<TResult> UpdateAuthorizationAsync<TResult>(Guid loginId,
                string password, bool forceChange,
            Func<TResult> onSuccess, Func<string, TResult> onServiceNotAvailable,
            Func<TResult> onServiceNotSupported, Func<string, TResult> onFailure)
        {
            throw new NotImplementedException();
        }

        public async Task<TResult> DeleteAuthorizationAsync<TResult>(string userIdentification,
            Func<TResult> onSuccess,
            Func<string, TResult> onServiceNotAvailable,
            Func<TResult> onServiceNotSupported,
            Func<string, TResult> onFailure)
        {
            var accountRef = userIdentification
                .MD5HashGuid()
                .AsRef<Account>();
            return await accountRef.StorageDeleteAsync(
                discard => onSuccess(),
                onNotFound: () => onFailure("Account does not exists"));
        }

        #endregion

    }

    public class CredentialProviderAttribute : Attribute, IProvideLoginProvider
    {
        public Task<TResult> ProvideLoginProviderAsync<TResult>(
            Func<IProvideLogin, TResult> onLoaded,
            Func<string, TResult> onNotAvailable)
        {
            return EastFive.Configuration.ConfigurationLoader.LoadAsync<EastFive.Azure.Auth.EastFiveLoginConfiguration, TResult>(
                configuration => onLoaded(new CredentialProvider(configuration.ClientKey, configuration.ClientSecret.Reveal())),
                issue => onNotAvailable(issue.ToString()),
                issue => onNotAvailable(issue.ToString()),
                issue => onNotAvailable(issue.ToString()));
        }
    }
}
