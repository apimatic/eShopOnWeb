using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// A non-success response returned by the Maxio Advanced Billing API.
/// </summary>
public sealed class MaxioApiException : Exception
{
    public MaxioApiException(HttpStatusCode statusCode, IReadOnlyList<string> errors, string? responseBody)
        : base(BuildMessage(statusCode, errors))
    {
        StatusCode = statusCode;
        Errors = errors;
        ResponseBody = responseBody;
    }

    public HttpStatusCode StatusCode { get; }

    public IReadOnlyList<string> Errors { get; }

    public string? ResponseBody { get; }

    public static MaxioApiException FromResponse(HttpStatusCode statusCode, string? responseBody)
    {
        return new MaxioApiException(statusCode, MaxioErrorParser.Parse(responseBody), responseBody);
    }

    private static string BuildMessage(HttpStatusCode statusCode, IReadOnlyList<string> errors)
    {
        var detail = errors.Count == 0 ? "No error detail was returned." : string.Join(" ", errors);
        return $"Maxio API request failed with {(int)statusCode} ({statusCode}). {detail}";
    }
}

internal static class MaxioErrorParser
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
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("errors", out var errors))
            {
                return Flatten(errors, prefix: null).ToList();
            }
        }
        catch (JsonException)
        {
            // Fall through and expose the raw payload below.
        }

        return new[] { body.Trim() };
    }

    private static IEnumerable<string> Flatten(JsonElement element, string? prefix)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                var value = element.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    yield return prefix is null ? value! : $"{prefix}: {value}";
                }
                break;

            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    foreach (var message in Flatten(item, prefix))
                    {
                        yield return message;
                    }
                }
                break;

            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    var childPrefix = prefix is null ? property.Name : $"{prefix}.{property.Name}";
                    foreach (var message in Flatten(property.Value, childPrefix))
                    {
                        yield return message;
                    }
                }
                break;

            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                break;

            default:
                yield return prefix is null ? element.ToString() : $"{prefix}: {element}";
                break;
        }
    }
}
