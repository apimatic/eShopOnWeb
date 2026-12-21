using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// A non-success response from Maxio. Error messages are parsed from the error models in
/// maxio-spec/maxio/components/schemas/errors. Request headers (which contain the API key)
/// are never included.
/// </summary>
public sealed class MaxioApiException : Exception
{
    public HttpStatusCode StatusCode { get; }

    public IReadOnlyList<string> Errors { get; }

    public MaxioApiException(HttpStatusCode statusCode, IReadOnlyList<string> errors)
        : base(BuildMessage(statusCode, errors))
    {
        StatusCode = statusCode;
        Errors = errors;
    }

    private static string BuildMessage(HttpStatusCode statusCode, IReadOnlyList<string> errors)
    {
        var detail = errors.Count == 0 ? "no error details returned" : string.Join(" | ", errors);
        return $"Maxio API request failed ({(int)statusCode} {statusCode}): {detail}";
    }

    internal static IReadOnlyList<string> ParseErrors(string body, HttpStatusCode statusCode)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return Array.Empty<string>();
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;

            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("errors", out var errors))
            {
                var parsed = Flatten(errors);
                if (parsed.Count > 0)
                {
                    return parsed;
                }
            }

            if (root.ValueKind == JsonValueKind.String)
            {
                var text = root.GetString();
                return string.IsNullOrWhiteSpace(text) ? Array.Empty<string>() : new[] { text };
            }
        }
        catch (JsonException)
        {
            // The spec also allows plain-text error bodies (for example 404 responses).
        }

        return new[] { body.Length <= 300 ? body.Trim() : body.Substring(0, 300) + "…" };
    }

    private static List<string> Flatten(JsonElement element)
    {
        var messages = new List<string>();

        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                Add(messages, element.GetString());
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    messages.AddRange(Flatten(item));
                }
                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    foreach (var message in Flatten(property.Value))
                    {
                        Add(messages, $"{property.Name}: {message}");
                    }
                }
                break;
        }

        return messages;
    }

    private static void Add(List<string> messages, string? message)
    {
        if (!string.IsNullOrWhiteSpace(message) && !messages.Contains(message, StringComparer.Ordinal))
        {
            messages.Add(message);
        }
    }
}
