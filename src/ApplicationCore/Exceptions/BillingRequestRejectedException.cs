using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing system understood the request and refused it. Repeating it unchanged will not help.
/// </summary>
public class BillingRequestRejectedException : Exception
{
    public BillingRequestRejectedException(string message, bool isReferenceTaken = false) : base(message)
    {
        IsReferenceTaken = isReferenceTaken;
    }

    /// <summary>
    /// True when the refusal means a record with the same reference already exists, or is being created right now.
    /// </summary>
    public bool IsReferenceTaken { get; }
}
