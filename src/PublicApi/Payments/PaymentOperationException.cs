using System;

namespace Microsoft.eShopWeb.PublicApi.Payments;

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
