using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;

/// <summary>Raised when the Maxio configuration is incomplete or invalid.</summary>
public sealed class MaxioConfigurationException : Exception
{
    public MaxioConfigurationException(string message) : base(message)
    {
    }
}

/// <summary>
/// Raised for a non-success Maxio response. Error messages are parsed from the error
/// schemas in maxio-spec (ErrorListResponse / CustomerErrorResponse / ErrorArrayResponse).
/// </summary>
public sealed class MaxioApiException : Exception
{
    public MaxioApiException(
        HttpStatusCode statusCode,
        HttpMethod method,
        string requestPath,
        IReadOnlyList<string> errors,
        string responseBody)
        : base(BuildMessage(statusCode, method, requestPath, errors))
    {
        StatusCode = statusCode;
        Method = method;
        RequestPath = requestPath;
        Errors = errors;
        ResponseBody = responseBody;
    }

    public HttpStatusCode StatusCode { get; }
    public HttpMethod Method { get; }
    public string RequestPath { get; }
    public IReadOnlyList<string> Errors { get; }
    public string ResponseBody { get; }

    public static MaxioApiException FromResponse(
        HttpStatusCode statusCode,
        HttpMethod method,
        string path,
        string responseBody)
    {
        var errors = ParseErrors(responseBody);
        return new MaxioApiException(statusCode, method, path, errors, responseBody);
    }

    private static string BuildMessage(HttpStatusCode statusCode, HttpMethod method, string path, IReadOnlyList<string> errors)
    {
        var detail = errors.Count > 0 ? " " + string.Join(" ", errors) : string.Empty;
        return $"Maxio API {method} {path} returned {(int)statusCode} ({statusCode}).{detail}";
    }

    private static IReadOnlyList<string> ParseErrors(string body)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(body))
        {
            return errors;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("errors", out var errorsElement))
            {
                return errors;
            }

            switch (errorsElement.ValueKind)
            {
                case JsonValueKind.String:
                    Add(errors, errorsElement.GetString());
                    break;
                case JsonValueKind.Array:
                    foreach (var item in errorsElement.EnumerateArray())
                    {
                        Add(errors, item.ValueKind == JsonValueKind.String ? item.GetString() : item.ToString());
                    }
                    break;
                case JsonValueKind.Object:
                    foreach (var property in errorsElement.EnumerateObject())
                    {
                        if (property.Value.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var item in property.Value.EnumerateArray())
                            {
                                Add(errors, item.ValueKind == JsonValueKind.String ? item.GetString() : item.ToString());
                            }
                        }
                        else
                        {
                            Add(errors, property.Value.ValueKind == JsonValueKind.String
                                ? property.Value.GetString()
                                : $"{property.Name}: {property.Value}");
                        }
                    }
                    break;
            }
        }
        catch (JsonException)
        {
            // A non-JSON error body is kept on ResponseBody for server-side logging.
        }

        return errors;
    }

    private static void Add(List<string> errors, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            errors.Add(value.Trim());
        }
    }
}
