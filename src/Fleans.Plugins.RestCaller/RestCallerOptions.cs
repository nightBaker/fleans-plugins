namespace Fleans.Plugins.RestCaller;

/// <summary>
/// Where the REST caller may connect (<c>RestCaller</c> configuration section). A process
/// chooses the <c>url</c>, often from its variables, and gets the response back as a variable,
/// so the worker decides which targets are reachable at all.
/// </summary>
public sealed class RestCallerOptions
{
    public const string SectionName = "RestCaller";

    /// <summary>
    /// Hosts a <c>url</c> may name: exact names (<c>api.example.com</c>) or a suffix
    /// (<c>*.example.com</c>, which does not match <c>example.com</c> itself). Empty (default)
    /// allows any host; the address rules below still apply.
    /// </summary>
    public List<string> AllowedHosts { get; set; } = [];

    /// <summary>Allow loopback addresses (127.0.0.0/8, ::1) and the unspecified address. Default false.</summary>
    public bool AllowLoopback { get; set; }

    /// <summary>
    /// Allow link-local addresses (169.254.0.0/16, fe80::/10), where cloud providers serve
    /// instance metadata and credentials. Default false.
    /// </summary>
    public bool AllowLinkLocal { get; set; }

    /// <summary>
    /// Allow private networks (10.0.0.0/8, 172.16.0.0/12, 192.168.0.0/16, 100.64.0.0/10,
    /// fc00::/7). Default true: calling services inside the cluster is what most processes do.
    /// Turn it off, or set <see cref="AllowedHosts"/>, when process authors must not reach them.
    /// </summary>
    public bool AllowPrivateNetworks { get; set; } = true;
}
