using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using DavBluPC.Core.Configuration;
using Microsoft.AspNetCore.Http;

namespace DavBluPC.Mcp.Protocol;

public sealed class McpSecurityMiddleware(RequestDelegate next, DavBluPcOptions options)
{
    public Task InvokeAsync(HttpContext context)
    {
        var request = context.Request;
        var headers = request.Headers;
        if (!IsLoopbackAuthority(headers.Host.ToString()) ||
            (headers.TryGetValue("Origin", out var origin) && !IsLoopbackOrigin(origin.ToString())))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        }

        if (request.Path.StartsWithSegments("/mcp") && options.AuthToken is { Length: > 0 } token &&
            !ValidBearer(headers.Authorization.ToString(), token))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.Headers.WWWAuthenticate = "Bearer";
            return Task.CompletedTask;
        }

        return next(context);
    }

    private static bool IsLoopbackOrigin(string origin)
    {
        var separator = origin.IndexOf("://", StringComparison.Ordinal);
        if (separator < 0 || !(origin[..separator].Equals("http", StringComparison.OrdinalIgnoreCase) ||
                               origin[..separator].Equals("https", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        var authority = origin[(separator + 3)..];
        return IsLoopbackAuthority(authority.EndsWith('/') ? authority[..^1] : authority);
    }

    // Match the literal authority before any URI normalization (including alternate IPv4 spellings).
    private static bool IsLoopbackAuthority(string authority)
    {
        var colon = authority.LastIndexOf(':');
        if (colon >= 0 && !authority.EndsWith(']'))
        {
            if (!ushort.TryParse(authority.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out _))
            {
                return false;
            }
            authority = authority[..colon];
        }

        return authority is "127.0.0.1" or "[::1]" || authority.Equals("localhost", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ValidBearer(string authorization, string token)
    {
        const string prefix = "Bearer ";
        if (!authorization.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Compare fixed-size digests even when the presented credential has a different length.
        return CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(authorization[prefix.Length..])),
            SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    }
}
