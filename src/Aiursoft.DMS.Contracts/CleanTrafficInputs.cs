using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace Aiursoft.DMS.Contracts;

public sealed record CleanTrafficCidr(
    string CanonicalEntry,
    string CanonicalCidr,
    string RepresentativeIp,
    string Family,
    string SetName,
    int PrefixLength,
    byte[] NetworkBytes)
{
    public bool Contains(IPAddress address)
    {
        var expectedFamily = Family == "v4" ? AddressFamily.InterNetwork : AddressFamily.InterNetworkV6;
        if (address.AddressFamily != expectedFamily)
            return false;

        var candidate = address.GetAddressBytes();
        return CleanTrafficValidation.PrefixMatches(NetworkBytes, candidate, PrefixLength);
    }
}

public static class CleanTrafficValidation
{
    public const string Ipv4SetName = "ufw-blocklist-ipsum";
    public const string Ipv6SetName = "ufw-blocklist-ipsum-ipv6";
    public const string AfterInitPath = "/etc/ufw/after.init";
    public const string UpdateScriptPath = "/etc/cron.daily/auto-blacklist-update";
    public const int DefaultListLimit = 200;
    public const int MaximumListLimit = 2000;
    public const int MinimumIpv4BanPrefix = 16;
    public const int MinimumIpv6BanPrefix = 48;
    public const int MaximumIncidentLength = 128;

    private static readonly (string Name, byte[] Bytes, int Prefix)[] ProtectedIpv4Ranges =
    [
        ("0.0.0.0/8 (unspecified/current network)", [0, 0, 0, 0], 8),
        ("10.0.0.0/8 (RFC1918 private)", [10, 0, 0, 0], 8),
        ("100.64.0.0/10 (CGNAT/shared address space)", [100, 64, 0, 0], 10),
        ("127.0.0.0/8 (loopback)", [127, 0, 0, 0], 8),
        ("169.254.0.0/16 (link-local)", [169, 254, 0, 0], 16),
        ("172.16.0.0/12 (RFC1918 private)", [172, 16, 0, 0], 12),
        ("192.168.0.0/16 (RFC1918 private)", [192, 168, 0, 0], 16),
        ("224.0.0.0/4 (multicast)", [224, 0, 0, 0], 4),
        ("240.0.0.0/4 (reserved/broadcast)", [240, 0, 0, 0], 4)
    ];

    private static readonly (string Name, byte[] Bytes, int Prefix)[] ProtectedIpv6Ranges =
    [
        ("::/128 (unspecified)", IPAddress.IPv6None.GetAddressBytes(), 128),
        ("::1/128 (loopback)", IPAddress.IPv6Loopback.GetAddressBytes(), 128),
        ("fc00::/7 (unique local private)", IPAddress.Parse("fc00::").GetAddressBytes(), 7),
        ("fe80::/10 (link-local)", IPAddress.Parse("fe80::").GetAddressBytes(), 10),
        ("ff00::/8 (multicast)", IPAddress.Parse("ff00::").GetAddressBytes(), 8)
    ];

