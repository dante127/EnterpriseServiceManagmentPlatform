using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace ServiceManagement.Api.Configuration;

/// <summary>
/// Reads the account a credential request targets, before the rate limiter runs.
///
/// Why this is middleware rather than a call inside the limiter: a partition key is
/// produced by a synchronous callback, and reading <c>HttpContext.Request.Body</c> from
/// there is synchronous IO, which Kestrel refuses with
/// "Synchronous operations are disallowed". That exception was thrown for every login and
/// refresh before the endpoint was ever reached. Reading the body asynchronously here, and
/// letting the limiter read the buffered copy, keeps the IO asynchronous.
///
/// The body is buffered and rewound, so model binding downstream still sees it from the
/// start. A body that is absent, not JSON, or larger than <see cref="MaxBodyBytes"/> simply
/// yields no account, and the request falls back to the address-only partition.
/// </summary>
public sealed class RequestAccountCaptureMiddleware
{
    /// <summary>
    /// Upper bound on what is inspected. Login and refresh payloads are tiny; anything
    /// larger is not a credential request and must not be read into memory here.
    /// </summary>
    private const int MaxBodyBytes = 8 * 1024;

    private readonly RequestDelegate _next;

    public RequestAccountCaptureMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        await CaptureTargetAccountAsync(context);
        await _next(context);
    }

    private static async Task CaptureTargetAccountAsync(HttpContext context)
    {
        if (context.Request.ContentLength is null or 0 or > MaxBodyBytes)
        {
            return;
        }

        if (context.Request.ContentType is null ||
            !context.Request.ContentType.Contains("json", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            context.Request.EnableBuffering(MaxBodyBytes);

            context.Request.Body.Position = 0;

            // Read through a bounded buffer so a missing Content-Length cannot pull in more
            // than we agreed to inspect.
            var buffer = new byte[MaxBodyBytes];
            var read = await context.Request.Body.ReadAtLeastAsync(
                buffer,
                buffer.Length,
                throwOnEndOfStream: false,
                context.RequestAborted);

            context.Request.Body.Position = 0;

            var account = RateLimitHttpContextExtensions.ReadTargetAccount(
                buffer.AsSpan(0, read));

            if (account is not null)
            {
                context.Items[RateLimitHttpContextExtensions.ItemsKey] = account;
            }
        }
        catch (Exception exception) when (
            exception is JsonException or IOException or InvalidOperationException)
        {
            // Never fail a request because the throttle could not classify it; the limiter
            // falls back to the address-only partition, which is the stricter of the two.
            context.Items.Remove(RateLimitHttpContextExtensions.ItemsKey);
        }
    }
}
