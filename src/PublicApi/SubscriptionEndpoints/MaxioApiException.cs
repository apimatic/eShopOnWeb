using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A non-successful response from the Maxio Billing API.
/// </summary>
public sealed class MaxioApiException : Exception
{
    public MaxioApiException(HttpStatusCode statusCode, string message, string? path = null)
        : base(message)
    {
        StatusCode = statusCode;
        Path = path;
    }

    public HttpStatusCode StatusCode { get; }

    public string? Path { get; }

    public bool IsNotFound => StatusCode == HttpStatusCode.NotFound;

    public bool IsDuplicateSubmission => StatusCode == HttpStatusCode.Conflict;

    public static string ReadErrors(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return "Maxio returned an unsuccessful response.";
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("errors", out var errors))
            {
                var messages = new List<string>();
                if (errors.ValueKind == JsonValueKind.Array)
                {
                    messages.AddRange(errors.EnumerateArray()
                        .Where(e => e.ValueKind == JsonValueKind.String)
                        .Select(e => e.GetString() ?? string.Empty));
                }
                else if (errors.ValueKind == JsonValueKind.Object)
                {
                    messages.AddRange(errors.EnumerateObject()
                        .Select(p => p.Name == "base" ? p.Value.ToString() : $"{p.Name}: {p.Value}"));
                }

                if (messages.Count > 0)
                {
                    return string.Join("; ", messages.Where(m => !string.IsNullOrWhiteSpace(m)));
                }
            }
        }
        catch (JsonException)
        {
            // Fall through to the bounded raw body below.
        }

        return body.Length <= 500 ? body : body[..500] + "...";
    }
}
