using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioBillingException : Exception
{
    public MaxioBillingException(int statusCode, string code, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        Code = code;
    }

    public int StatusCode { get; }
    public string Code { get; }
}
