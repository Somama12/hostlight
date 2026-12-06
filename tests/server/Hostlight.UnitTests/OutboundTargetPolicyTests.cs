using System.Net;
using System.Net.Sockets;
using Hostlight.Alerting;
using Microsoft.Extensions.Options;

namespace Hostlight.UnitTests;

public class OutboundTargetPolicyTests
{
    private static OutboundTargetPolicy Policy(string? allowed = null) =>
        new(Options.Create(new AlertingOptions { AllowedPrivateTargets = allowed }));

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("127.10.0.1")]
    [InlineData("10.1.2.3")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.255")]
    [InlineData("192.168.0.10")]
    [InlineData("169.254.169.254")]
    [InlineData("100.64.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("224.0.0.1")]
    [InlineData("255.255.255.255")]
    [InlineData("::1")]
    [InlineData("::")]
    [InlineData("fd00::1")]
    [InlineData("fe80::1")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("::ffff:169.254.169.254")]
    [InlineData("64:ff9b::a00:1")]   // NAT64 of 10.0.0.1
    [InlineData("2002:c0a8:101::1")] // 6to4 of 192.168.1.1
    [InlineData("::127.0.0.1")]      // IPv4-compatible
    public void Non_public_addresses_are_detected(string address) =>
        Assert.True(OutboundTargetPolicy.IsNonPublic(IPAddress.Parse(address)), address);

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("172.32.0.1")]
    [InlineData("100.128.0.1")]
    [InlineData("2606:4700:4700::1111")]
    [InlineData("::ffff:8.8.8.8")]
    [InlineData("64:ff9b::808:808")]
    public void Public_addresses_pass(string address) =>
        Assert.False(OutboundTargetPolicy.IsNonPublic(IPAddress.Parse(address)), address);

    [Theory]
    [InlineData("http://127.0.0.1/x")]
    [InlineData("http://localhost:8080/x")]
    [InlineData("http://api.localhost/x")]
    [InlineData("http://[::1]/x")]
    [InlineData("http://169.254.169.254/")]
    [InlineData("http://0x7f000001/")] // hex form of 127.0.0.1, normalised by Uri
    [InlineData("http://2130706433/")] // decimal form of 127.0.0.1
    [InlineData("https://u:p@hooks.example.com/x")]
    public void Saving_refuses_literal_private_targets(string url) =>
        Assert.NotNull(Policy().ValidateUrl(new Uri(url)));

    [Fact]
    public void Operator_allowlist_accepts_ranges_addresses_and_names()
    {
        var p = Policy("10.20.0.0/16, 192.168.1.5 ,chat.internal;localhost");
        Assert.Null(p.ValidateUrl(new Uri("http://10.20.9.9/x")));
        Assert.Null(p.ValidateUrl(new Uri("http://192.168.1.5/x")));
        Assert.Null(p.ValidateUrl(new Uri("http://localhost/x")));
        Assert.NotNull(p.ValidateUrl(new Uri("http://10.21.0.1/x")));
        Assert.NotNull(p.ValidateUrl(new Uri("http://192.168.1.6/x")));
        Assert.True(p.IsAllowedPrivate("chat.internal", IPAddress.Parse("10.0.0.1")));
        Assert.True(p.IsAllowedPrivate("x", IPAddress.Parse("::ffff:10.20.1.1")));
        Assert.False(p.IsAllowedPrivate("other.internal", IPAddress.Parse("10.0.0.1")));
    }

    [Fact]
    public void Invalid_allowlist_entries_stop_startup() =>
        Assert.Throws<InvalidOperationException>(() => Policy("10.0.0.0/99"));

    [Fact]
    public async Task Sending_to_a_name_that_resolves_to_loopback_is_refused_at_connect_time()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using var blocked = Client(Policy());
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => blocked.PostAsync(new Uri($"http://localhost:{port}/x"), null, TestContext.Current.CancellationToken));
        Assert.Contains("private, loopback or link-local", ex.ToString(), StringComparison.Ordinal);

        // Allowed by the operator: the connection is made (the listener accepts it, then the request times out).
        using var allowed = Client(Policy("127.0.0.1, ::1"));
        allowed.Timeout = TimeSpan.FromMilliseconds(500);
        var accept = listener.AcceptTcpClientAsync(TestContext.Current.CancellationToken).AsTask();
        await Assert.ThrowsAnyAsync<Exception>(() => allowed.PostAsync(new Uri($"http://127.0.0.1:{port}/x"), null, TestContext.Current.CancellationToken));
        using var accepted = await accept.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.True(accepted.Connected);
    }

    private static HttpClient Client(OutboundTargetPolicy p) =>
        new(new SocketsHttpHandler { ConnectCallback = p.ConnectAsync, UseProxy = false, AllowAutoRedirect = false });
}
