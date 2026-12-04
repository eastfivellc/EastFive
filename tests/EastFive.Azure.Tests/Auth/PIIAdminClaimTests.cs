using System.Net;
using System.Net.Http;
using System.Security.Claims;

using Xunit;

using EastFive.Api;
using EastFive.Api.Tests.Harness;
using EastFive.Azure.Auth;
using EastFive.Azure.Tests.OAuth;

namespace EastFive.Azure.Tests.Auth;

/// <summary>
/// <c>[PIIAdminClaim]</c> admits the PII Admin role and, like every other role gate, a Super
/// Admin, who could grant itself the role anyway. Dispatched through the production pipeline.
/// </summary>
public class PIIAdminClaimTests : TestSession
{
    public PIIAdminClaimTests()
    {
        TestConfiguration.Ensure();
    }

    [Theory]
    [InlineData(EastFive.Api.Auth.ClaimValues.Roles.PIIAdminRole)]
    [InlineData(EastFive.Api.Auth.ClaimValues.Roles.SuperAdmin)]
    public async Task PIIAdminOrSuperAdmin_Passes(string role)
    {
        var capture = await DispatchAsync(RoleToken(role));

        Assert.Equal("onAllowed", capture.BranchName);
    }

    [Fact]
    public async Task AnyOtherRole_IsRefused()
    {
        var capture = await DispatchAsync(RoleToken("customerservice"));

        Assert.Null(capture.BranchName);
        Assert.Equal(HttpStatusCode.Forbidden, capture.Response!.StatusCode);
    }

    private Task<ResponseBranchCapture> DispatchAsync(string bearer)
    {
        var method = typeof(PIIAdminProbe).GetMethod(nameof(PIIAdminProbe.RequiresPIIAdmin))!;
        return DispatchRawAsync(method, OAuthRequests.Bare(HttpMethod.Get, "/api/pii-admin-probe", bearer));
    }

    private static string RoleToken(string role)
    {
        var scope = EastFive.Security.Tokens.TokenSigningConfiguration.WithScope(uri => uri);
        return EastFive.Api.Auth.JwtTools.CreateToken(
                Guid.NewGuid(), scope, TimeSpan.FromMinutes(5),
                new Dictionary<string, string> { [ClaimTypes.Role] = role },
            (token, issued) => token,
            missing => throw new InvalidOperationException($"Missing config {missing}"),
            (key, why) => throw new InvalidOperationException($"Invalid config {key}: {why}"));
    }
}

[FunctionViewController(Route = "pii-admin-probe")]
public static class PIIAdminProbe
{
    [HttpGet]
    [PIIAdminClaim]
    public static IHttpResponse RequiresPIIAdmin(NoContentResponse onAllowed) => onAllowed();
}
