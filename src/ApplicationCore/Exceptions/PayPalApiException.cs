using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class PayPalApiException : Exception
{
    public PayPalApiException(
        int statusCode,
        string? name,
        string message,
        IReadOnlyList<string>? issues = null,
        string? debugId = null)
        : base(message)
    {
        StatusCode = statusCode;
        Name = name;
        Issues = issues ?? Array.Empty<string>();
        DebugId = debugId;
    }

    public int StatusCode { get; }
    public string? Name { get; }
    public IReadOnlyList<string> Issues { get; }
    public string? DebugId { get; }

    public bool HasIssue(string issue) =>
        Issues.Any(i => string.Equals(i, issue, StringComparison.OrdinalIgnoreCase));
}
