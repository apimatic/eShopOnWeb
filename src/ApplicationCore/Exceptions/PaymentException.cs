using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class PaymentException : Exception
{
    public int StatusCode { get; }

    public PaymentException(int statusCode, string message) : base(message)
    {
        StatusCode = statusCode;
    }
}

public class PayPalApiException : Exception
{
    public int PayPalStatusCode { get; }
    public string ErrorName { get; }
    public string ErrorMessage { get; }
    public string? DebugId { get; }
    public IReadOnlyList<string> Issues { get; }
    public string Operation { get; }

    public PayPalApiException(
        string operation,
        int payPalStatusCode,
        string errorName,
        string errorMessage,
        string? debugId,
        IReadOnlyList<string> issues)
        : base(BuildMessage(operation, payPalStatusCode, errorName, errorMessage, debugId, issues))
    {
        Operation = operation;
        PayPalStatusCode = payPalStatusCode;
        ErrorName = errorName;
        ErrorMessage = errorMessage;
        DebugId = debugId;
        Issues = issues;
    }

    public bool HasIssue(string issue)
    {
        foreach (var item in Issues)
        {
            if (string.Equals(item, issue, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string BuildMessage(
        string operation,
        int payPalStatusCode,
        string errorName,
        string errorMessage,
        string? debugId,
        IReadOnlyList<string> issues)
    {
        var message = $"PayPal {operation} failed ({payPalStatusCode})";
        if (!string.IsNullOrWhiteSpace(errorName))
        {
            message += $": {errorName}";
        }

        if (!string.IsNullOrWhiteSpace(errorMessage))
        {
            message += $" - {errorMessage}";
        }

        if (issues.Count > 0)
        {
            message += $" [{string.Join(", ", issues)}]";
        }

        if (!string.IsNullOrWhiteSpace(debugId))
        {
            message += $" (debug_id: {debugId})";
        }

        return message;
    }
}