    public static CleanTrafficCidr ParseCidr(string value, bool enforceBanGuardrails)
    {
        if (string.IsNullOrWhiteSpace(value) || value != value.Trim() || value.Any(char.IsControl))
            throw new ArgumentException("CIDR or IP address must be a non-empty literal without surrounding spaces or control characters.");

        var parts = value.Split('/');
        if (parts.Length > 2)
            throw new ArgumentException($"Invalid CIDR or IP address '{value}'.");

        var ip = ParseStrictIp(parts[0], "CIDR or IP address");
        var isV4 = ip.AddressFamily == AddressFamily.InterNetwork;
        var maxPrefix = isV4 ? 32 : 128;
        int prefix;
        if (parts.Length == 1)
        {
            prefix = maxPrefix;
        }
        else if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out prefix) || prefix < 0 || prefix > maxPrefix)
        {
            throw new ArgumentException($"Prefix length in '{value}' must be an integer between 0 and {maxPrefix}.");
        }

        if (prefix == 0)
            throw new ArgumentException("Default-route prefixes (0.0.0.0/0 or ::/0) are not allowed.");

        var rawBytes = ip.GetAddressBytes();
        var maskedBytes = MaskBytes(rawBytes, prefix);
        if (!rawBytes.AsSpan().SequenceEqual(maskedBytes))
        {
            var suggested = new IPAddress(maskedBytes);
            throw new ArgumentException($"CIDR '{value}' has host bits set; use canonical network '{suggested}/{prefix}'.");
        }

        if (enforceBanGuardrails)
        {
            if (isV4 && prefix < MinimumIpv4BanPrefix)
                throw new ArgumentException($"IPv4 ban prefix must be /{MinimumIpv4BanPrefix} or narrower to prevent overly broad blocks.");
            if (!isV4 && prefix < MinimumIpv6BanPrefix)
                throw new ArgumentException($"IPv6 ban prefix must be /{MinimumIpv6BanPrefix} or narrower to prevent overly broad blocks.");

            var protectedRanges = isV4 ? ProtectedIpv4Ranges : ProtectedIpv6Ranges;
            foreach (var (name, rangeBytes, rangePrefix) in protectedRanges)
            {
                if (RangesOverlap(maskedBytes, prefix, rangeBytes, rangePrefix))
                    throw new ArgumentException($"Ban target '{value}' overlaps protected non-public range {name} and is rejected to prevent self-lockout.");
            }
        }

        var canonicalIp = new IPAddress(maskedBytes).ToString();
        var family = isV4 ? "v4" : "v6";
        var setName = isV4 ? Ipv4SetName : Ipv6SetName;
        var canonicalEntry = prefix == maxPrefix ? canonicalIp : $"{canonicalIp}/{prefix}";
        var canonicalCidr = $"{canonicalIp}/{prefix}";
        return new CleanTrafficCidr(canonicalEntry, canonicalCidr, canonicalIp, family, setName, prefix, maskedBytes);
    }

    public static bool TryParseCidrToken(string token, out CleanTrafficCidr? parsed)
    {
        try
        {
            parsed = ParseCidr(token, enforceBanGuardrails: false);
            return true;
        }
        catch (ArgumentException)
        {
            parsed = null;
            return false;
        }
    }

    public static (IPAddress Address, string CanonicalIp, string Family, string SetName) ParseSingleIp(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value != value.Trim() || value.Any(char.IsControl) || value.Contains('/'))
            throw new ArgumentException("IP address must be a single IPv4 or IPv6 literal without a CIDR suffix.");

        var ip = ParseStrictIp(value, "IP address");
        var isV4 = ip.AddressFamily == AddressFamily.InterNetwork;
        return (ip, ip.ToString(), isV4 ? "v4" : "v6", isV4 ? Ipv4SetName : Ipv6SetName);
    }

    public static string NormalizeFamily(string? value, bool allowAll)
    {
        if (string.IsNullOrWhiteSpace(value))
            return allowAll ? "all" : throw new ArgumentException("Family must be 'v4' or 'v6'.");

        var normalized = value.Trim().ToLowerInvariant();
        if (normalized is "v4" or "v6") return normalized;
        if (allowAll && normalized == "all") return "all";

        throw new ArgumentException(allowAll
            ? "Family must be 'v4', 'v6', or 'all'."
            : "Family must be 'v4' or 'v6'.");
    }

    public static string NormalizeSource(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "all";
        var normalized = value.Trim().ToLowerInvariant();
        if (normalized is "all" or "manual" or "upstream") return normalized;
        throw new ArgumentException("Source filter must be 'all', 'manual', or 'upstream'.");
    }

    public static string? ValidateIncident(string? value)
    {
        if (value == null) return null;
        var trimmed = value.Trim();
        if (trimmed.Length == 0 || trimmed.Length > MaximumIncidentLength || trimmed.Any(char.IsControl))
            throw new ArgumentException($"Incident reference must be between 1 and {MaximumIncidentLength} printable characters.");
        return trimmed;
    }

    internal static bool PrefixMatches(byte[] left, byte[] right, int prefixLength)
    {
        if (left.Length != right.Length) return false;
        var fullBytes = prefixLength / 8;
        for (var i = 0; i < fullBytes; i++)
        {
            if (left[i] != right[i]) return false;
        }

        var remainingBits = prefixLength % 8;
        if (remainingBits == 0) return true;
        var mask = (byte)(0xFF << (8 - remainingBits));
        return (left[fullBytes] & mask) == (right[fullBytes] & mask);
    }

    private static bool RangesOverlap(byte[] a, int prefixA, byte[] b, int prefixB) =>
        PrefixMatches(a, b, Math.Min(prefixA, prefixB));

    private static byte[] MaskBytes(byte[] bytes, int prefixLength)
    {
        var masked = new byte[bytes.Length];
        var fullBytes = prefixLength / 8;
        Array.Copy(bytes, masked, fullBytes);
        var remainingBits = prefixLength % 8;
        if (remainingBits > 0 && fullBytes < bytes.Length)
        {
            var mask = (byte)(0xFF << (8 - remainingBits));
            masked[fullBytes] = (byte)(bytes[fullBytes] & mask);
        }

        return masked;
    }

    private static IPAddress ParseStrictIp(string text, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new ArgumentException($"{fieldName} cannot be empty.");

        if (!text.Contains(':'))
        {
            var octets = text.Split('.');
            if (octets.Length != 4)
                throw new ArgumentException($"{fieldName} '{text}' must be a valid dotted-quad IPv4 address or IPv6 address.");
            var bytes = new byte[4];
            for (var i = 0; i < 4; i++)
            {
                if (octets[i].Length == 0 || (octets[i].Length > 1 && octets[i][0] == '0') ||
                    !byte.TryParse(octets[i], NumberStyles.None, CultureInfo.InvariantCulture, out bytes[i]))
                    throw new ArgumentException($"{fieldName} '{text}' must be a valid canonical IPv4 address.");
            }

            return new IPAddress(bytes);
        }

        if (text.Contains('%'))
            throw new ArgumentException($"Scoped IPv6 address '{text}' is not allowed.");

        if (!IPAddress.TryParse(text, out var parsed) || parsed.AddressFamily != AddressFamily.InterNetworkV6)
            throw new ArgumentException($"{fieldName} '{text}' is not a valid IPv6 address.");

        if (parsed.IsIPv4MappedToIPv6)
            throw new ArgumentException($"IPv4-mapped IPv6 address '{text}' is not allowed; specify an IPv4 address directly.");

        return parsed;
    }
}

