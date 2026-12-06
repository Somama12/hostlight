using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Options;

namespace Hostlight.Alerting;

/// <summary>
/// Server-side request forgery (SSRF) protection for Slack, Teams and webhook channels.
/// By default notifications may only go to public internet addresses: loopback, private,
/// link-local (including cloud metadata at 169.254.169.254), carrier-grade NAT, multicast and
/// reserved ranges are refused. Operators can allow internal targets explicitly with
/// <see cref="AlertingOptions.AllowedPrivateTargets"/> (CIDR ranges or host names).
/// The check runs on the address actually connected to (see <see cref="ConnectAsync"/>), so a
/// host name that resolves to a private address, or changes its answer between the check and
/// the request (DNS rebinding), is refused too.
/// </summary>
public sealed class OutboundTargetPolicy
{
    private static readonly IPNetwork[] Blocked =
    [
        IPNetwork.Parse("0.0.0.0/8"),        // "this" network
        IPNetwork.Parse("10.0.0.0/8"),       // private
        IPNetwork.Parse("100.64.0.0/10"),    // carrier-grade NAT
        IPNetwork.Parse("127.0.0.0/8"),      // loopback
        IPNetwork.Parse("169.254.0.0/16"),   // link-local, cloud metadata services
        IPNetwork.Parse("172.16.0.0/12"),    // private
        IPNetwork.Parse("192.0.0.0/24"),     // IETF protocol assignments
        IPNetwork.Parse("192.0.2.0/24"),     // documentation
        IPNetwork.Parse("192.88.99.0/24"),   // 6to4 relay (deprecated)
        IPNetwork.Parse("192.168.0.0/16"),   // private
        IPNetwork.Parse("198.18.0.0/15"),    // benchmarking
        IPNetwork.Parse("198.51.100.0/24"),  // documentation
        IPNetwork.Parse("203.0.113.0/24"),   // documentation
        IPNetwork.Parse("224.0.0.0/4"),      // multicast
        IPNetwork.Parse("240.0.0.0/4"),      // reserved, broadcast
        IPNetwork.Parse("::/128"),           // unspecified
        IPNetwork.Parse("::1/128"),          // loopback
        IPNetwork.Parse("100::/64"),         // discard
        IPNetwork.Parse("2001:db8::/32"),    // documentation
        IPNetwork.Parse("fc00::/7"),         // unique local
        IPNetwork.Parse("fe80::/10"),        // link-local
        IPNetwork.Parse("fec0::/10"),        // site-local (deprecated)
        IPNetwork.Parse("ff00::/8"),         // multicast
    ];

    private static readonly IPNetwork Nat64 = IPNetwork.Parse("64:ff9b::/96");
    private static readonly IPNetwork SixToFour = IPNetwork.Parse("2002::/16");

    private readonly List<IPNetwork> _allowedNetworks = [];
    private readonly HashSet<string> _allowedHosts = new(StringComparer.OrdinalIgnoreCase);

    public OutboundTargetPolicy(IOptions<AlertingOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        foreach (var raw in (options.Value.AllowedPrivateTargets ?? "").Split([',', ';', ' ', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var entry = raw.Trim();
            if (IPNetwork.TryParse(entry, out var net))
            {
                _allowedNetworks.Add(net);
            }
            else if (IPAddress.TryParse(entry, out var ip))
            {
                _allowedNetworks.Add(new IPNetwork(ip, ip.AddressFamily == AddressFamily.InterNetwork ? 32 : 128));
            }
            else if (Uri.CheckHostName(entry) == UriHostNameType.Dns)
            {
                _allowedHosts.Add(entry.TrimEnd('.'));
            }
            else
            {
                throw new InvalidOperationException($"Alerting:AllowedPrivateTargets: '{entry}' is not a CIDR range, IP address or host name.");
            }
        }
    }

    /// <summary>True when the address is loopback, private, link-local, reserved or otherwise not a public unicast address.</summary>
    public static bool IsNonPublic(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }
        else if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            // Addresses that embed an IPv4 address are judged by that address.
            var b = address.GetAddressBytes();
            if (Nat64.Contains(address))
            {
                return IsNonPublic(new IPAddress(b.AsSpan(12, 4)));
            }
            if (SixToFour.Contains(address))
            {
                return IsNonPublic(new IPAddress(b.AsSpan(2, 4)));
            }
            if (b.AsSpan(0, 12).IndexOfAnyExcept((byte)0) < 0)
            {
                return true; // IPv4-compatible (deprecated) and ::
            }
        }
        foreach (var net in Blocked)
        {
            if (net.BaseAddress.AddressFamily == address.AddressFamily && net.Contains(address))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>True when the operator allowed this host name or address explicitly.</summary>
    public bool IsAllowedPrivate(string host, IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (_allowedHosts.Contains(host.TrimEnd('.')))
        {
            return true;
        }
        var a = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return _allowedNetworks.Exists(n => n.BaseAddress.AddressFamily == a.AddressFamily && n.Contains(a));
    }

    /// <summary>
    /// Quick check when a channel is saved: refuses literal non-public addresses and names such as
    /// "localhost". Host names are checked again on every send, against what they resolve to then.
    /// </summary>
    public string? ValidateUrl(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            return "Remove the user name and password from the URL.";
        }
        var host = uri.IdnHost;
        if (IPAddress.TryParse(host.Trim('[', ']'), out var ip))
        {
            return IsNonPublic(ip) && !IsAllowedPrivate(host, ip) ? Refusal(uri.Host) : null;
        }
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            return _allowedHosts.Contains(host) ? null : Refusal(uri.Host);
        }
        return null;
    }

    public static string Refusal(string host) =>
        $"{host} is a private, loopback or link-local address. Hostlight only sends notifications to public addresses unless the " +
        "operator allows internal targets with HOSTLIGHT_ALLOWED_PRIVATE_TARGETS (Alerting:AllowedPrivateTargets).";

    /// <summary>
    /// ConnectCallback for the notification HttpClient: resolves the host, refuses non-public
    /// addresses that are not allowed, and connects to the address that was checked.
    /// </summary>
    public async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        var host = context.DnsEndPoint.Host;
        var port = context.DnsEndPoint.Port;
        IPAddress[] addresses = IPAddress.TryParse(host.Trim('[', ']'), out var literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        var permitted = addresses.Where(a => !IsNonPublic(a) || IsAllowedPrivate(host, a)).ToArray();
        if (permitted.Length == 0)
        {
            throw new HttpRequestException(addresses.Length == 0 ? $"{host} did not resolve to any address." : Refusal(host));
        }
        if (permitted.Length < addresses.Length)
        {
            // A name with both public and private answers is refused: it is either misconfigured or
            // an attempt to reach an internal service through a public-looking name.
            throw new HttpRequestException(Refusal(host));
        }
        Exception? last = null;
        foreach (var address in permitted)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, port), ct).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException ex)
            {
                socket.Dispose();
                last = ex;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
        throw new HttpRequestException($"Could not connect to {host}:{port}.", last);
    }
}
