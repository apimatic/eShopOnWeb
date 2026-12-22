using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Raised when the Maxio Billing API returns a non-success response.
/// </summary>
public class MaxioApiException : Exception
{
    public MaxioApiException(HttpStatusCode statusCode, string message)
        : base(message)
    {
        StatusCode = statusCode;
    }

    public HttpStatusCode StatusCode { get; }

    /// <summary>True when the API rejected the request because a value that must be unique (e.g. a reference) is already taken.</summary>
    public bool IsDuplicate =>
        StatusCode == HttpStatusCode.Conflict ||
        Message.IndexOf("already been taken", StringComparison.OrdinalIgnoreCase) >= 0 ||
        Message.IndexOf("DuplicatePrevention", StringComparison.OrdinalIgnoreCase) >= 0 ||
        Message.IndexOf("has already been taken", StringComparison.OrdinalIgnoreCase) >= 0;

    /// <summary>
    /// Best-effort extraction of a human-readable message from a Maxio error body
    /// (bodies look like { "errors": [...] } or { "customer": { "errors": { ... } } }).
    /// </summary>
    public static string ExtractErrorMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return "The Maxio API returned an empty error response.";
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var message = TryReadErrors(document.RootElement);
            if (!string.IsNullOrWhiteSpace(message))
            {
                return message;
            }

            // Errors may be nested one level down, e.g. { "customer": { "errors": ... } }
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.Object)
                {
                    message = TryReadErrors(property.Value);
                    if (!string.IsNullOrWhiteSpace(message))
                    {
                        return message;
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Not JSON; fall through to the raw body.
        }

        var trimmed = body.Trim();
        return trimmed.Length > 500 ? trimmed.Substring(0, 500) + "..." : trimmed;
    }

    private static string? TryReadErrors(JsonElement element)
    {
        if (!element.TryGetProperty("errors", out var errors))
        {
            return null;
        }

        return errors.ValueKind switch
        {
            JsonValueKind.String => errors.GetString(),
            JsonValueKind.Array => string.Join("; ", errors.EnumerateArray().Select(e =>
                e.ValueKind == JsonValueKind.String ? e.GetString() : e.ToString())),
            JsonValueKind.Object => string.Join("; ", errors.EnumerateObject()
                .Select(p => $"{p.Name}: {string.Join(", ", ReadValueTokens(p.Value))}")),
            _ => null
        };
    }

    private static IEnumerable<string> ReadValueTokens(JsonElement value)
    {
        return value.ValueKind switch
        {
            JsonValueKind.Array => value.EnumerateArray().SelectMany(ReadValueTokens),
            JsonValueKind.Object => value.EnumerateObject().SelectMany(p => ReadValueTokens(p.Value)),
            _ => new[] { value.ToString() }
        };
    }
}