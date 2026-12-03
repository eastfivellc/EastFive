using EastFive.Azure.Spa;
using Xunit;

namespace EastFive.Azure.Tests.Spa;

/// <summary>
/// A SPA package's routePrefix claims a request only on a path-segment boundary:
/// a <c>/signin</c> package must not capture <c>/signing/...</c>, which belongs to
/// another app.
/// </summary>
public class SpaRoutePrefixTests
{
    private static Route RouteFor(string routePrefix) => new Route
    {
        routePrefix = routePrefix,
        contentPath = "dist",
        indexFile = "dist/index.html",
        defaultFile = "dist/index.html",
    };

    [Theory]
    [InlineData("/signin", "/signing")]
    [InlineData("/signin", "/signing/")]
    [InlineData("/signin", "/signing/x")]
    [InlineData("/signin", "/signin-old")]
    [InlineData("/signin", "/sign")]
    [InlineData("/signin", "/")]
    [InlineData("/admin", "/administration")]
    [InlineData("/admin/", "/administration")]
    public void Prefix_does_not_match_a_longer_segment(string routePrefix, string requestPath)
    {
        Assert.False(RouteFor(routePrefix).Matches(requestPath));
    }

    [Theory]
    [InlineData("/signin", "/signin")]
    [InlineData("/signin", "/signin/")]
    [InlineData("/signin", "/signin/assets/a.js")]
    [InlineData("/admin", "/admin")]
    [InlineData("/admin", "/admin/")]
    [InlineData("/admin", "/admin/patients")]
    [InlineData("/admin/", "/admin/")]
    [InlineData("/admin/", "/admin/patients")]
    [InlineData("/admin/", "/admin")]
    public void Prefix_matches_on_a_segment_boundary(string routePrefix, string requestPath)
    {
        Assert.True(RouteFor(routePrefix).Matches(requestPath));
    }

    [Theory]
    [InlineData("/signin", "/SignIn")]
    [InlineData("/signin", "/SIGNIN/assets/a.js")]
    [InlineData("/Admin", "/admin/patients")]
    public void Prefix_matching_is_case_insensitive(string routePrefix, string requestPath)
    {
        Assert.True(RouteFor(routePrefix).Matches(requestPath));
    }

    [Theory]
    [InlineData("/SIGNING")]
    [InlineData("/Signing/x")]
    public void Case_insensitivity_does_not_cross_the_boundary(string requestPath)
    {
        Assert.False(RouteFor("/signin").Matches(requestPath));
    }

    [Theory]
    [InlineData("/admin", "/admin", "dist/index.html")]
    [InlineData("/admin", "/admin/", "dist/index.html")]
    [InlineData("/admin", "/admin/assets/a.js", "dist/assets/a.js")]
    [InlineData("/admin/", "/admin", "dist/index.html")]
    [InlineData("/admin/", "/admin/", "dist/index.html")]
    public void ResolveRoute_handles_every_matched_path(
        string routePrefix, string requestPath, string expected)
    {
        Assert.Equal(expected, RouteFor(routePrefix).ResolveRoute(requestPath));
    }
}
