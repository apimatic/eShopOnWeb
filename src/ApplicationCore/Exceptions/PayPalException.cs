using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class PayPalException : Exception
{
    public PayPalException(int statusCode, string errorName, string message,
        IReadOnlyList<string>? issues = null, string? debugId = null)
        : base(BuildMessage(errorName, message, issues, debugId))
    {
        StatusCode = statusCode;
        ErrorName = errorName;
        ErrorMessage = message;
        Issues = issues ?? Array.Empty<string>();
        DebugId = debugId;
    }

    public int StatusCode { get; }
    public string ErrorName { get; }
    public string ErrorMessage { get; }
    public IReadOnlyList<string> Issues { get; }
    public string? DebugId { get; }

    public bool HasIssue(string token)
    {
        return Issues.Any(i => i.Contains(token, StringComparison.OrdinalIgnoreCase));
    }

    private static string BuildMessage(string errorName, string message, IReadOnlyList<string>? issues, string? debugId)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(errorName)) parts.Add(errorName);
        if (!string.IsNullOrWhiteSpace(message)) parts.Add(message);
        if (issues is { Count: > 0 }) parts.Add(string.Join("; ", issues));
        if (!string.IsNullOrWhiteSpace(debugId)) parts.Add($"debug_id={debugId}");
        return string.Join(" - ", parts);
    }
}
