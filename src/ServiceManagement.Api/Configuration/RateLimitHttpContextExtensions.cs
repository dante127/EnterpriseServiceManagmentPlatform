using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace ServiceManagement.Api.Configuration;

/// <summary>
/// Supplies the account a credential request targets, so the rate limiter can partition on
/// it rather than on the client address alone.
///
/// The body is read once, asynchronously, by
/// <see cref="RequestAccountCaptureMiddleware"/> and stashed in <c>HttpContext.Items</c>.
/// A rate limiter's partition key comes from a synchronous callback, and reading the
/// request stream from there is synchronous IO - which Kestrel rejects outright. Parsing an
/// already-read buffer is pure computation, so it is safe to do inside the callback.
/// </summary>
public static class RateLimitHttpContextExtensions
{
    /// <summary>Where the captured account is stored between middleware and limiter.</summary>
    public const string ItemsKey = "RateLimit.TargetAccount";

    /// <summary>The e-mail a login targets, or the refresh token a rotation targets.</summary>
    public static string? GetTargetAccount(this HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        return context.Items.TryGetValue(ItemsKey, out var value) ? value as string : null;
    }

    /// <summary>
    /// Extracts the e-mail or refresh token from a JSON body, or null when it is absent,
    /// not JSON, or not one of those two shapes.
    /// </summary>
    internal static string? ReadTargetAccount(ReadOnlySpan<byte> body)
    {
        if (body.IsEmpty)
        {
            return null;
        }

        try
        {
            var reader = new Utf8JsonReader(body);

            using var document = JsonDocument.ParseValue(ref reader);

            var root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            foreach (var propertyName in (string[])["email", "refreshToken"])
            {
                if (!root.TryGetProperty(propertyName, out var value) ||
                    value.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var text = value.GetString();

                if (!string.IsNullOrWhiteSpace(text))
                {
                    return text;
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
