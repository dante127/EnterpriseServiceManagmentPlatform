using System.Net;

namespace ServiceManagement.Api.Configuration;

/// <summary>
/// Forwarded-header configuration. Without this the API sees the ingress/proxy address
/// as the client IP, which collapses every caller into one rate-limit bucket and writes
/// the proxy's address into the audit trail.
///
/// The trusted-proxy list is deliberately explicit: forwarded headers are only honoured
/// when they arrive from a proxy listed in <c>KnownProxies</c> or a range listed in
/// <c>KnownNetworks</c>, so a client that spoofs <c>X-Forwarded-For</c> from the internet
/// is ignored.
/// </summary>
public static class ForwardedHeadersConfiguration
{
    public const string KnownProxiesSection = "ForwardedHeaders:KnownProxies";

    public const string KnownNetworksSection = "ForwardedHeaders:KnownNetworks";

    public const string ForwardLimitKey = "ForwardedHeaders:ForwardLimit";

    /// <summary>Number of proxies in front of the API that are allowed to append a hop.</summary>
    public const int DefaultForwardLimit = 1;

    /// <summary>
    /// Applies the configured proxies/networks to the options instance. Entries that are
    /// not valid IP addresses or CIDR ranges are ignored rather than silently widening
    /// trust, so a typo can only make the API *less* trusting, never more.
    /// </summary>
    public static Microsoft.AspNetCore.HttpOverrides.ForwardedHeadersOptions Apply(
        Microsoft.AspNetCore.HttpOverrides.ForwardedHeadersOptions options,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(configuration);

        options.ForwardedHeaders =
            Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor
            | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto;

        // Only trust the number of hops we actually expect: with more hops allowed a
        // client could append a forged entry that survives the proxy's own append.
        options.ForwardLimit = configuration.GetValue(ForwardLimitKey, DefaultForwardLimit);

        // The defaults (loopback) are kept: they are correct for a local reverse proxy.
        foreach (var proxy in configuration.GetSection(KnownProxiesSection).Get<string[]>() ?? [])
        {
            if (IPAddress.TryParse(proxy.Trim(), out var address))
            {
                options.KnownProxies.Add(address);
            }
        }

        foreach (var network in configuration.GetSection(KnownNetworksSection).Get<string[]>() ?? [])
        {
            if (TryParseNetwork(network, out var prefix, out var prefixLength))
            {
                // System.Net.IPNetwork: the type ForwardedHeadersOptions.KnownNetworks uses
                // since the ASP.NET Core-specific one was folded into the BCL.
                options.KnownNetworks.Add(new IPNetwork(prefix, prefixLength));
            }
        }

        return options;
    }

    /// <summary>Parses CIDR notation ("10.0.0.0/8") into an address and prefix length.</summary>
    public static bool TryParseNetwork(string? value, out IPAddress prefix, out int prefixLength)
    {
        prefix = IPAddress.None;
        prefixLength = 0;

        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var parts = value.Trim().Split('/');

        if (parts.Length != 2 ||
            !IPAddress.TryParse(parts[0], out var address) ||
            !int.TryParse(parts[1], out var length))
        {
            return false;
        }

        var maxLength = address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128;

        if (length < 0 || length > maxLength)
        {
            return false;
        }

        prefix = address;
        prefixLength = length;
        return true;
    }
}
