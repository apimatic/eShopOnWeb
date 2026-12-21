using System;
using System.Collections.Generic;
using System.Text.Json;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Parses Maxio error response bodies. Per the Maxio OpenAPI specification the error
/// models surface a top-level "errors" property whose shape varies by endpoint:
/// an array of strings (Error-List-Response / Error-Array-Response) or a map of
/// field name to string/string[] (Customer-Error-Response / Error-Array-Map).
/// This parser flattens every known shape into a list of readable messages.
/// </summary>
public static class MaxioErrorParser
{
    private const int MaxMessages = 20;

    /// <summary>
    /// Parses a Maxio error response body into human-readable messages.
    /// Returns an empty list when the body is empty or not parseable JSON with an
    /// "errors" property; callers should fall back to the raw body in that case.
    /// </summary>
    public static IReadOnlyList<string> Parse(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return Array.Empty<string>();
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("errors", out var errorsElement))
            {
                return Array.Empty<string>();
            }

            var messages = new List<string>();
            Flatten(errorsElement, prefix: null, messages);
            return messages;
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    private static void Flatten(JsonElement element, string? prefix, List<string> messages)
    {
        if (messages.Count >= MaxMessages)
        {
            return;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                var value = element.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    messages.Add(prefix is null ? value! : $"{prefix}: {value}");
                }
                break;

            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    Flatten(item, prefix, messages);
                    if (messages.Count >= MaxMessages)
                    {
                        return;
                    }
                }
                break;

            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    var fieldPrefix = prefix is null ? property.Name : $"{prefix}.{property.Name}";
                    Flatten(property.Value, fieldPrefix, messages);
                    if (messages.Count >= MaxMessages)
                    {
                        return;
                    }
                }
                break;
        }
    }
}