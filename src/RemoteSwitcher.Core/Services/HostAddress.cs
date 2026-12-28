using System.Globalization;

namespace RemoteSwitcher.Core.Services;

/// <summary>Checks and tidies the address typed for a host.</summary>
public static class HostAddress
{
    /// <summary>
    /// Accepts a computer name, an IPv4 address or an IPv6 literal, optionally followed by a port
    /// ("name:port", "[v6]:port").
    /// </summary>
    /// <param name="host">The address alone: trimmed, without brackets or port.</param>
    /// <param name="port">The port typed along with the address, or null.</param>
    public static bool TryNormalize(string? input, out string host, out int? port)
    {
        host = string.Empty;
        port = null;

        string name = input?.Trim() ?? string.Empty;
        string? portText = null;
        bool bracketed = name.StartsWith('[');

        if (bracketed)
        {
            int close = name.IndexOf(']');
            if (close < 0) return false;

            string rest = name[(close + 1)..];
            if (rest.Length > 0)
            {
                if (rest[0] != ':') return false;
                portText = rest[1..];
            }
            name = name[1..close];
        }
        else
        {
            // One colon separates a port; an IPv6 literal has at least two
            int colon = name.IndexOf(':');
            if (colon >= 0 && colon == name.LastIndexOf(':'))
            {
                portText = name[(colon + 1)..];
                name = name[..colon];
            }
        }

        var type = Uri.CheckHostName(name);
        if (type == UriHostNameType.Unknown || (bracketed && type != UriHostNameType.IPv6)) return false;

        if (portText != null)
        {
            if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out int value)
                || value is <= 0 or > 65535)
            {
                return false;
            }
            port = value;
        }

        host = name;
        return true;
    }
}
