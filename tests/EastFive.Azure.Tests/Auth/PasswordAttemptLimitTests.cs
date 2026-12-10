using Xunit;
using Xunit.Sdk;

using EastFive.Azure.Auth;
using EastFive.Azure.Login;
using EastFive.Azure.Persistence.AzureStorageTables;

using LoginAccount = EastFive.Azure.Login.Account;
using LoginEndpoints = EastFive.Azure.Login.Login;

namespace EastFive.Azure.Tests.Auth;

/// <summary>
/// Wrong passwords are limited per username: after five, the username waits a minute, doubling with
/// each further wrong password up to an hour, and a right password clears the count. Every check
/// also spends from an application-wide hash budget. While waiting, or over the budget, the password
/// is not checked. Every check goes through <see cref="Authentication.CheckCredentialsAsync"/>,
/// which both password endpoints call, against Azurite.
/// </summary>
public class PasswordAttemptLimitTests
{
    private const string Password = "correct horse battery staple";
    private const string Wrong = "wrong";
    private const string Incorrect = "Incorrect username or password.";

    private static readonly DateTime Start = new(2030, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    private DateTime now = Start;

    public PasswordAttemptLimitTests()
    {
        TestConfiguration.Ensure();
    }

    [Fact]
    public async Task FiveWrongPasswords_MakeTheUsernameWaitAMinute()
    {
        using var clock = PasswordAttempts.UseClock(() => now);
        var user = await SeedAsync();

        for (var attempt = 0; attempt < 5; attempt++)
            Assert.Equal(Incorrect, await CheckAsync(user, Wrong));

        Assert.Equal(PasswordAttempts.TooManyAttempts, await CheckAsync(user, Password));
        now = Start.AddSeconds(59);
        Assert.Equal(PasswordAttempts.TooManyAttempts, await CheckAsync(user, Password));
        now = Start.AddSeconds(61);
        Assert.Equal("valid", await CheckAsync(user, Password));
    }

    [Fact]
    public async Task EachFurtherWrongPassword_DoublesTheWait()
    {
        using var clock = PasswordAttempts.UseClock(() => now);
        var user = await SeedAsync();
        for (var attempt = 0; attempt < 5; attempt++)
            await CheckAsync(user, Wrong);

        now = Start.AddMinutes(1).AddSeconds(1);
        Assert.Equal(Incorrect, await CheckAsync(user, Wrong));
        var sixth = now;

        now = sixth.AddMinutes(2).AddSeconds(-1);
        Assert.Equal(PasswordAttempts.TooManyAttempts, await CheckAsync(user, Password));
        now = sixth.AddMinutes(2).AddSeconds(1);
        Assert.Equal("valid", await CheckAsync(user, Password));
    }

    [Fact]
    public async Task TheWait_StopsGrowingAtAnHour()
    {
        using var clock = PasswordAttempts.UseClock(() => now);
        var user = await SeedAsync();
        await SeedAttemptsAsync(user, failures: 30, lastFailure: Start.AddHours(-2));

        Assert.Equal(Incorrect, await CheckAsync(user, Wrong));

        now = Start.AddMinutes(59);
        Assert.Equal(PasswordAttempts.TooManyAttempts, await CheckAsync(user, Password));
        now = Start.AddMinutes(61);
        Assert.Equal("valid", await CheckAsync(user, Password));
    }

    [Fact]
    public async Task ARightPassword_ClearsTheCount()
    {
        using var clock = PasswordAttempts.UseClock(() => now);
        var user = await SeedAsync();

        for (var attempt = 0; attempt < 4; attempt++)
            await CheckAsync(user, Wrong);
        Assert.Equal("valid", await CheckAsync(user, Password));
        for (var attempt = 0; attempt < 4; attempt++)
            Assert.Equal(Incorrect, await CheckAsync(user, Wrong));

        Assert.Equal("valid", await CheckAsync(user, Password));
    }

    [Fact]
    public async Task WrongPasswords_AreForgottenADayLater()
    {
        using var clock = PasswordAttempts.UseClock(() => now);
        var user = await SeedAsync();
        for (var attempt = 0; attempt < 4; attempt++)
            await CheckAsync(user, Wrong);

        now = Start.AddHours(25);
        Assert.Equal(Incorrect, await CheckAsync(user, Wrong));

        Assert.Equal("valid", await CheckAsync(user, Password));
    }

    [Fact]
    public async Task AnUnknownUsername_IsLimitedTheSameWay()
    {
        using var clock = PasswordAttempts.UseClock(() => now);
        var unknown = "pw-" + Guid.NewGuid().ToString("N");

        for (var attempt = 0; attempt < 5; attempt++)
            Assert.Equal(Incorrect, await CheckAsync(unknown, Wrong));

        Assert.Equal(PasswordAttempts.TooManyAttempts, await CheckAsync(unknown, Password));
    }

    [Fact]
    public async Task ClearingTheAttempts_EndsTheWait()
    {
        using var clock = PasswordAttempts.UseClock(() => now);
        var user = await SeedAsync();
        for (var attempt = 0; attempt < 5; attempt++)
            await CheckAsync(user, Wrong);

        await Authentication.ClearAttemptsAsync(user);

        Assert.Equal("valid", await CheckAsync(user, Password));
    }

    [Fact]
    public async Task ASuperAdminPasswordChange_EndsTheWait()
    {
        using var clock = PasswordAttempts.UseClock(() => now);
        var user = await SeedAsync();
        for (var attempt = 0; attempt < 5; attempt++)
            await CheckAsync(user, Wrong);

        await LoginAccount.Update(LoginAccount.GetRef(user), "a new password",
            onUpdated: () => null!,
            onNotFound: () => throw new XunitException("The account is gone."));

        Assert.Equal("valid", await CheckAsync(user, "a new password"));
    }

    [Fact]
    public async Task ASuperAdminCreatingTheAccount_EndsTheWait()
    {
        using var clock = PasswordAttempts.UseClock(() => now);
        var user = "pw-" + Guid.NewGuid().ToString("N");
        for (var attempt = 0; attempt < 5; attempt++)
            await CheckAsync(user, Wrong);

        await LoginAccount.UpdateAsync(user, Password,
            onCreated: () => null!,
            onUsernameAlreadyTaken: () => throw new XunitException("The username was taken."),
            onInvalidPassword: why => throw new XunitException(why));

        Assert.Equal("valid", await CheckAsync(user, Password));
    }

    [Fact]
    public async Task OverTheHashBudget_ThePasswordIsNotChecked_NorCounted()
    {
        using var clock = PasswordAttempts.UseClock(() => now);
        using var budget = PasswordAttempts.UseHashBudget(hashesPerSecond: 1);
        var user = await SeedAsync();

        for (var attempt = 0; attempt < PasswordAttempts.BurstSeconds; attempt++)
            Assert.Equal(Incorrect, await CheckAsync("pw-" + Guid.NewGuid().ToString("N"), Wrong));

        Assert.Equal(PasswordAttempts.TooManyAttempts, await CheckAsync(user, Password));
        for (var attempt = 0; attempt < 10; attempt++)
            Assert.Equal(PasswordAttempts.TooManyAttempts, await CheckAsync(user, Wrong));

        now = Start.AddSeconds(1);
        Assert.Equal("valid", await CheckAsync(user, Password));
        Assert.Equal(PasswordAttempts.TooManyAttempts, await CheckAsync(user, Password));
    }

    [Fact]
    public async Task ConcurrentWrongPasswords_AreLimitedTheSame()
    {
        using var clock = PasswordAttempts.UseClock(() => now);
        var user = await SeedAsync();

        var answers = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => CheckAsync(user, Wrong)));

