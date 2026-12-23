using System;
using System.Collections.Generic;
using System.Text.Json;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Extracts human-readable messages from the error models of the Maxio specification. Operations differ in
/// the shape they use, so every documented shape is understood:
/// <list type="bullet">
/// <item><c>Error-List-Response</c>: <c>{"errors": ["..."]}</c></item>
/// <item><c>Single-String-Error-Response</c>: <c>{"errors": "..."}</c></item>
/// <item><c>Customer-Error-Response</c> / <c>Error-String-Map-Response</c>: <c>{"errors": {"field": "..."}}</c></item>
/// <item><c>Error-Array-Map-Response</c>: <c>{"errors": {"field": ["..."]}}</c></item>
/// <item><c>Single-Error-Response</c>: <c>{"error": "..."}</c></item>
/// <item>a bare JSON string (for example the 404 of <c>listProductsForProductFamily</c>)</item>
/// </list>
/// Anything else (HTML error pages, empty bodies) yields no messages rather than leaking raw payloads.
/// </summary>
internal static class MaxioErrorReader
{
    private const int MaxMessages = 20;
    private const int MaxMessageLength = 500;

    public static IReadOnlyList<string> Read(string? body)
    {
        var messages = new List<string>();
        if (string.IsNullOrWhiteSpace(body))
        {
            return messages;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;

            if (root.ValueKind == JsonValueKind.String)
            {
                Add(messages, root.GetString(), null);
            }
            else if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("errors", out var errors))
                {
                    Collect(messages, errors, null);
                }

                if (root.TryGetProperty("error", out var error))
                {
                    Collect(messages, error, null);
                }
            }
        }
        catch (JsonException)
        {
            // Not JSON (Maxio serves some errors as HTML or plain text) - there is nothing safe to extract.
        }

        return messages;
    }

    private static void Collect(List<string> messages, JsonElement element, string? field)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                Add(messages, element.GetString(), field);
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    Collect(messages, item, field);
                }

                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    Collect(messages, property.Value, property.Name);
                }

                break;
        }
    }

    private static void Add(List<string> messages, string? message, string? field)
    {
        if (string.IsNullOrWhiteSpace(message) || messages.Count >= MaxMessages)
        {
            return;
        }

        var text = field is null ? message.Trim() : $"{field}: {message.Trim()}";
        messages.Add(text.Length <= MaxMessageLength ? text : string.Concat(text.AsSpan(0, MaxMessageLength), "..."));
    }
}
