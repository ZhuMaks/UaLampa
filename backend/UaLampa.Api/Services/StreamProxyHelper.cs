using System.Net;
using System.Net.Sockets;
using UaLampa.Api.Models;

namespace UaLampa.Api.Services;

public static class StreamProxyHelper
{
    public static string BuildBaseUrl(HttpContext context, string? configuredBaseUrl)
    {
        if (!string.IsNullOrWhiteSpace(configuredBaseUrl))
        {
            return configuredBaseUrl.TrimEnd('/');
        }

        string? forwardedProto = context.Request.Headers["X-Forwarded-Proto"].FirstOrDefault();
        string scheme;
        if (!string.IsNullOrWhiteSpace(forwardedProto))
        {
            scheme = forwardedProto;
        }
        else
        {
            scheme = context.Request.Scheme;
        }

        return $"{scheme}://{context.Request.Host}";
    }

    public static PublicStreamItem ToPublic(StreamItem item, string proxyBase)
    {
        if (!item.NeedsProxy)
        {
            return new PublicStreamItem(item.Source, item.Quality, item.VoiceLabel, item.Title, item.Url);
        }

        string url = $"{proxyBase}/api/proxy?url={Uri.EscapeDataString(item.Url)}";
        if (!string.IsNullOrWhiteSpace(item.Referer))
        {
            url = url + $"&referer={Uri.EscapeDataString(item.Referer)}";
        }

        return new PublicStreamItem(item.Source, item.Quality, item.VoiceLabel, item.Title, url);
    }

    public static bool IsAllowedExternalUrl(string rawUrl, out Uri? parsedUri)
    {
        parsedUri = null;
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out Uri? uri))
        {
            return false;
        }

        bool isHttp = string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase);
        bool isHttps = string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase);
        if (!isHttp && !isHttps)
        {
            return false;
        }

        string host = uri.Host;
        if (string.IsNullOrWhiteSpace(host) ||
            string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (IPAddress.TryParse(host, out IPAddress? ip))
        {
            if (IPAddress.IsLoopback(ip))
            {
                return false;
            }

            byte[] bytes = ip.GetAddressBytes();
            if (ip.AddressFamily == AddressFamily.InterNetwork && bytes.Length == 4)
            {
                if (bytes[0] == 10 || bytes[0] == 127 || (bytes[0] == 192 && bytes[1] == 168))
                {
                    return false;
                }
                if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)
                {
                    return false;
                }
            }
        }

        parsedUri = uri;
        return true;
    }
}