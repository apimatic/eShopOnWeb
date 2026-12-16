using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class PaymentOperationException : Exception
{
    public PaymentOperationException(int statusCode, string code, string message, object? details = null)
        : base(message)
    {
        StatusCode = statusCode;
        Code = code;
        Details = details;
    }

    public int StatusCode { get; }
    public string Code { get; }
    public object? Details { get; }
}

public class PayPalApiException : Exception
{
    public PayPalApiException(int statusCode, string? errorName, string message,
        IEnumerable<string>? issues = null, string? debugId = null)
        : base(message)
    {
        StatusCode = statusCode;
        ErrorName = errorName;
        Issues = issues?.ToList() ?? new List<string>();
        DebugId = debugId;
    }

    public int StatusCode { get; }
    public string? ErrorName { get; }
    public IReadOnlyList<string> Issues { get; }
    public string? DebugId { get; }

    public bool HasIssue(string issue) =>
        Issues.Any(i => string.Equals(i, issue, StringComparison.OrdinalIgnoreCase));
}
