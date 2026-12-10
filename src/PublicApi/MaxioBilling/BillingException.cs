using System;

namespace Microsoft.eShopWeb.PublicApi.MaxioBilling;

/// <summary>A failure the endpoint reports to the caller as an HTTP status with a reason.</summary>
public class BillingException : Exception
{
    public int Status { get; }
    public BillingException(int status, string message, Exception? inner = null) : base(message, inner) => Status = status;
}
