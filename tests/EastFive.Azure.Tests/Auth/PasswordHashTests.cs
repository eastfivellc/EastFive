using System.Security.Cryptography;
using System.Text;

using Xunit;
using Xunit.Sdk;

using EastFive.Azure.Login;
using EastFive.Azure.Persistence.AzureStorageTables;

using LoginAccount = EastFive.Azure.Login.Account;

namespace EastFive.Azure.Tests.Auth;

/// <summary>
/// Password accounts store a salted PBKDF2-SHA256 hash. A hash in the older unsalted format, or
/// with fewer iterations, still signs in with the right password and is rewritten when it does.
/// Every check goes through <see cref="Authentication.CheckCredentialsAsync"/>, which both password
/// endpoints call, against Azurite.
/// </summary>
public class PasswordHashTests
{
    private const string Password = "correct horse battery staple";
    private const string CurrentPrefix = "pbkdf2-sha256$600000$";

    public PasswordHashTests()
    {
        TestConfiguration.Ensure();
    }

    [Fact]
    public void NewHashes_AreSaltedPbkdf2()
    {
        var user = NewUser();

        var first = LoginAccount.GeneratePasswordHash(user, Password);
        var second = LoginAccount.GeneratePasswordHash(user, Password);

        Assert.StartsWith(CurrentPrefix, first);
        Assert.NotEqual(first, second);
        Assert.DoesNotContain(Password, first);
    }

    [Fact]
    public async Task ANewHash_AcceptsOnlyTheRightPassword()
    {
        var user = await SeedAsync(account => LoginAccount.GeneratePasswordHash(account, Password));

        Assert.True(await CheckAsync(user, Password));
        Assert.False(await CheckAsync(user, Password + " "));
        Assert.False(await CheckAsync(user, null));
    }

    [Fact]
    public async Task ALegacyHash_SignsIn_AndIsRewritten()
    {
        var user = await SeedAsync(account => LegacyHash(account, Password));

        Assert.True(await CheckAsync(user, Password));

        Assert.StartsWith(CurrentPrefix, await StoredHashAsync(user));
        Assert.True(await CheckAsync(user, Password));
        Assert.False(await CheckAsync(user, "wrong"));
    }

    [Fact]
    public async Task ALegacyHash_WithTheWrongPassword_IsRefused_AndKept()
    {
        var user = await SeedAsync(account => LegacyHash(account, Password));

        Assert.False(await CheckAsync(user, "wrong"));

        Assert.Equal(LegacyHash(user, Password), await StoredHashAsync(user));
    }

    [Fact]
    public async Task AHashWithFewerIterations_SignsIn_AndIsRewritten()
    {
        var user = await SeedAsync(account => PasswordHash.Create(Password, iterations: 1_000));

        Assert.True(await CheckAsync(user, Password));

        Assert.StartsWith(CurrentPrefix, await StoredHashAsync(user));
    }

    [Theory]
    [InlineData("pbkdf2-sha256$600000$not-base64$also-not")]
    [InlineData("pbkdf2-sha256$lots$AAAA$AAAA")]
    [InlineData("pbkdf2-sha256$0$AAAAAAAAAAAAAAAAAAAAAA==$AAAA")]
    [InlineData("pbkdf2-sha256$600000")]
    [InlineData("")]
    public async Task AMalformedHash_IsRefused_WithoutThrowing(string stored)
    {
        var user = await SeedAsync(account => stored);

        Assert.False(await CheckAsync(user, Password));
    }

    [Fact]
    public async Task AnUnknownUser_AndAWrongPassword_GetTheSameAnswer()
    {
        var user = await SeedAsync(account => LoginAccount.GeneratePasswordHash(account, Password));

        var wrongPassword = await Authentication.CheckCredentialsAsync(user, "wrong",
            account => "valid", why => why);
        var unknownUser = await Authentication.CheckCredentialsAsync(NewUser(), Password,
            account => "valid", why => why);

        Assert.Equal(wrongPassword, unknownUser);
        Assert.NotEqual("valid", unknownUser);
    }

    #region Helpers

    private static string NewUser() => "pw-" + Guid.NewGuid().ToString("N");

    /// <summary>The format every hash had before salting: base64 SHA-256 of "user password".</summary>
    private static string LegacyHash(string user, string password) =>
        Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes($"{user} {password}")));

    private static async Task<string> SeedAsync(Func<string, string> hash)
    {
        var user = NewUser();
        var account = new LoginAccount
        {
            accountRef = LoginAccount.GetRef(user),
            userIdentification = user,
            password = hash(user),
        };
        Assert.True(await account.StorageCreateAsync(created => true, onAlreadyExists: () => false));
        return user;
    }

    private static Task<string> StoredHashAsync(string user) =>
        LoginAccount.GetRef(user).StorageGetAsync(
            account => account.password,
            () => throw new XunitException("The account is gone."));

    private static Task<bool> CheckAsync(string user, string? password) =>
        Authentication.CheckCredentialsAsync(user, password!, account => true, why => false);

    #endregion
}
