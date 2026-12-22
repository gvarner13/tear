using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace Tear.Host;

/// <summary>
/// Where a host dials tear: a loopback TCP address (<c>127.0.0.1:9000</c>, <c>tcp://localhost:9000</c>,
/// <c>[::1]:9000</c>) or a Unix socket's path.
/// </summary>
public abstract record HostTarget
{
    private HostTarget()
    {
    }

    /// <summary>A loopback TCP address.</summary>
    public sealed record Tcp(IPEndPoint Address) : HostTarget;

    /// <summary>A Unix socket.</summary>
    public sealed record Unix(string Path) : HostTarget;

    /// <summary>
    /// Reads a target as tear's <c>--listen</c> writes it. A value with a path separator, or one
    /// that starts with <c>.</c> or <c>~</c>, is a Unix socket's path.
    /// </summary>
    /// <exception cref="FormatException">The value is neither, or isn't a loopback address.</exception>
    public static HostTarget Parse(string value)
    {
        const string scheme = "tcp://";
        var text = value.Trim();
        var tcp = text.StartsWith(scheme, StringComparison.OrdinalIgnoreCase);
        if (text.StartsWith("unix://", StringComparison.Ordinal) && text.Length > 7)
        {
            return new Unix(text[7..]);
        }

        var rest = tcp ? text[scheme.Length..] : text;
        rest = rest.EndsWith('/') ? rest[..^1] : rest;
        if (rest.Length == 0)
        {
            throw new FormatException($"\"{value}\" is not a TCP address or a socket path");
        }

        var colon = rest.LastIndexOf(':');
        var port = colon < 0 ? "" : rest[(colon + 1)..];
        var isPath = rest[0] is '.' or '~' || rest.Contains('/') || rest.Contains('\\');
        if (!tcp && (isPath || colon <= 0 || port.Length == 0 || !port.All(char.IsAsciiDigit)))
        {
            return new Unix(text);
        }

        var host = colon < 0 ? rest : rest[..colon];
        host = host.StartsWith('[') && host.EndsWith(']') ? host[1..^1] : host;
        host = host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ? "127.0.0.1" : host;
        if (!ushort.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            || !IPAddress.TryParse(host, out var address)
            || (address.AddressFamily == AddressFamily.InterNetwork && host.Count(c => c == '.') != 3))
        {
            throw new FormatException($"\"{value}\" is not a TCP address");
        }

        return IPAddress.IsLoopback(address)
            ? new Tcp(new IPEndPoint(address, number))
            : throw new FormatException($"\"{value}\": a host dials a loopback address only");
    }
}
