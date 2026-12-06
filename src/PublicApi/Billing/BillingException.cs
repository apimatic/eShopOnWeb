using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The app (or Maxio) cannot carry out a request: answered by the API as a 4xx/5xx status with a reason.
/// </summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}