        Assert.Equal(5, answers.Count(answer => answer == Incorrect));
        Assert.Equal(7, answers.Count(answer => answer == PasswordAttempts.TooManyAttempts));
        Assert.Equal(PasswordAttempts.TooManyAttempts, await CheckAsync(user, Password));
    }

    [Fact]
    public async Task ABudgetUnderOneCheckInTenSeconds_StillAdmitsOneAtItsRate()
    {
        using var clock = PasswordAttempts.UseClock(() => now);
        using var budget = PasswordAttempts.UseHashBudget(hashesPerSecond: 0.05);
        var user = await SeedAsync();

        Assert.Equal("valid", await CheckAsync(user, Password));
        Assert.Equal(PasswordAttempts.TooManyAttempts, await CheckAsync(user, Password));

        now = Start.AddSeconds(20);
        Assert.Equal("valid", await CheckAsync(user, Password));
    }

    [Theory]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NaN)]
    public async Task ANonFiniteBudget_IsTheDefault(double hashesPerSecond)
    {
        using var clock = PasswordAttempts.UseClock(() => now);
        using var budget = PasswordAttempts.UseHashBudget(hashesPerSecond);
        var burst = (int)(SessionServerConfiguration.DefaultPasswordChecksPerSecond * PasswordAttempts.BurstSeconds);

        for (var attempt = 0; attempt < burst; attempt++)
            Assert.Equal(Incorrect, await CheckAsync("pw-" + Guid.NewGuid().ToString("N"), Wrong));

        Assert.Equal(PasswordAttempts.TooManyAttempts, await CheckAsync("pw-" + Guid.NewGuid().ToString("N"), Wrong));
    }

    [Fact]
    public async Task AWaitingUsername_SpendsNoBudget()
    {
        using var clock = PasswordAttempts.UseClock(() => now);
        using var budget = PasswordAttempts.UseHashBudget(hashesPerSecond: 1);
        var waiting = await SeedAsync();
        var other = await SeedAsync();
        for (var attempt = 0; attempt < 5; attempt++)
            await CheckAsync(waiting, Wrong);

        for (var attempt = 0; attempt < PasswordAttempts.BurstSeconds; attempt++)
            Assert.Equal(PasswordAttempts.TooManyAttempts, await CheckAsync(waiting, Password));

        Assert.Equal("valid", await CheckAsync(other, Password));
    }

    [Fact]
    public async Task OverTheHashBudget_PublicAccountCreationIsRefused()
    {
        using var clock = PasswordAttempts.UseClock(() => now);
        using var budget = PasswordAttempts.UseHashBudget(hashesPerSecond: 1);
        for (var attempt = 0; attempt < PasswordAttempts.BurstSeconds; attempt++)
            await CheckAsync("pw-" + Guid.NewGuid().ToString("N"), Wrong);
        var user = "pw-" + Guid.NewGuid().ToString("N");

        var refusal = default(string);
        await LoginEndpoints.CreateAccountAsync(user, Password, RoutedTestApplication.Shared, null!,
            onCreated: (_, _) => throw new XunitException("The account was created."),
            onUsernameAlreadyTaken: () => throw new XunitException("The username was taken."),
            onInvalidPassword: why => { refusal = why; return null!; });

        Assert.Equal(PasswordAttempts.TooManyAttempts, refusal);
        Assert.False(await LoginAccount.GetRef(user).StorageGetAsync(_ => true, () => false));
    }

    #region Helpers

    private static async Task<string> SeedAsync()
    {
        var user = "pw-" + Guid.NewGuid().ToString("N");
        var account = new LoginAccount
        {
            accountRef = LoginAccount.GetRef(user),
            userIdentification = user,
            // Fewer iterations keep a test's dozen checks quick; the check rewrites it on success.
            password = PasswordHash.Create(Password, iterations: 1_000),
        };
        Assert.True(await account.StorageCreateAsync(created => true, onAlreadyExists: () => false));
        return user;
    }

    private static async Task SeedAttemptsAsync(string user, int failures, DateTime lastFailure)
    {
        var attempts = new PasswordAttempts
        {
            attemptsRef = PasswordAttempts.GetRef(user),
            failures = failures,
            lastFailure = lastFailure,
        };
        Assert.True(await attempts.StorageCreateAsync(created => true, onAlreadyExists: () => false));
    }

    private static Task<string> CheckAsync(string user, string password) =>
        Authentication.CheckCredentialsAsync(user, password, account => "valid", why => why);

    #endregion
}
