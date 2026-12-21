using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>An error returned by the Maxio Billing API, with its status and error list.</summary>
public sealed class MaxioApiException : Exception
{
    private MaxioApiException(HttpStatusCode statusCode, string message, IReadOnlyList<string> errors)
        : base(message)
    {
        StatusCode = statusCode;
        Errors = errors;
    }

    public HttpStatusCode StatusCode { get; }
    public IReadOnlyList<string> Errors { get; }
    public bool IsNotFound => StatusCode == HttpStatusCode.NotFound;
    public bool IsRateLimited => (int)StatusCode == 429;

    /// <summary>A 409 duplicate-submission response: do not retry blindly; read the resource back.</summary>
    public bool IsDuplicate => StatusCode == HttpStatusCode.Conflict
        && Errors.Any(e => e.Contains("DuplicatePrevention", StringComparison.OrdinalIgnoreCase));

    public static MaxioApiException From(HttpStatusCode statusCode, string body)
    {
        var errors = ParseErrors(body);
        var summary = errors.Count > 0 ? string.Join("; ", errors) : Truncate(body);
        return new MaxioApiException(statusCode, $"Maxio request failed ({(int)statusCode}): {summary}", errors);
    }

    private static IReadOnlyList<string> ParseErrors(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return Array.Empty<string>();
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("errors", out var errors)
                && errors.ValueKind == JsonValueKind.Array)
            {
                return errors.EnumerateArray()
                    .Where(e => e.ValueKind == JsonValueKind.String)
                    .Select(e => e.GetString() ?? string.Empty)
                    .Where(e => e.Length > 0)
                    .ToArray();
            }
        }
        catch (JsonException)
        {
            // Non-JSON error bodies are reported verbatim (truncated) below.
        }

        return Array.Empty<string>();
    }

    private static string Truncate(string body) =>
        body.Length <= 300 ? body : body[..300] + "...";
}
