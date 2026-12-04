using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A request the application cannot carry out; the middleware answers with <see cref="Status"/>.</summary>
public class BillingException : Exception
{
    public int Status { get; }

    public BillingException(int status, string message, Exception? inner = null) : base(message, inner)
    {
        Status = status;
    }
}

/// <summary>Maxio did not answer usably; for a write the outcome is unknown and must be settled.</summary>
public sealed class MaxioUnreachableException : BillingException
{
    public MaxioUnreachableException(string message, Exception inner) : base(503, message, inner) { }
}