public sealed record CleanTrafficListInput(
    string Family = "all",
    string? Contains = null,
    string? Source = null,
    int Limit = CleanTrafficValidation.DefaultListLimit)
{
    public void Validate()
    {
        var family = CleanTrafficValidation.NormalizeFamily(Family, allowAll: true);
        CleanTrafficValidation.NormalizeSource(Source);
        if (Contains != null)
        {
            var (_, _, ipFamily, _) = CleanTrafficValidation.ParseSingleIp(Contains);
            if (family != "all" && family != ipFamily)
                throw new ArgumentException($"--contains address family ({ipFamily}) conflicts with --family ({family}).");
        }

        if (Limit is < 1 or > CleanTrafficValidation.MaximumListLimit)
            throw new ArgumentException($"Limit must be between 1 and {CleanTrafficValidation.MaximumListLimit}.");
    }
}

public sealed record CleanTrafficTestInput(string Ip)
{
    public void Validate() => CleanTrafficValidation.ParseSingleIp(Ip);
}

public sealed record CleanTrafficBanInput(
    string Cidr,
    string? Incident = null,
    bool KillExisting = false)
{
    public void Validate()
    {
        CleanTrafficValidation.ParseCidr(Cidr, enforceBanGuardrails: true);
        CleanTrafficValidation.ValidateIncident(Incident);
    }
}

public sealed record CleanTrafficUnbanInput(string Cidr)
{
    public void Validate() => CleanTrafficValidation.ParseCidr(Cidr, enforceBanGuardrails: false);
}

public sealed record CleanTrafficFlushInput(string Set, string Confirm)
{
    public void Validate()
    {
        var set = CleanTrafficValidation.NormalizeFamily(Set, allowAll: true);
        if (string.IsNullOrWhiteSpace(Confirm) || !string.Equals(Confirm.Trim(), set, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"Confirmation mismatch: specify --confirm {set} to flush '{set}'.");
    }
}

public sealed record CleanTrafficInstallInput(bool SkipInitialRefresh = false)
{
    public void Validate()
    {
    }
}

public sealed record CleanTrafficUninstallInput(string Confirm)
{
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Confirm) ||
            !string.Equals(Confirm.Trim(), "uninstall", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Confirmation mismatch: specify --confirm uninstall to remove Clean Traffic.");
    }
}
