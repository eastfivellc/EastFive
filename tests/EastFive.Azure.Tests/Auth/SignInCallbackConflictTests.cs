using System.Collections.Concurrent;

using Xunit;
using Xunit.Sdk;

using EastFive.Api;
using EastFive.Azure.Auth;
using EastFive.Azure.Persistence.AzureStorageTables;

[assembly: EastFive.Azure.Tests.Auth.ConflictTestLoginProvider]

namespace EastFive.Azure.Tests.Auth;

/// <summary>
/// A provider's callback updates its <see cref="Authorization"/>, which has an ETag. When another
/// writer saves the row while the callback is inside its update, the storage driver reruns the
/// update on a fresh read and keeps the rerun's answer, but lets the first attempt finish too.
/// The sign-in's response (the caller's continuation, which may create a session) must still run
/// once, and neither writer's change may be lost.
/// </summary>
/// <remarks>
/// No account provider is declared in this test domain, so every sign-in here is refused
/// (<see cref="StoredSignInTests"/>). The success path (<c>onRedirect</c>) is built the same way
/// but needs a domain-wide account provider, which would change other tests' outcomes.
/// </remarks>
public class SignInCallbackConflictTests
{
    private static readonly TimeSpan GateTimeout = TimeSpan.FromSeconds(30);
    private static readonly Uri LogoutReturn = new("https://app.example.com/signed-out");

    private static readonly IHttpRequest Callback =
        new EastFive.Api.HttpRequest(new Uri("https://app.example.com/auth/ConflictTestRedirect"));

    public SignInCallbackConflictTests() => TestConfiguration.Ensure();

    private static TaskCompletionSource NewGate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task ARefusedCallback_WhoseUpdateConflicts_IsRefusedOnce_AndKeepsBothChanges()
    {
        var authorizationRef = await SeedAsync();
        var refusals = 0;

        var (outcome, selections) = await WithCompetingWriteAsync(authorizationRef,
            () => Redirection.AuthenticationAsync(ConflictTestLogin.SignInMethod, CallbackValues(authorizationRef),
                    RoutedTestApplication.Shared, Callback, endpoints: null!, Callback.RequestUri,
                    RefOptional<Authorization>.Empty(),
                (uri, accountId, modifier) => "redirected",
                () => "not-found",
                why => "could-not-connect",
                why =>
                {
                    Interlocked.Increment(ref refusals);
                    return "refused";
                }));

        Assert.Equal(2, selections); // The conflict reran the update.
        Assert.Equal("refused", outcome);
        Assert.Equal(1, refusals);

        var stored = await StoredAsync(authorizationRef);
        Assert.Equal(LogoutReturn, stored.LocationLogoutReturn);
        Assert.Equal(authorizationRef.id.ToString(), stored.parameters[ConflictTestLogin.StateParameter]);
        Assert.False(stored.parameters.ContainsKey(ConflictTestLogin.SecretParameter),
            "The provider's stored-parameter selection was not applied.");
        Assert.False(stored.authorized);
    }

    /// <summary>
    /// Shaped like <c>Authorization.ReplayAsync</c>: the continuations return a task that does the
    /// caller's work (there, creating a session), so each invocation starts that work.
    /// </summary>
    [Fact]
    public async Task ACallbackWhoseContinuationStartsASession_StartsOneSession_WhenItsUpdateConflicts()
    {
        var authorizationRef = await SeedAsync();
        var sessionsStarted = 0;

        Task<string> StartSessionAsync(string outcome)
        {
            Interlocked.Increment(ref sessionsStarted);
            return Task.FromResult(outcome);
        }

        var (outcome, selections) = await WithCompetingWriteAsync(authorizationRef,
            async () => await await Redirection.AuthenticationAsync(ConflictTestLogin.SignInMethod,
                    CallbackValues(authorizationRef),
                    RoutedTestApplication.Shared, Callback, endpoints: null!, Callback.RequestUri,
                    RefOptional<Authorization>.Empty(),
                (uri, accountId, modifier) => StartSessionAsync("redirected"),
                () => Task.FromResult("not-found"),
                why => Task.FromResult("could-not-connect"),
                why => StartSessionAsync("refused")));

        Assert.Equal(2, selections);
        Assert.Equal("refused", outcome);
        Assert.Equal(1, sessionsStarted);
        Assert.Equal(LogoutReturn, (await StoredAsync(authorizationRef)).LocationLogoutReturn);
    }

    #region Helpers

    /// <summary>
    /// Runs <paramref name="signIn"/>, holding its update's first attempt (in
    /// <see cref="ConflictTestLogin.SelectStoredParameters"/>, before the save) while another writer
    /// sets <see cref="Authorization.LocationLogoutReturn"/>. Returns the outcome and how many
    /// times the update selected parameters.
    /// </summary>
    private static async Task<(string outcome, int selections)> WithCompetingWriteAsync(
        IRef<Authorization> authorizationRef, Func<Task<string>> signIn)
    {
        var inside = NewGate();
        var release = NewGate();
        var selections = 0;
        ConflictTestLogin.OnSelect[authorizationRef.id] = () =>
        {
            if (Interlocked.Increment(ref selections) != 1)
                return;
            inside.SetResult();
            // SelectStoredParameters is synchronous, so the first attempt blocks its thread here.
            release.Task.Wait(GateTimeout);
        };
        try
        {
            // On the thread pool: the first attempt blocks a thread while it is held.
            var signingIn = Task.Run(signIn);
            try
            {
                await inside.Task.WaitAsync(GateTimeout);
                Assert.True(await authorizationRef.StorageUpdateAsync<Authorization, bool>(
                    async (competing, save) =>
                    {
                        competing.LocationLogoutReturn = LogoutReturn;
                        await save(competing);
                        return true;
                    },
                    onNotFound: () => false));
            }
            finally
            {
                release.TrySetResult();
            }
            var outcome = await signingIn.WaitAsync(GateTimeout);
            return (outcome, selections);
        }
        finally
        {
            ConflictTestLogin.OnSelect.TryRemove(authorizationRef.id, out _);
        }
    }

