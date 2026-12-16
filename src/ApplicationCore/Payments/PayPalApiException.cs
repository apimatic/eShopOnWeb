using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public class PayPalApiException : Exception
{
    public PayPalApiException(int statusCode, string operation, string? errorName, string? message,
        string? debugId, IEnumerable<PayPalErrorDetail>? details = null)
        : base(BuildMessage(operation, statusCode, errorName, message, debugId, details))
    {
        StatusCode = statusCode;
        Operation = operation;
        ErrorName = errorName;
        DebugId = debugId;
    }

    public int StatusCode { get; }
    public string Operation { get; }
    public string? ErrorName { get; }
    public string? DebugId { get; }

    private static string BuildMessage(string operation, int statusCode, string? errorName, string? message,
        string? debugId, IEnumerable<PayPalErrorDetail>? details)
    {
        var detailText = details?
            .Where(d => !string.IsNullOrWhiteSpace(d.Issue) || !string.IsNullOrWhiteSpace(d.Description))
            .Select(d => string.IsNullOrWhiteSpace(d.Issue) ? d.Description : $"{d.Issue}: {d.Description}")
            .Take(5)
            .ToList();

        var text = $"PayPal {operation} failed with HTTP {statusCode}";
        if (!string.IsNullOrWhiteSpace(errorName))
        {
            text += $" ({errorName})";
        }
        if (!string.IsNullOrWhiteSpace(message))
        {
            text += $": {message}";
        }
        if (detailText is { Count: > 0 })
        {
            text += $" [{string.Join("; ", detailText)}]";
        }
        if (!string.IsNullOrWhiteSpace(debugId))
        {
            text += $" (debug_id: {debugId})";
        }
        return text;
    }
}
