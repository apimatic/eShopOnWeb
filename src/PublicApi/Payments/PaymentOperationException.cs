using System;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class PaymentOperationException : Exception
{
    public PaymentOperationException(int statusCode, string code, string message)
        : base(message)
    {
        StatusCode = statusCode;
        Code = code;
    }

    public int StatusCode { get; }
    public string Code { get; }
}
