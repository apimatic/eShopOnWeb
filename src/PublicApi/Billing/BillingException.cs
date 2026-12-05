using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The app (or Maxio) cannot carry out a request: answered as <see cref="StatusCode"/> with the reason.
/// </summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}
