using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A failure to be answered with <see cref="Status"/> and a caller-safe <see cref="Exception.Message"/>.</summary>
public class BillingException : Exception
{
    public int Status { get; }

    public BillingException(int status, string message, Exception? inner = null) : base(message, inner)
    {
        Status = status;
    }
}
