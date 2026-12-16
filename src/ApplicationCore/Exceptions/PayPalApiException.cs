using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class PayPalApiException : Exception
{
    public PayPalApiException(int statusCode, string errorName, string message, string? debugId = null, IEnumerable<string>? issues = null)
        : base(message)
    {
        StatusCode = statusCode;
        ErrorName = errorName;
        DebugId = debugId;
        Issues = issues?.ToList() ?? new List<string>();
    }

    public int StatusCode { get; }
    public string ErrorName { get; }
    public string? DebugId { get; }
    public IReadOnlyList<string> Issues { get; }

    public string CombinedDescription()
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(ErrorName)) parts.Add(ErrorName);
        if (!string.IsNullOrWhiteSpace(Message)) parts.Add(Message);
        if (Issues.Count > 0) parts.Add(string.Join(", ", Issues));
        if (!string.IsNullOrWhiteSpace(DebugId)) parts.Add($"debug_id={DebugId}");
        return string.Join(" | ", parts);
    }
}
