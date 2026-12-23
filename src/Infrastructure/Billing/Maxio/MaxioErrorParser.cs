using System;
using System.Collections.Generic;
using System.Text.Json;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Extracts human-readable messages from the error bodies defined in the Maxio OpenAPI
/// document under <c>components/schemas/errors</c>:
/// <list type="bullet">
/// <item><c>{"errors": ["..."]}</c> - Error-List-Response</item>
/// <item><c>{"errors": {"field": "..."}}</c> - Customer-Error / Error-String-Map-Response</item>
/// <item><c>{"errors": {"field": ["..."]}}</c> - Error-Array-Map-Response</item>
/// <item><c>{"errors": "..."}</c> - Single-String-Error-Response</item>
/// <item><c>{"error": "..."}</c> - Single-Error-Response</item>
/// <item><c>"..."</c> - a bare JSON string (e.g. the 404 of listProductsForProductFamily)</item>
/// </list>
/// Anything else (empty bodies, HTML error pages) yields no messages.
/// </summary>
public static class MaxioErrorParser
{
    public static IReadOnlyList<string> Parse(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return Array.Empty<string>();
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var messages = new List<string>();
            var root = document.RootElement;

            switch (root.ValueKind)
            {
                case JsonValueKind.String:
                    Add(messages, null, root);
                    break;
                case JsonValueKind.Object:
                    if (root.TryGetProperty("errors", out var errors))
                    {
                        Collect(messages, null, errors);
                    }
                    if (root.TryGetProperty("error", out var error))
                    {
                        Collect(messages, null, error);
                    }
                    break;
            }

            return messages;
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    private static void Collect(List<string> messages, string? field, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                Add(messages, field, element);
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    Collect(messages, field, item);
                }
                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    Collect(messages, field is null ? property.Name : $"{field}.{property.Name}", property.Value);
                }
                break;
        }
    }

    private static void Add(List<string> messages, string? field, JsonElement value)
    {
        var text = value.GetString();
        if (!string.IsNullOrWhiteSpace(text))
        {
            messages.Add(field is null ? text.Trim() : $"{field}: {text.Trim()}");
        }
    }
}
