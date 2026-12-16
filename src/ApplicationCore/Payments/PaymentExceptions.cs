using System;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public class PayPalPayerActionRequiredException : Exception
{
    public PayPalPayerActionRequiredException(string message) : base(message)
    {
    }
}

public class PaymentOperationException : Exception
{
    public PaymentOperationException(int statusCode, string code, string message) : base(message)
    {
        StatusCode = statusCode;
        Code = code;
    }

    public int StatusCode { get; }
    public string Code { get; }
}
