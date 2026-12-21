using System;
using System.Collections.Generic;
using System.Net;
using System.Text.Json;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling.Maxio;

/// <summary>
/// A non-success response from Maxio. Error details follow the error schemas in the
/// OpenAPI spec: either <c>{"errors": ["..."]}</c> or <c>{"errors": {"field": "..."}}</c>.
/// </summary>
internal sealed class MaxioApiException : Exception
{
    private MaxioApiException(HttpStatusCode statusCode, string path, IReadOnlyList<string> errors, string detail)
        : base(FormatMessage(statusCode, path, errors, detail))
    {
        StatusCode = statusCode;
        Path = path;
        Errors = errors;
    }

    public HttpStatusCode StatusCode { get; }

    public string Path { get; }

    public IReadOnlyList<string> Errors { get; }

    public static MaxioApiException Create(HttpStatusCode statusCode, string path, string body)
    {
        var errors = ParseErrors(body);
        var detail = errors.Count == 0 ? Truncate(body) : string.Empty;
        return new MaxioApiException(statusCode, path, errors, detail);
    }

    private static IReadOnlyList<string> ParseErrors(string body)
    {
        var messages = new List<string>();

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("errors", out var errors))
            {
                return messages;
            }

            switch (errors.ValueKind)
            {
                case JsonValueKind.Array:
                    AddStrings(messages, errors);
                    break;

                case JsonValueKind.Object:
                    foreach (var property in errors.EnumerateObject())
                    {
                        if (property.Value.ValueKind == JsonValueKind.Array)
                        {
                            AddStrings(messages, property.Value);
                        }
                        else
                        {
                            var value = property.Value.ValueKind == JsonValueKind.String
                                ? property.Value.GetString()
                                : property.Value.ToString();
                            if (!string.IsNullOrWhiteSpace(value))
                            {
                                messages.Add($"{property.Name}: {value}");
                            }
                        }
                    }
                    break;

                case JsonValueKind.String:
                    messages.Add(errors.GetString() ?? string.Empty);
                    break;
            }
        }
        catch (JsonException)
        {
            // A non-JSON error body is reported verbatim (truncated) by the caller.
        }

        return messages;
    }

    private static void AddStrings(List<string> messages, JsonElement array)
    {
        foreach (var item in array.EnumerateArray())
        {
            var value = item.ValueKind == JsonValueKind.String ? item.GetString() : item.ToString();
            if (!string.IsNullOrWhiteSpace(value))
            {
                messages.Add(value);
            }
        }
    }

    private static string FormatMessage(HttpStatusCode statusCode, string path, IReadOnlyList<string> errors, string detail)
    {
        var reason = errors.Count == 0 ? detail : string.Join("; ", errors);
        return $"Maxio {path} returned {(int)statusCode} ({statusCode}). {reason}".Trim();
    }

    private static string Truncate(string value) =>
        value.Length <= 2000 ? value : value[..2000] + "…";
}
