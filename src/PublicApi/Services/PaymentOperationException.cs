using System;

namespace Microsoft.eShopWeb.PublicApi.Services;

public class PaymentOperationException : Exception
{
    public PaymentOperationException(
        int statusCode,
        string message,
        string? code = null,
        string? debugId = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        Code = code;
        DebugId = debugId;
    }

    public int StatusCode { get; }
    public string? Code { get; }
    public string? DebugId { get; }
}
