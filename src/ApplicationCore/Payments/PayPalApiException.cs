using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public class PayPalApiException : Exception
{
    public PayPalApiException(int statusCode, string message, string? errorName = null, string? debugId = null, IReadOnlyList<string>? issues = null)
        : base(message)
    {
        StatusCode = statusCode;
        ErrorName = errorName;
        DebugId = debugId;
        Issues = issues ?? Array.Empty<string>();
    }

    public int StatusCode { get; }
    public string? ErrorName { get; }
    public string? DebugId { get; }
    public IReadOnlyList<string> Issues { get; }

    public string IssueSummary => Issues.Count > 0 ? string.Join("; ", Issues) : string.Empty;
}
