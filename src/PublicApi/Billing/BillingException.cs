using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A refusal the endpoint answers with a status code and a reason.</summary>
public class BillingException : Exception
{
    public int Status { get; }

    public BillingException(int status, string message, Exception? inner = null) : base(message, inner)
    {
        Status = status;
    }
}
