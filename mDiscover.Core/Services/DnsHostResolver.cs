using System.Net;
using System.Net.Sockets;
using mDiscover.Core.Common;
using mDiscover.Core.Extensions;
using mDiscover.Core.Models;

namespace mDiscover.Core.Services;

/// <summary>
/// Provides asynchronous DNS host resolution using BCL networking APIs with timeouts,
/// in-flight request coalescing, concurrency throttling, and typed failure reporting.
/// </summary>
public static class DnsHostResolver
{
    private const int MaxConcurrentHostLookups = 16;

    private static readonly SemaphoreSlim _lookupThrottle = new(MaxConcurrentHostLookups, MaxConcurrentHostLookups);
    private static readonly SingleFlight<string, HostResolutionResult> _hostLookups = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Asynchronously resolves IPv4 and IPv6 addresses for a target hostname.
    /// Concurrent requests for the same hostname share a single in-flight lookup.
    /// </summary>
    public static Task<HostResolutionResult> ResolveHostAddressesAsync(string hostName, CancellationToken ct = default)
    {
        if (!DnsSdNameValidator.TryNormalizeHostName(hostName, out var cleanHost))
        {
            return Task.FromResult(new HostResolutionResult([], [], ResolutionFailureReason.NoHostName, null));
        }

        return _hostLookups.RunAsync(
            cleanHost,
            () => ResolveHostAddressesCoreAsync(cleanHost),
            ct);
    }

    private static async Task<HostResolutionResult> ResolveHostAddressesCoreAsync(string cleanHost)
    {
        await _lookupThrottle.WaitAsync().ConfigureAwait(false);
        try
        {
            var ipv4 = new List<IPAddress>();
            var ipv6 = new List<IPAddress>();

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));

            var addresses = await Dns.GetHostAddressesAsync(cleanHost, cts.Token).ConfigureAwait(false);
            foreach (var addr in addresses)
            {
                if (!addr.IsValidHostAddress())
                    continue;

                if (addr.AddressFamily == AddressFamily.InterNetwork && !ipv4.Contains(addr))
                {
                    ipv4.Add(addr);
                }
                else if (addr.AddressFamily == AddressFamily.InterNetworkV6 && !ipv6.Contains(addr))
                {
                    ipv6.Add(addr);
                }
            }

            if (ipv4.Count > 0 || ipv6.Count > 0)
            {
                return new HostResolutionResult(ipv4, ipv6, ResolutionFailureReason.None, null);
            }

            return new HostResolutionResult([], [], ResolutionFailureReason.NoAddressesFound, null);
        }
        catch (OperationCanceledException)
        {
            return new HostResolutionResult([], [], ResolutionFailureReason.Timeout, null);
        }
        catch (Exception ex)
        {
            return new HostResolutionResult([], [], ResolutionFailureReason.DnsQueryFailed, ex.Message);
        }
        finally
        {
            _lookupThrottle.Release();
        }
    }
}
