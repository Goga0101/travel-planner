using System.Net;
using Microsoft.AspNetCore.Http;
using TravelPlanner.API.Infrastructure;

namespace TravelPlanner.IntegrationTests;

/// <summary>Visitors reach the API through the Cloudflare tunnel (cloudflared → localhost).</summary>
public sealed class ClientAddressTests
{
    private static HttpContext Request(string remote, string? cfIp = null, string? cfRay = null)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(remote);
        if (cfIp is not null) context.Request.Headers["CF-Connecting-IP"] = cfIp;
        if (cfRay is not null) context.Request.Headers["CF-Ray"] = cfRay;
        return context;
    }

    [Fact]
    public void Tunnelled_Visitors_Get_Their_Own_Rate_Limit_Bucket()
    {
        Assert.Equal("203.0.113.7", ClientAddress.Key(Request("127.0.0.1", "203.0.113.7")));
        Assert.Equal("198.51.100.1", ClientAddress.Key(Request("::1", "198.51.100.1")));
        Assert.Equal("127.0.0.1", ClientAddress.Key(Request("127.0.0.1")));
        Assert.Equal("127.0.0.1", ClientAddress.Key(Request("127.0.0.1", "not-an-ip")));
    }

    [Fact]
    public void The_Cloudflare_Header_Is_Ignored_From_Other_Addresses()
    {
        // A direct caller could otherwise pick any bucket it likes.
        Assert.Equal("192.0.2.10", ClientAddress.Key(Request("192.0.2.10", "203.0.113.7")));
    }

    [Fact]
    public void Swagger_Is_Only_For_Direct_Local_Requests()
    {
        Assert.True(ClientAddress.IsDirectLocal(Request("127.0.0.1")));
        Assert.True(ClientAddress.IsDirectLocal(Request("::ffff:127.0.0.1")));
        Assert.False(ClientAddress.IsDirectLocal(Request("127.0.0.1", "203.0.113.7")));
        Assert.False(ClientAddress.IsDirectLocal(Request("127.0.0.1", cfRay: "8f1c2d3e4f5a6b7c-FRA")));
        Assert.False(ClientAddress.IsDirectLocal(Request("192.0.2.10")));
        Assert.False(ClientAddress.IsDirectLocal(new DefaultHttpContext()));
    }
}
