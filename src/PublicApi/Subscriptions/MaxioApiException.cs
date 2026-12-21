using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>An error returned by the Maxio Advanced Billing API.</summary>
public sealed class MaxioApiException : Exception
{
    private MaxioApiException(HttpStatusCode statusCode, IReadOnlyList<string> errors)
        : base(string.Join("; ", errors))
    {
        StatusCode = statusCode;
        Errors = errors;
    }

    public HttpStatusCode StatusCode { get; }
    public IReadOnlyList<string> Errors { get; }

    public static async Task<MaxioApiException> FromResponseAsync(
        HttpResponseMessage response,
        System.Threading.CancellationToken cancellationToken)
    {
        var errors = new List<string>();
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var document = JsonDocument.Parse(body);
                var root = document.RootElement;

                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("errors", out var multiple))
                {
                    errors.AddRange(multiple.EnumerateArray()
                        .Select(item => item.GetString() ?? item.ToString())
                        .Take(10));
                }
                else if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var single))
                {
                    errors.Add(single.GetString() ?? single.ToString());
                }
            }
            catch (JsonException)
            {
                // Non-JSON error bodies are not expected from .json endpoints; keep the status.
            }
        }

        if (errors.Count == 0)
        {
            errors.Add($"Maxio request failed with HTTP {(int)response.StatusCode} ({response.StatusCode}).");
        }

        return new MaxioApiException(response.StatusCode, errors);
    }
}
