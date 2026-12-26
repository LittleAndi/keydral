using System.Net;
using Keydral.API.Networking;

namespace Keydral.API.Tests;

public class ClientAddressTests
{
    [Theory]
    [InlineData(null, "unknown")]
    [InlineData("192.0.2.1", "192.0.2.1")]
    [InlineData("::ffff:192.0.2.1", "192.0.2.1")]
    [InlineData("2001:db8:1:2:3:4:5:6", "2001:db8:1:2::/64")]
    [InlineData("::1", "::/64")]
    [InlineData("64:ff9b::1:c000:201", "64:ff9b::/64")]
    [InlineData("fe80::1%3", "fe80::%3/64")]
    public void GetPartitionKey_IdentifiesClient(string? address, string expected)
    {
        var parsed = address == null ? null : IPAddress.Parse(address);

        Assert.Equal(expected, ClientAddress.GetPartitionKey(parsed));
    }
}
