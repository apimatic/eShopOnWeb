using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Maxio returned a non-success status code.</summary>
public sealed class MaxioApiException : Exception
{
    public MaxioApiException(int statusCode, string message, IReadOnlyList<string> errors)
        : base(message)
    {
        StatusCode = statusCode;
        Errors = errors;
    }

    public int StatusCode { get; }

    public IReadOnlyList<string> Errors { get; }
}

/// <summary>
/// Maxio rejected a repeated POST carrying the same uniqueness_token (409). This means
/// the first request was delivered; the caller must re-read state before retrying.
/// </summary>
public sealed class MaxioDuplicateSubmissionException : Exception
{
    public MaxioDuplicateSubmissionException()
        : base("Maxio reported a duplicate submission for this operation.")
    {
    }
}

/// <summary>The requested plan is not in the configured product family (or is archived).</summary>
public sealed class SubscriptionPlanNotFoundException : Exception
{
    public SubscriptionPlanNotFoundException(string planHandle)
        : base($"Subscription plan '{planHandle}' is not available.")
    {
    }
}

/// <summary>The plan requires a payment profile, which this integration does not collect.</summary>
public sealed class PaymentMethodRequiredException : Exception
{
    public PaymentMethodRequiredException(string planHandle)
        : base($"Subscription plan '{planHandle}' requires a payment method, which cannot be collected here.")
    {
    }
}

public static class MaxioErrorParser
{
    public static IReadOnlyList<string> Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Array.Empty<string>();
        }

        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                return errors.EnumerateArray()
                    .Select(e => e.ValueKind == System.Text.Json.JsonValueKind.String ? e.GetString() ?? string.Empty : e.ToString())
                    .Where(e => !string.IsNullOrWhiteSpace(e))
                    .ToList();
            }

            if (root.TryGetProperty("errors", out var errorObject) && errorObject.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                return errorObject.EnumerateObject()
                    .Select(p => $"{p.Name}: {p.Value}")
                    .ToList();
            }

            if (root.TryGetProperty("message", out var message) && message.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                var text = message.GetString();
                return text is null ? Array.Empty<string>() : new[] { text };
            }
        }
        catch (System.Text.Json.JsonException)
        {
            // Non-JSON error body — fall through to a generic message.
        }

        return Array.Empty<string>();
    }
}
