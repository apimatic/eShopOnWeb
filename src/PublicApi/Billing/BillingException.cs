using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The app (or Maxio) cannot carry out the request; carries the 4xx/5xx status and the reason for the caller.
/// </summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}
