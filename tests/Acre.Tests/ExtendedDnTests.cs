using Acre.Directory;
using Xunit;

namespace Acre.Tests;

public class ExtendedDnTests
{
    [Fact]
    public void Parses_guid_sid_and_dn()
    {
        var parsed = AdDsConnector.ParseExtendedDn(
            "<GUID=0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0>;<SID=s-1-5-21-1-2-3-1104>;CN=Jane Doe,OU=Staff,DC=corp,DC=example");
        Assert.NotNull(parsed);
        Assert.Equal("0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0", parsed.Guid);
        Assert.Equal("S-1-5-21-1-2-3-1104", parsed.Sid);
        Assert.Equal("CN=Jane Doe,OU=Staff,DC=corp,DC=example", parsed.Dn);
    }

    [Fact]
    public void Sid_is_optional()
    {
        var parsed = AdDsConnector.ParseExtendedDn("<GUID=0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0>;CN=Group,DC=corp,DC=example");
        Assert.NotNull(parsed);
        Assert.Null(parsed.Sid);
        Assert.Equal("CN=Group,DC=corp,DC=example", parsed.Dn);
    }

    [Theory]
    [InlineData("CN=Plain,DC=corp,DC=example")]
    [InlineData("<GUID=00000000-0000-0000-0000-000000000000>;CN=x")]
    [InlineData("<GUID=not-a-guid>;CN=x")]
    public void Rejects_values_without_a_usable_guid(string value) => Assert.Null(AdDsConnector.ParseExtendedDn(value));
}
