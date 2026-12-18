using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class BillingRequestException : Exception
{
    public BillingRequestException(int statusCode, string message) : base(message)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }
}
