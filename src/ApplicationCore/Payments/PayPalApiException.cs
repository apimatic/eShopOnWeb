using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public class PayPalApiException : Exception
{
    public PayPalApiException(
        int statusCode,
        string name,
        string message,
        string? debugId = null,
        IReadOnlyList<string>? details = null)
        : base(message)
    {
        StatusCode = statusCode;
        ErrorName = name;
        DebugId = debugId;
        Details = details ?? Array.Empty<string>();
    }

    public int StatusCode { get; }
    public string ErrorName { get; }
    public string? DebugId { get; }
    public IReadOnlyList<string> Details { get; }

    public string CombinedDetail => string.Join(" | ", Details);
}
