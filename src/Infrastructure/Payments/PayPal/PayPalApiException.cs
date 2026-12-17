using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;

namespace Microsoft.eShopWeb.Infrastructure.Payments.PayPal;

public class PayPalApiException : Exception
{
    public PayPalApiException(
        HttpStatusCode statusCode,
        string message,
        string? errorName = null,
        string? debugId = null,
        IReadOnlyList<string>? issues = null)
        : base(message)
    {
        StatusCode = statusCode;
        ErrorName = errorName;
        DebugId = debugId;
        Issues = issues ?? Array.Empty<string>();
    }

    public HttpStatusCode StatusCode { get; }
    public string? ErrorName { get; }
    public string? DebugId { get; }
    public IReadOnlyList<string> Issues { get; }

    public string SafeSummary()
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(ErrorName))
        {
            parts.Add(ErrorName!);
        }
        if (!string.IsNullOrWhiteSpace(Message))
        {
            parts.Add(Message);
        }
        if (Issues.Count > 0)
        {
            parts.Add(string.Join("; ", Issues));
        }
        return string.Join(" - ", parts);
    }
}
