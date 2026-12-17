using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public sealed class MaxioApiException : Exception
{
    public int StatusCode { get; }
    public IReadOnlyList<string> Errors { get; }

    public MaxioApiException(int statusCode, IEnumerable<string> errors)
        : base(BuildMessage(statusCode, errors))
    {
        StatusCode = statusCode;
        Errors = errors.ToList();
    }

    public static MaxioApiException FromResponse(HttpStatusCode statusCode, string responseBody)
    {
        var errors = ExtractErrors(responseBody);
        return new MaxioApiException((int)statusCode, errors);
    }

    private static IReadOnlyList<string> ExtractErrors(string responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return Array.Empty<string>();
        }

        try
        {
            using var document = JsonDocument.Parse(responseBody);
            var root = document.RootElement;
            var errors = new List<string>();

            if (root.TryGetProperty("errors", out var errorsElement))
            {
                if (errorsElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in errorsElement.EnumerateArray())
                    {
                        var value = item.ValueKind == JsonValueKind.String
                            ? item.GetString()
                            : item.ToString();
                        if (!string.IsNullOrWhiteSpace(value))
                        {
                            errors.Add(value!);
                        }
                    }
                }
                else if (errorsElement.ValueKind == JsonValueKind.String)
                {
                    var value = errorsElement.GetString();
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        errors.Add(value!);
                    }
                }
            }

            if (errors.Count == 0 && root.TryGetProperty("error", out var errorElement))
            {
                var value = errorElement.ValueKind == JsonValueKind.String
                    ? errorElement.GetString()
                    : errorElement.ToString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    errors.Add(value!);
                }
            }

            if (errors.Count == 0)
            {
                errors.Add(responseBody.Trim());
            }

            return errors;
        }
        catch (JsonException)
        {
            return new[] { responseBody.Trim() };
        }
    }

    private static string BuildMessage(int statusCode, IEnumerable<string> errors)
    {
        var errorList = errors.Where(e => !string.IsNullOrWhiteSpace(e)).ToList();
        var detail = errorList.Count > 0
            ? string.Join("; ", errorList)
            : "The billing provider returned an error.";
        return $"Maxio Advanced Billing returned HTTP {statusCode}: {detail}";
    }
}
