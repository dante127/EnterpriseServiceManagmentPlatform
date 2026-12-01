using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace ServiceManagement.Api.Configuration;

/// <summary>
/// Extracts the account a credential request targets, so the rate limiter can partition
/// on it. Bodies are buffered and rewound, so model binding downstream still works; a
/// body that is absent, not JSON or larger than <see cref="MaxBodyBytes"/> simply yields
/// no account and the request falls back to the address-only partition.
/// </summary>
public static class RateLimitHttpContextExtensions
{
    /// <summary>
    /// Upper bound on what is inspected. Login and refresh payloads are tiny; anything
    /// larger is not a credential request and must not be read into memory here.
    /// </summary>
    private const int MaxBodyBytes = 8 * 1024;

    /// <summary>The e-mail a login targets, or the refresh token a rotation targets.</summary>
    public static string? GetTargetAccount(this HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.Request.ContentLength is null or 0 or > MaxBodyBytes)
        {
            return null;
        }

        if (context.Request.ContentType is null ||
            !context.Request.ContentType.Contains("json", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        try
        {
            context.Request.EnableBuffering(MaxBodyBytes);

            context.Request.Body.Position = 0;

            using var document = JsonDocument.Parse(context.Request.Body);

            // Rewind so the MVC input formatter sees the body from the start.
            context.Request.Body.Position = 0;

            var root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            foreach (var propertyName in (string[])["email", "refreshToken"])
            {
                if (root.TryGetProperty(propertyName, out var value) &&
                    value.ValueKind == JsonValueKind.String)
                {
                    var text = value.GetString();

                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        return text;
                    }
                }
            }

            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
