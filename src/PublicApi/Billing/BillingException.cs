using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A request the app cannot carry out; the endpoint answers it with <see cref="Status"/> and the message as the reason.</summary>
public class BillingException : Exception
{
    public BillingException(int status, string message, bool fromMaxio = false, Exception? inner = null) : base(message, inner)
    {
        Status = status;
        FromMaxio = fromMaxio;
    }

    public int Status { get; }

    /// <summary>True when the failure came from the Maxio call itself (refusal, transport failure, timeout).</summary>
    public bool FromMaxio { get; }
}
