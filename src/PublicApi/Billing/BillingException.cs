using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>An outcome the endpoint reports as an HTTP status with a human reason.</summary>
public class BillingException : Exception
{
    public int Status { get; }

    public BillingException(int status, string reason, Exception? inner = null) : base(reason, inner)
    {
        Status = status;
    }
}
