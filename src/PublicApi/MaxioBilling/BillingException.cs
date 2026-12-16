using System;

namespace Microsoft.eShopWeb.PublicApi.MaxioBilling;

public class BillingException : Exception
{
    public BillingException(int statusCode, string message) : base(message)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }
}
