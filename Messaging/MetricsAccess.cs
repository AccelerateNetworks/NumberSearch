using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Messaging
{
    /// <summary>
    /// Decides who may read /metrics: a request with the configured bearer token, or one from an allow-listed IP.
    /// Behind nginx the client IP comes from X-Forwarded-For, which UseForwardedHeaders only trusts from loopback.
    /// </summary>
    public static class MetricsAccess
    {
        public static bool IsAllowed(HttpContext context, string bearerToken, string allowedIPs)
        {
            if (!string.IsNullOrWhiteSpace(bearerToken))
            {
                string header = context.Request.Headers.Authorization.ToString();
                if (header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                    && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(header[7..].Trim()), Encoding.UTF8.GetBytes(bearerToken)))
                {
                    return true;
                }
            }

            var remote = context.Connection.RemoteIpAddress;
            if (remote is null || string.IsNullOrWhiteSpace(allowedIPs))
            {
                return false;
            }
            if (remote.IsIPv4MappedToIPv6)
            {
                remote = remote.MapToIPv4();
            }
            foreach (var entry in allowedIPs.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (IPAddress.TryParse(entry, out var allowed) && allowed.Equals(remote))
                {
                    return true;
                }
            }
            return false;
        }
    }
}
