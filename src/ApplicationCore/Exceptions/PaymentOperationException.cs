using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class PaymentOperationException : Exception
{
    public int StatusCode { get; }

    public PaymentOperationException(int statusCode, string message) : base(message)
    {
        StatusCode = statusCode;
    }
}
