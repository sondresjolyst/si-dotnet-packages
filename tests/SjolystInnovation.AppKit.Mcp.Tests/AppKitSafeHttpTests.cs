using System.Net;
using System.Net.Sockets;
using Xunit;

namespace SjolystInnovation.AppKit.Mcp.Tests;

public class AppKitSafeHttpTests
{
    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("0.1.2.3")]
    [InlineData("10.0.0.1")]
    [InlineData("10.255.255.255")]
    [InlineData("100.64.0.1")]
    [InlineData("100.127.255.255")]
    [InlineData("127.0.0.1")]
    [InlineData("127.255.0.9")]
    [InlineData("169.254.0.1")]
    [InlineData("169.254.169.254")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.255")]
    [InlineData("192.0.0.8")]
    [InlineData("192.0.2.1")]
    [InlineData("192.88.99.1")]
    [InlineData("192.168.0.1")]
    [InlineData("192.168.255.255")]
    [InlineData("198.18.0.1")]
    [InlineData("198.19.255.255")]
    [InlineData("198.51.100.1")]
    [InlineData("203.0.113.1")]
    [InlineData("224.0.0.1")]
    [InlineData("239.255.255.250")]
    [InlineData("240.0.0.1")]
    [InlineData("255.255.255.255")]
    [InlineData("::")]
    [InlineData("::1")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("::ffff:10.0.0.1")]
    [InlineData("::ffff:192.168.1.1")]
    [InlineData("::127.0.0.1")]
    [InlineData("64:ff9b::a00:1")]
    [InlineData("64:ff9b:1::1")]
    [InlineData("64:ff9b:1::808:808")]
    [InlineData("64:ff9b:1:ffff::1")]
    [InlineData("2002:a00:1::1")]
    [InlineData("2002:7f00:1::1")]
    [InlineData("2001::1")]
    [InlineData("2001:db8::1")]
    [InlineData("fc00::1")]
    [InlineData("fd12:3456:789a::1")]
    [InlineData("fe80::1")]
    [InlineData("febf::1")]
    [InlineData("fec0::1")]
    [InlineData("ff02::1")]
    public void Refuses_non_public_addresses(string address)
    {
        Assert.False(AppKitSafeHttp.IsPublicAddress(IPAddress.Parse(address)));
    }

    [Theory]
    [InlineData("1.1.1.1")]
    [InlineData("8.8.8.8")]
    [InlineData("100.63.255.255")]
    [InlineData("100.128.0.0")]
    [InlineData("160.79.104.10")]
    [InlineData("172.15.255.255")]
    [InlineData("172.32.0.0")]
    [InlineData("192.167.255.255")]
    [InlineData("192.169.0.1")]
    [InlineData("223.255.255.254")]
    [InlineData("::ffff:8.8.8.8")]
    [InlineData("2002:808:808::1")]
    [InlineData("64:ff9b::808:808")]
    [InlineData("2606:4700:4700::1111")]
    [InlineData("2a00:1450:4001:80b::200e")]
    public void Accepts_public_addresses(string address)
    {
        Assert.True(AppKitSafeHttp.IsPublicAddress(IPAddress.Parse(address)));
    }

    [Fact]
    public void Refuses_a_scoped_link_local_address()
    {
        Assert.False(AppKitSafeHttp.IsPublicAddress(IPAddress.Parse("fe80::1%3")));
    }

    [Fact]
    public async Task The_connect_callback_refuses_a_name_that_resolves_to_a_private_address()
    {
        var callback = AppKitSafeHttp.CreateConnectCallback(
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("10.0.0.5"), IPAddress.Parse("::1") }));
        using var handler = new SocketsHttpHandler { ConnectCallback = callback, UseProxy = false };
        using var client = new HttpClient(handler);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(
            () => client.GetAsync(new Uri("http://rebind.example/"), TestContext.Current.CancellationToken));
        Assert.Contains("public", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_connect_callback_refuses_a_name_that_resolves_to_nothing()
    {
        var callback = AppKitSafeHttp.CreateConnectCallback((_, _) => Task.FromResult(Array.Empty<IPAddress>()));
        using var handler = new SocketsHttpHandler { ConnectCallback = callback, UseProxy = false };
        using var client = new HttpClient(handler);

        await Assert.ThrowsAsync<HttpRequestException>(
            () => client.GetAsync(new Uri("http://empty.example/"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task The_connect_callback_connects_only_to_the_public_addresses_it_resolved()
    {
        // A local listener stands in for a public host. The filter is bypassed for loopback only here,
        // to prove the callback connects to the vetted address and never re-resolves the name.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        string? resolvedName = null;
        var callback = AppKitSafeHttp.CreateConnectCallback(
            (name, _) =>
            {
                resolvedName = name;
                return Task.FromResult(new[] { IPAddress.Parse("10.0.0.1"), IPAddress.Loopback });
            },
            a => IPAddress.IsLoopback(a));
        using var handler = new SocketsHttpHandler { ConnectCallback = callback, UseProxy = false };
        using var client = new HttpClient(handler);

        var send = client.GetAsync(new Uri($"http://vetted.example:{port}/"), TestContext.Current.CancellationToken);
        using var accepted = await listener.AcceptTcpClientAsync(TestContext.Current.CancellationToken);

        Assert.Equal("vetted.example", resolvedName);
        Assert.Equal(IPAddress.Loopback, ((IPEndPoint)accepted.Client.RemoteEndPoint!).Address.MapToIPv4());
        accepted.Close();
        await Assert.ThrowsAnyAsync<Exception>(() => send);
    }
}
