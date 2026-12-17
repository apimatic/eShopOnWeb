using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class PaymentOperationException : Exception
{
    public PaymentOperationException(int statusCode, string code, string message, string? debugId = null, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        Code = code;
        DebugId = debugId;
    }

    public int StatusCode { get; }
    public string Code { get; }
    public string? DebugId { get; }
}
