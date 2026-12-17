using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class PaymentProviderException : Exception
{
    public PaymentProviderException(string message,
        int statusCode,
        string? errorName = null,
        string? debugId = null,
        string? issue = null,
        bool isDecline = false,
        Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        ErrorName = errorName;
        DebugId = debugId;
        Issue = issue;
        IsDecline = isDecline;
    }

    public int StatusCode { get; }
    public string? ErrorName { get; }
    public string? DebugId { get; }
    public string? Issue { get; }
    public bool IsDecline { get; }
}
