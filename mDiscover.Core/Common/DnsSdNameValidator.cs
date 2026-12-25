namespace mDiscover.Core.Common;

/// <summary>
/// Validates and normalizes DNS-SD service types, instance paths, and host names
/// to prevent malformed or root-domain PTR records from triggering native DNS query failures.
/// </summary>
public static class DnsSdNameValidator
{
    private const int MaxDnsNameLength = 253;
    private const int MaxDnsLabelLength = 63;

    /// <summary>
    /// Validates and normalizes a DNS-SD service type (e.g., <c>_http._tcp</c>, <c>_http._tcp.local</c>,
    /// or subtype <c>_sub._http._tcp.local</c>). Rejects root-domain PTRs (such as <c>.</c>),
    /// malformed labels, control characters, and the meta-query name itself.
    /// </summary>
    public static bool TryNormalizeServiceType(string? rawServiceType, out string normalizedServiceType)
    {
        normalizedServiceType = string.Empty;

        if (string.IsNullOrWhiteSpace(rawServiceType))
        {
            return false;
        }

        var trimmed = rawServiceType.Trim().TrimEnd('.');
        if (trimmed.Length is 0 or > MaxDnsNameLength)
        {
            return false;
        }

        if (ContainsInvalidDnsChars(trimmed, allowSpaces: false))
        {
            return false;
        }

        var labels = trimmed.Split('.');
        if (labels.Length < 2)
        {
            return false;
        }

        for (var i = 0; i < labels.Length; i++)
        {
            if (labels[i].Length is 0 or > MaxDnsLabelLength)
            {
                return false;
            }
        }

        // Locate the transport protocol label (_tcp or _udp) from the right
        var protoIndex = -1;
        for (var i = labels.Length - 1; i >= 1; i--)
        {
            if (IsProtocolLabel(labels[i]))
            {
                protoIndex = i;
                break;
            }
        }

        if (protoIndex < 1)
        {
            return false;
        }

        // The service label immediately preceding _tcp/_udp must start with '_' and have a name
        var serviceLabel = labels[protoIndex - 1];
        if (serviceLabel.Length < 2 || serviceLabel[0] != '_')
        {
            return false;
        }

        // Ignore meta-query self-references (_services._dns-sd._udp)
        if (protoIndex >= 2 &&
            labels[protoIndex - 1].Equals("_dns-sd", StringComparison.OrdinalIgnoreCase) &&
            labels[protoIndex - 2].Equals("_services", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // If no domain suffix follows _tcp/_udp (e.g. "_http._tcp"), default to ".local"
        if (protoIndex == labels.Length - 1)
        {
            var withLocal = $"{trimmed}.local";
            if (withLocal.Length > MaxDnsNameLength)
            {
                return false;
            }

            normalizedServiceType = withLocal;
            return true;
        }

        normalizedServiceType = trimmed;
        return true;
    }

    /// <summary>
    /// Extracts the canonical base service type (e.g., <c>_usp-agt-mqtt._tcp.local</c>) when
    /// <paramref name="normalizedServiceType"/> represents a DNS-SD subtype (e.g., <c>_rrkSD02jpiAwI4Qh._usp-agt-mqtt._tcp.local</c>).
    /// Returns <see langword="false"/> if the input is already a base service type or invalid.
    /// </summary>
    public static bool TryExtractBaseServiceType(string? normalizedServiceType, out string baseServiceType)
    {
        baseServiceType = string.Empty;

        if (!TryNormalizeServiceType(normalizedServiceType, out var clean))
        {
            return false;
        }

        var labels = clean.Split('.');
        var protoIndex = -1;
        for (var i = labels.Length - 1; i >= 1; i--)
        {
            if (IsProtocolLabel(labels[i]))
            {
                protoIndex = i;
                break;
            }
        }

        // A subtype has at least one label before <service>.<_tcp|_udp>.<domain...>
        if (protoIndex < 2)
        {
            return false;
        }

        var domain = string.Join('.', labels[(protoIndex + 1)..]);
        var candidate = $"{labels[protoIndex - 1]}.{labels[protoIndex]}.{domain}";

        if (candidate.Equals(clean, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        baseServiceType = candidate;
        return true;
    }

    /// <summary>
    /// Validates a full DNS-SD instance path (e.g. <c>My Printer._ipp._tcp.local</c>).
    /// Allows spaces and punctuation in the instance name label per RFC 6763 Section 4.1.1,
    /// while rejecting root-domain records, control characters, and missing service/domain suffixes.
    /// </summary>
    public static bool IsValidInstancePath(string? rawInstancePath)
    {
        if (string.IsNullOrWhiteSpace(rawInstancePath))
        {
            return false;
        }

        var trimmed = rawInstancePath.Trim().TrimEnd('.');
        if (trimmed.Length is 0 or > MaxDnsNameLength)
        {
            return false;
        }

        if (ContainsInvalidDnsChars(trimmed, allowSpaces: true))
        {
            return false;
        }

        var labels = trimmed.Split('.');
        if (labels.Length < 4)
        {
            return false;
        }

        // Find the transport protocol label (_tcp or _udp) near the end
        var protoIndex = -1;
        for (var i = labels.Length - 2; i >= 2; i--)
        {
            if (IsProtocolLabel(labels[i]))
            {
                protoIndex = i;
                break;
            }
        }

        if (protoIndex < 2)
        {
            return false;
        }

        var serviceLabel = labels[protoIndex - 1];
        if (serviceLabel.Length < 2 || serviceLabel[0] != '_' || serviceLabel.Length > MaxDnsLabelLength)
        {
            return false;
        }

        // Validate domain labels after protocol
        for (var i = protoIndex + 1; i < labels.Length; i++)
        {
            if (labels[i].Length is 0 or > MaxDnsLabelLength || ContainsInvalidDnsChars(labels[i], allowSpaces: false))
            {
                return false;
            }
        }

        // Validate that there is a non-empty instance name before the service label
        var instancePart = string.Join('.', labels[..(protoIndex - 1)]);
        return !string.IsNullOrWhiteSpace(instancePart);
    }

    /// <summary>
    /// Validates and normalizes a DNS host name (e.g. <c>printer.local</c>) before querying A/AAAA records.
    /// </summary>
    public static bool TryNormalizeHostName(string? rawHostName, out string normalizedHostName)
    {
        normalizedHostName = string.Empty;

        if (string.IsNullOrWhiteSpace(rawHostName))
        {
            return false;
        }

        var trimmed = rawHostName.Trim().TrimEnd('.');
        if (trimmed.Length is 0 or > MaxDnsNameLength)
        {
            return false;
        }

        if (ContainsInvalidDnsChars(trimmed, allowSpaces: false))
        {
            return false;
        }

        var labels = trimmed.Split('.');
        for (var i = 0; i < labels.Length; i++)
        {
            if (labels[i].Length is 0 or > MaxDnsLabelLength)
            {
                return false;
            }
        }

        normalizedHostName = trimmed;
        return true;
    }

    private static bool IsProtocolLabel(string label)
        => label.Equals("_tcp", StringComparison.OrdinalIgnoreCase) ||
           label.Equals("_udp", StringComparison.OrdinalIgnoreCase);

    private static bool ContainsInvalidDnsChars(string value, bool allowSpaces)
    {
        foreach (var c in value)
        {
            if (c is < (char)0x20 or (char)0x7F)
            {
                return true;
            }

            if (!allowSpaces && char.IsWhiteSpace(c))
            {
                return true;
            }
        }

        return false;
    }
}
