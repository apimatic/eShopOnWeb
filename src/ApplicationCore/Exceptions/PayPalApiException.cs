using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class PayPalApiException : Exception
{
    public PayPalApiException(
        int statusCode,
        string name,
        string message,
        string? debugId = null,
        IReadOnlyList<string>? issues = null)
        : base(message)
    {
        StatusCode = statusCode;
        Name = name;
        DebugId = debugId;
        Issues = issues ?? Array.Empty<string>();
    }

    public int StatusCode { get; }
    public string Name { get; }
    public string? DebugId { get; }
    public IReadOnlyList<string> Issues { get; }

    public string ToOperatorMessage()
    {
        if (Issues.Count == 0)
        {
            return string.IsNullOrWhiteSpace(Message) ? Name : $"{Name}: {Message}";
        }

        return $"{Name}: {string.Join("; ", Issues)}";
    }
}
