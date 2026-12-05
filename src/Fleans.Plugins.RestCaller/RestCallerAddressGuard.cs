using System.Net;
using System.Net.Sockets;

namespace Fleans.Plugins.RestCaller;

/// <summary>A target the worker's <see cref="RestCallerOptions"/> do not allow.</summary>
internal sealed class RestCallerBlockedException(string message) : IOException(message);

/// <summary>
/// Applies <see cref="RestCallerOptions"/>: the host allow-list to the task's <c>url</c>, and the
/// address rules to the address the connection is actually opened to. The address is checked
/// after DNS resolution (<see cref="ConnectAsync"/>), so a name that resolves to a blocked
/// address is refused as well.
/// </summary>
internal sealed class RestCallerAddressGuard(RestCallerOptions options)
{
    /// <summary>Why <paramref name="uri"/> may not be called, or <c>null</c> when it may.</summary>
    public string? Rejection(Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            return $"url scheme '{uri.Scheme}' is not supported; use http or https";

        var host = uri.IdnHost;
        if (options.AllowedHosts.Count > 0 && !options.AllowedHosts.Any(allowed => Matches(allowed, host)))
            return $"host '{host}' is not in RestCaller:AllowedHosts";

        // An address literal needs no DNS: refuse it here with a clear message.
        return IPAddress.TryParse(uri.Host.Trim('[', ']'), out var address) ? Rejection(address) : null;
    }

    /// <summary>Why <paramref name="address"/> may not be connected to, or <c>null</c> when it may.</summary>
    public string? Rejection(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        if (!options.AllowLoopback && (IPAddress.IsLoopback(address) || IsUnspecified(address)))
            return $"address {address} is loopback (RestCaller:AllowLoopback is off)";
        if (!options.AllowLinkLocal && IsLinkLocal(address))
            return $"address {address} is link-local (RestCaller:AllowLinkLocal is off)";
        if (!options.AllowLinkLocal && MetadataAddresses.Contains(address))
            return $"address {address} is a cloud metadata service (RestCaller:AllowLinkLocal is off)";
        if (!options.AllowPrivateNetworks && IsPrivate(address))
            return $"address {address} is in a private network (RestCaller:AllowPrivateNetworks is off)";
        return null;
    }

    /// <summary>
    /// <see cref="SocketsHttpHandler.ConnectCallback"/>: resolves the host and connects only to an
    /// address the options allow. With an HTTP proxy configured the connection goes to the proxy,
    /// which then resolves the target itself; restrict targets on the proxy in that setup.
    /// </summary>
    public async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var endpoint = context.DnsEndPoint;
        var resolved = IPAddress.TryParse(endpoint.Host, out var literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(endpoint.Host, cancellationToken);

        var allowed = resolved.Where(a => Rejection(a) is null).ToArray();
        if (allowed.Length == 0)
        {
            throw new RestCallerBlockedException(resolved.Length == 0
                ? $"host '{endpoint.Host}' did not resolve to an address"
                : $"host '{endpoint.Host}': {Rejection(resolved[0])}");
        }

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(allowed, endpoint.Port, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static bool Matches(string allowed, string host)
    {
        allowed = allowed.Trim();
        return allowed.StartsWith("*.", StringComparison.Ordinal)
            ? host.EndsWith(allowed[1..], StringComparison.OrdinalIgnoreCase)
            : string.Equals(allowed, host, StringComparison.OrdinalIgnoreCase);
    }

    // Cloud metadata services that sit outside the link-local ranges, inside ranges that
    // AllowPrivateNetworks lets through by default: AWS over IPv6, Google Cloud over IPv6,
    // Alibaba Cloud, Oracle Cloud.
    private static readonly HashSet<IPAddress> MetadataAddresses =
    [
        IPAddress.Parse("fd00:ec2::254"),
        IPAddress.Parse("fd00:ec2::23"),
        IPAddress.Parse("fd20:ce::254"),
        IPAddress.Parse("100.100.100.200"),
        IPAddress.Parse("192.0.0.192"),
    ];

    private static bool IsUnspecified(IPAddress address) =>
        address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any);

    private static bool IsLinkLocal(IPAddress address)
    {
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return address.IsIPv6LinkLocal;
        var b = address.GetAddressBytes();
        return b[0] == 169 && b[1] == 254;
    }

    private static bool IsPrivate(IPAddress address)
    {
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return address.IsIPv6UniqueLocal || address.IsIPv6SiteLocal;
        var b = address.GetAddressBytes();
        return b[0] == 10
            || (b[0] == 172 && b[1] is >= 16 and <= 31)
            || (b[0] == 192 && b[1] == 168)
            || (b[0] == 100 && b[1] is >= 64 and <= 127);
    }
}
