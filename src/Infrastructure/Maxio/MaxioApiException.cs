using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioApiException : Exception
{
    public MaxioApiException(HttpStatusCode statusCode, IReadOnlyList<string> errors)
        : base(BuildMessage(statusCode, errors))
    {
        StatusCode = statusCode;
        Errors = errors;
    }

    public HttpStatusCode StatusCode { get; }

    public IReadOnlyList<string> Errors { get; }

    public static async Task<MaxioApiException> FromResponseAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var errors = new List<string>();
        var body = string.Empty;

        if (response.Content is not null)
        {
            body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var document = JsonDocument.Parse(body);
                ExtractErrors(document.RootElement, errors);
            }
            catch (JsonException)
            {
                // The response was not JSON; fall back to the raw body below.
            }
        }

        if (errors.Count == 0)
        {
            errors.Add(string.IsNullOrWhiteSpace(body)
                ? response.ReasonPhrase ?? "The Maxio API returned an error."
                : body.Trim());
        }

        return new MaxioApiException(response.StatusCode, errors);
    }

    private static void ExtractErrors(JsonElement element, List<string> errors)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (element.TryGetProperty("errors", out var errorsElement))
        {
            ExtractErrorsValue(errorsElement, errors);
        }

        if (element.TryGetProperty("error", out var errorElement) &&
            errorElement.ValueKind == JsonValueKind.String)
        {
            var message = errorElement.GetString();
            if (!string.IsNullOrWhiteSpace(message))
            {
                errors.Add(message);
            }
        }
    }

    private static void ExtractErrorsValue(JsonElement element, List<string> errors)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                var single = element.GetString();
                if (!string.IsNullOrWhiteSpace(single))
                {
                    errors.Add(single);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        var message = item.GetString();
                        if (!string.IsNullOrWhiteSpace(message))
                        {
                            errors.Add(message);
                        }
                    }
                    else if (item.ValueKind == JsonValueKind.Object)
                    {
                        ExtractErrorsValue(item, errors);
                    }
                }
                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    ExtractErrorsValue(property.Value, errors);
                }
                break;
        }
    }

    private static string BuildMessage(HttpStatusCode statusCode, IReadOnlyList<string> errors)
    {
        var detail = errors.Count > 0 ? string.Join("; ", errors) : "Unknown error";
        return $"Maxio API request failed with status {(int)statusCode} ({statusCode}): {detail}";
    }
}
