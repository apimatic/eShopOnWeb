using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json.Nodes;

namespace Microsoft.eShopWeb.PublicApi.Exceptions;

public class ApiException : Exception
{
    public ApiException(int statusCode, string message, string? code = null, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        Code = code;
    }

    public int StatusCode { get; }
    public string? Code { get; }

    public static ApiException BadRequest(string message, string? code = null) => new(400, message, code);
    public static ApiException NotFound(string message, string? code = null) => new(404, message, code);
    public static ApiException Conflict(string message, string? code = null) => new(409, message, code);
    public static ApiException Unprocessable(string message, string? code = null) => new(422, message, code);
    public static ApiException BadGateway(string message, string? code = null) => new(502, message, code);
}

public class PayPalApiException : Exception
{
    public PayPalApiException(
        int paypalStatusCode,
        int mappedStatusCode,
        string message,
        string? errorName,
        string? debugId,
        IReadOnlyList<string> issues)
        : base(message)
    {
        PayPalStatusCode = paypalStatusCode;
        MappedStatusCode = mappedStatusCode;
        ErrorName = errorName;
        DebugId = debugId;
        Issues = issues;
    }

    public int PayPalStatusCode { get; }
    public int MappedStatusCode { get; }
    public string? ErrorName { get; }
    public string? DebugId { get; }
    public IReadOnlyList<string> Issues { get; }

    public bool HasIssue(string issue) =>
        Issues.Any(i => string.Equals(i, issue, StringComparison.OrdinalIgnoreCase));

    public bool HasIssueContaining(string fragment) =>
        Issues.Any(i => i.Contains(fragment, StringComparison.OrdinalIgnoreCase));

    public static PayPalApiException FromResponse(HttpStatusCode statusCode, string? responseBody)
    {
        var issues = new List<string>();
        string? name = null;
        string? message = null;
        string? debugId = null;

        if (!string.IsNullOrWhiteSpace(responseBody))
        {
            try
            {
                var root = JsonNode.Parse(responseBody);
                name = root?["name"]?.GetValue<string>();
                message = root?["message"]?.GetValue<string>();
                debugId = root?["debug_id"]?.GetValue<string>();

                if (root?["details"] is JsonArray details)
                {
                    foreach (var detail in details)
                    {
                        var issue = detail?["issue"]?.GetValue<string>();
                        if (!string.IsNullOrWhiteSpace(issue))
                        {
                            issues.Add(issue!);
                        }
                    }
                }
            }
            catch
            {
                // Keep the generic message when PayPal returns a non-JSON body.
            }
        }

        var status = (int)statusCode;
        var mapped = statusCode switch
        {
            HttpStatusCode.BadRequest => 422,
            HttpStatusCode.UnprocessableEntity => 422,
            HttpStatusCode.NotFound => 404,
            HttpStatusCode.Conflict => 409,
            HttpStatusCode.Unauthorized => 502,
            HttpStatusCode.Forbidden => 502,
            HttpStatusCode.TooManyRequests => 503,
            _ => 502
        };

        var summary = message ?? "PayPal rejected the request.";
        var issueText = issues.Count > 0 ? $" Issue(s): {string.Join(", ", issues)}." : string.Empty;
        var nameText = string.IsNullOrWhiteSpace(name) ? string.Empty : $" {name}:";
        var debugText = string.IsNullOrWhiteSpace(debugId) ? string.Empty : $" (PayPal debug_id: {debugId})";
        var fullMessage = $"PayPal API error{nameText} {summary}{issueText}{debugText}".Trim();

        return new PayPalApiException(status, mapped, fullMessage, name, debugId, issues);
    }
}
