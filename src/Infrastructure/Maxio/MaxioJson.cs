using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Small defensive helpers for reading the snake_case JSON returned by the Maxio Billing API.
/// Maxio may omit null fields entirely or return them as JSON null, so every accessor is
/// null-tolerant.
/// </summary>
internal static class MaxioJson
{
    public static string? GetString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    public static long? GetInt64(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var value) &&
        (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)
            ? true
            : value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), out number))
            ? number
            : (long?)null;

    public static int? GetInt32(JsonElement element, string name)
    {
        var value = GetInt64(element, name);
        return value.HasValue && value.Value is >= int.MinValue and <= int.MaxValue ? (int)value.Value : null;
    }

    public static bool GetBoolean(JsonElement element, string name, bool defaultValue = false) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var value) &&
        value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : defaultValue;

    public static DateTimeOffset? GetDateTimeOffset(JsonElement element, string name)
    {
        var raw = GetString(element, name);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return DateTimeOffset.TryParse(
            raw,
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var parsed)
            ? parsed
            : null;
    }

    public static JsonElement? GetObject(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.Object
            ? value
            : null;

    /// <summary>
    /// Enumerates the elements of a list response. Maxio list endpoints are documented to
    /// return <c>{ "items": [ ... ] }</c>, but some deployments return a bare JSON array;
    /// both shapes are accepted.
    /// </summary>
    public static IEnumerable<JsonElement> EnumerateItems(JsonElement root, string containerName = "items")
    {
        if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in EnumerateArray(root))
            {
                yield return item;
            }

            yield break;
        }

        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty(containerName, out var items))
        {
            foreach (var item in EnumerateArray(items))
            {
                yield return item;
            }
        }
    }

    private static IEnumerable<JsonElement> EnumerateArray(JsonElement array)
    {
        foreach (var item in array.EnumerateArray())
        {
            yield return item;
        }
    }

    /// <summary>
    /// Extracts Maxio's error payload. Maxio returns <c>{ "errors": [...] }</c> where entries
    /// are strings or single-key objects such as <c>{ "customer": "message" }</c>.
    /// </summary>
    public static List<string> GetErrorMessages(JsonElement? root)
    {
        var messages = new List<string>();
        if (root is not { } value || value.ValueKind != JsonValueKind.Object)
        {
            return messages;
        }

        if (!value.TryGetProperty("errors", out var errors))
        {
            return messages;
        }

        if (errors.ValueKind == JsonValueKind.String)
        {
            messages.Add(errors.GetString()!);
            return messages;
        }

        if (errors.ValueKind != JsonValueKind.Array)
        {
            return messages;
        }

        foreach (var error in errors.EnumerateArray())
        {
            if (error.ValueKind == JsonValueKind.String)
            {
                messages.Add(error.GetString()!);
            }
            else if (error.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in error.EnumerateObject())
                {
                    messages.Add($"{property.Name}: {property.Value}");
                }
            }
        }

        return messages;
    }
}