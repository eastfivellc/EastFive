using System;
using System.Linq;

using Xunit;

using EastFive.Azure.Auth;

namespace EastFive.Azure.Tests.Auth;

/// <summary>
/// The telemetry event recorded when a sign-in redirect is chosen: a fixed name, with the
/// address's host and path as properties and never its query or fragment.
/// </summary>
public class RedirectSelectedEventTests
{
    private const string Marker = "a1b2c3d4-0000-4000-8000-000000000001";

    [Fact]
    public void Name_IsFixed()
        => Assert.DoesNotContain(":", Redirection.RedirectSelectedEventName);

    [Theory]
    [InlineData("https://app.example.com/admin/?request_id=" + Marker, "app.example.com", "/admin/")]
    [InlineData("https://app.example.com/signing?x=1&request_id=" + Marker + "#t", "app.example.com", "/signing")]
    [InlineData("http://localhost:5173/?request_id=" + Marker, "localhost", "/")]
    public void Properties_CarryHostAndPath_NotTheQuery(string address, string host, string path)
    {
        var properties = Redirection.RedirectSelectedEventProperties(new Uri(address));

        Assert.Equal(host, properties["host"]);
        Assert.Equal(path, properties["path"]);
        Assert.DoesNotContain(properties.Values, value => value.Contains(Marker));
    }

    [Fact]
    public void RelativeAddress_KeepsOnlyThePath()
    {
        var properties = Redirection.RedirectSelectedEventProperties(
            new Uri("/admin/?request_id=" + Marker + "#t", UriKind.Relative));

        Assert.Equal("/admin/", properties["path"]);
        Assert.False(properties.ContainsKey("host"));
        Assert.DoesNotContain(properties.Values, value => value.Contains(Marker));
    }
}