    private static async Task<IRef<Authorization>> SeedAsync()
    {
        var authorization = new Authorization
        {
            authorizationRef = Guid.NewGuid().AsRef<Authorization>(),
            Method = ConflictTestLogin.MethodId.AsRef<Method>(),
            LocationAuthenticationReturn = new Uri("https://app.example.com/login"),
        };
        Assert.True(await authorization.StorageCreateAsync(created => true, onAlreadyExists: () => false));
        return authorization.authorizationRef;
    }

    private static Dictionary<string, string> CallbackValues(IRef<Authorization> authorization) => new()
    {
        [ConflictTestLogin.SubjectParameter] = "conflict-" + Guid.NewGuid().ToString("N"),
        [ConflictTestLogin.StateParameter] = authorization.id.ToString(),
        [ConflictTestLogin.SecretParameter] = "not-stored",
    };

    private static Task<Authorization> StoredAsync(IRef<Authorization> authorization) =>
        authorization.StorageGetAsync(
            stored => stored,
            () => throw new XunitException("The authorization was not stored."));

    #endregion
}

/// <summary>Registers <see cref="ConflictTestLogin"/> through the domain attribute scan.</summary>
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class ConflictTestLoginProviderAttribute : Attribute, IProvideLoginProvider
{
    public Task<TResult> ProvideLoginProviderAsync<TResult>(
        Func<IProvideLogin, TResult> onLoaded,
        Func<string, TResult> onNotAvailable) =>
        Task.FromResult(onLoaded(new ConflictTestLogin()));
}

/// <summary>
/// A login method whose callback names its authorization in <see cref="StateParameter"/> and which
/// stores every parameter but <see cref="SecretParameter"/>. Selecting runs inside the callback's
/// update, before its save; a hook in <see cref="OnSelect"/> for the authorization runs there.
/// Only <see cref="SignInCallbackConflictTests"/> signs in with it.
/// </summary>
public sealed class ConflictTestLogin : IProvideLogin, IProvideLoginUnlisted, IProvideStoredParameters
{
    public static readonly Guid MethodId = new("3e8d1f6a-7b2c-4a95-8d40-c15f9e2a7b68");
    public const string Name = "ConflictTestLogin";
    public const string SubjectParameter = "subject";
    public const string StateParameter = "state";
    public const string SecretParameter = "secret";

    public static readonly Method SignInMethod = new() { authenticationId = MethodId.AsRef<Method>(), name = Name };

    /// <summary>Runs inside <see cref="SelectStoredParameters"/> for the authorization it is keyed by.</summary>
    public static readonly ConcurrentDictionary<Guid, Action> OnSelect = new();

    public Type CallbackController => typeof(ConflictTestLogin);

    public Guid Id => MethodId;

    public string Method => Name;

    public Uri GetLoginUrl(Guid state, Uri responseControllerLocation, Func<Type, Uri> controllerToLocation) =>
        new($"https://login.example.test/conflict?state={state}");

    public Uri GetLogoutUrl(Guid state, Uri responseControllerLocation, Func<Type, Uri> controllerToLocation) =>
        new($"https://login.example.test/conflict/logout?state={state}");

    public Uri GetSignupUrl(Guid state, Uri responseControllerLocation, Func<Type, Uri> controllerToLocation) =>
        new($"https://login.example.test/conflict/signup?state={state}");

    public Task<TResult> RedeemTokenAsync<TResult>(IDictionary<string, string> responseParams,
        Func<IDictionary<string, string>, TResult> onSuccess,
        Func<Guid?, IDictionary<string, string>, TResult> onNotAuthenticated,
        Func<string, TResult> onInvalidToken,
        Func<string, TResult> onCouldNotConnect,
        Func<string, TResult> onUnspecifiedConfiguration,
        Func<string, TResult> onFailure) =>
        Task.FromResult(onSuccess(responseParams));

    public TResult ParseCredentailParameters<TResult>(IDictionary<string, string> responseParams,
        Func<string, IRefOptional<Authorization>, TResult> onSuccess,
        Func<string, TResult> onFailure)
    {
        if (responseParams is null || !responseParams.TryGetValue(SubjectParameter, out var subject))
            return onFailure("No subject.");
        return responseParams.TryGetValue(StateParameter, out var state) && Guid.TryParse(state, out var id)
            ? onSuccess(subject, id.AsRef<Authorization>().Optional())
            : onSuccess(subject, RefOptional<Authorization>.Empty());
    }

    public IDictionary<string, string> SelectStoredParameters(IDictionary<string, string> redemptionParameters)
    {
        if (redemptionParameters.TryGetValue(StateParameter, out var state)
                && Guid.TryParse(state, out var id)
                && OnSelect.TryGetValue(id, out var hook))
            hook();
        return redemptionParameters
            .Where(parameter => parameter.Key != SecretParameter)
            .ToDictionary(parameter => parameter.Key, parameter => parameter.Value);
    }
}
