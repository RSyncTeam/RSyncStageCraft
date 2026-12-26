using System.Net;

namespace RSyncStageCraft.Core.Appearance;

/// <summary>One address policy for the control socket and appearance transfers.</summary>
public static class AppearanceEndpoint
{
    public const string ControlPath = "/rsc/v1/control";
    public const string AppearancePath = "/rsc/v1/appearance";

    public static Uri? TryDerive(string? endpoint)
    {
        var control = Control(endpoint);
        if (control is null)
            return null;
        var scheme = control.Scheme == "wss" ? "https" : "http";
        return Uri.TryCreate($"{scheme}://{control.Authority}{AppearancePath}/", UriKind.Absolute, out var result)
            ? result : null;
    }

    public static Uri? Control(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
            return null;
        var text = endpoint.Trim(' ');
        foreach (var c in text)
            if (c is '@' or '?' or '#' or '%' or '\\' || char.IsWhiteSpace(c) || char.IsControl(c))
                return null;

        // Inspect the original authority and path before Uri can collapse dot segments.
        var separator = text.IndexOf("://", StringComparison.Ordinal);
        if (separator is not (2 or 3))
            return null;
        var start = separator + 3;
        var slash = text.IndexOf('/', start);
        var path = slash < 0 ? "" : text[slash..];
        if (path is not ("" or "/" or ControlPath or ControlPath + "/"))
            return null;
        var authority = text[start..(slash < 0 ? text.Length : slash)];
        if (authority.Length == 0 || authority.EndsWith(':') ||
            !Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Port <= 0 ||
            uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6) ||
            !(uri.Scheme == "wss" || (uri.Scheme == "ws" && IsLoopbackHost(uri))))
            return null;
        if (uri.HostNameType == UriHostNameType.IPv4 &&
            !authority.Split(':')[0].Equals(uri.Host, StringComparison.Ordinal))
            return null; // No shorthand, octal or integer IP aliases.
        try
        {
            var host = uri.HostNameType == UriHostNameType.Dns ? uri.IdnHost : uri.Host;
            var port = uri.IsDefaultPort ? "" : ":" + uri.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return Uri.TryCreate($"{uri.Scheme}://{host}{port}{ControlPath}", UriKind.Absolute, out var result)
                && result.HostNameType == uri.HostNameType && result.Port == uri.Port ? result : null;
        }
        catch (UriFormatException)
        {
            return null;
        }
    }

    private static bool IsLoopbackHost(Uri uri)
    {
        if (uri.HostNameType == UriHostNameType.Dns)
            return string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase);
        return uri.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6 &&
            IPAddress.TryParse(uri.DnsSafeHost, out var address) && IPAddress.IsLoopback(address);
    }
}
