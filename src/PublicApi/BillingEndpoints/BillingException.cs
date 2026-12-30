using System;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// The app (or Maxio) can't carry out a request. Carries the HTTP status and the reason given to the caller.
/// </summary>
public class BillingException : Exception
{
    public int Status { get; }

    public BillingException(int status, string reason, Exception? inner = null) : base(reason, inner)
    {
        Status = status;
    }
}
