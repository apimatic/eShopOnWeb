using System.Collections.Generic;
using System.Text.Json;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class MaxioErrorParser
{
    public static IReadOnlyList<string> Parse(string? body)
    {
        var messages = new List<string>();
        if (string.IsNullOrWhiteSpace(body))
        {
            return messages;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            CollectFromElement(document.RootElement, messages);
        }
        catch (JsonException)
        {
            messages.Add(body.Trim());
        }

        return messages;
    }

    private static void CollectFromElement(JsonElement element, List<string> messages)
    {
        if (element.ValueKind == JsonValueKind.String)
        {
            var value = element.GetString();
            if (!string.IsNullOrWhiteSpace(value))
            {
                messages.Add(value);
            }
            return;
        }

        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                CollectFromElement(item, messages);
            }
            return;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (element.TryGetProperty("errors", out var errors))
        {
            CollectFromElement(errors, messages);
            return;
        }

        if (element.TryGetProperty("message", out var message))
        {
            CollectFromElement(message, messages);
            return;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.String)
            {
                var value = property.Value.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    messages.Add($"{property.Name}: {value}");
                }
            }
            else
            {
                var before = messages.Count;
                CollectFromElement(property.Value, messages);
                if (messages.Count > before && property.Value.ValueKind != JsonValueKind.Array)
                {
                    messages[messages.Count - 1] = $"{property.Name}: {messages[messages.Count - 1]}";
                }
            }
        }
    }
}
