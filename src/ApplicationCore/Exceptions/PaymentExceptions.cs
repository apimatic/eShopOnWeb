using System;
using System.Net;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class NotFoundException : Exception
{
    public NotFoundException(string message) : base(message) { }
}

public class ForbiddenException : Exception
{
    public ForbiddenException(string message) : base(message) { }
}

public class ValidationException : Exception
{
    public ValidationException(string message) : base(message) { }
}

public class ConflictException : Exception
{
    public ConflictException(string message) : base(message) { }
}

public class PaymentOperationException : Exception
{
    public PaymentOperationException(string message, int statusCode = 409) : base(message)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }
}

public class PayPalApiException : Exception
{
    public PayPalApiException(HttpStatusCode statusCode, string errorName, string message,
        string? issue, string? description, string? debugId, string? rawBody = null)
        : base(BuildMessage(statusCode, errorName, message, issue, description, debugId))
    {
        PayPalStatusCode = statusCode;
        ErrorName = errorName;
        Issue = issue;
        Description = description;
        DebugId = debugId;
        RawBody = rawBody;
    }

    public HttpStatusCode PayPalStatusCode { get; }
    public string ErrorName { get; }
    public string? Issue { get; }
    public string? Description { get; }
    public string? DebugId { get; }
    public string? RawBody { get; }

    public bool HasIssue(params string[] issues)
    {
        if (string.IsNullOrWhiteSpace(Issue)) return false;
        foreach (var candidate in issues)
        {
            if (string.Equals(Issue, candidate, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static string BuildMessage(HttpStatusCode statusCode, string errorName, string message,
        string? issue, string? description, string? debugId)
    {
        var text = $"PayPal API error {(int)statusCode}";
        if (!string.IsNullOrWhiteSpace(errorName)) text += $" {errorName}";
        if (!string.IsNullOrWhiteSpace(issue)) text += $" [{issue}]";
        if (!string.IsNullOrWhiteSpace(description)) text += $": {description}";
        else if (!string.IsNullOrWhiteSpace(message)) text += $": {message}";
        if (!string.IsNullOrWhiteSpace(debugId)) text += $" (debug_id: {debugId})";
        return text;
    }
}
