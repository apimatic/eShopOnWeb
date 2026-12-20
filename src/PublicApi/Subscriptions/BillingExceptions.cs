using System;
using System.Linq;
using System.Net;
using System.Text.Json;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>An error surfaced by the subscription billing capability, with an HTTP status for the caller.</summary>
public class BillingException : Exception
{
    public BillingException(string message, HttpStatusCode statusCode = HttpStatusCode.BadGateway)
        : base(message)
    {
        StatusCode = statusCode;
    }

    public HttpStatusCode StatusCode { get; }
}

public sealed class BillingValidationException : BillingException
{
    public BillingValidationException(string message) : base(message, HttpStatusCode.BadRequest) { }
}

public sealed class BillingUnauthorizedException : BillingException
{
    public BillingUnauthorizedException(string message) : base(message, HttpStatusCode.Unauthorized) { }
}

public sealed class BillingConflictException : BillingException
{
    public BillingConflictException(string message) : base(message, HttpStatusCode.Conflict) { }
}

public sealed class BillingTimeoutException : BillingException
{
    public BillingTimeoutException(string message) : base(message, HttpStatusCode.GatewayTimeout) { }
}

/// <summary>An error returned by the Maxio Billing API.</summary>
public sealed class MaxioApiException : BillingException
{
    public MaxioApiException(string message, HttpStatusCode statusCode, string[] errors)
        : base(message, NormalizeStatusCode(statusCode))
    {
        Errors = errors;
    }

    public string[] Errors { get; }

    /// <summary>True for the 60-minute duplicate-submission window response described by Maxio.</summary>
    public bool IsDuplicateSubmission =>
        StatusCode == HttpStatusCode.Conflict &&
        Errors.Any(e => e.Contains("DuplicatePrevention::DuplicateSubmissionError", StringComparison.OrdinalIgnoreCase));

    public static MaxioApiException From(HttpStatusCode statusCode, string responseBody)
    {
        var errors = ParseErrors(responseBody);
        var detail = errors.Length > 0 ? string.Join("; ", errors) : Truncate(responseBody);
        return new MaxioApiException($"Maxio Billing API returned {(int)statusCode} ({statusCode}): {detail}", statusCode, errors);
    }

    private static HttpStatusCode NormalizeStatusCode(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
            ? HttpStatusCode.BadGateway
            : statusCode;

    private static string[] ParseErrors(string responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return Array.Empty<string>();
        }

        try
        {
            using var document = JsonDocument.Parse(responseBody);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("errors", out var errorsElement))
            {
                return Array.Empty<string>();
            }

            if (errorsElement.ValueKind == JsonValueKind.Array)
            {
                return errorsElement.EnumerateArray()
                    .Where(e => e.ValueKind == JsonValueKind.String)
                    .Select(e => e.GetString() ?? string.Empty)
                    .Where(e => e.Length > 0)
                    .ToArray();
            }

            if (errorsElement.ValueKind == JsonValueKind.Object)
            {
                return errorsElement.EnumerateObject()
                    .SelectMany(property => property.Value.ValueKind == JsonValueKind.String
                        ? new[] { property.Value.GetString() ?? string.Empty }
                        : Array.Empty<string>())
                    .Where(e => e.Length > 0)
                    .ToArray();
            }
        }
        catch (JsonException)
        {
            // Non-JSON error body: report a safe, bounded excerpt below.
        }

        return Array.Empty<string>();
    }

    private static string Truncate(string value) =>
        value.Length <= 500 ? value : value[..500] + "…";
}
