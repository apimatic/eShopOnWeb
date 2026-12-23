using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing system understood the request and refused it.
/// </summary>
public class BillingRequestRejectedException : Exception
{
    public BillingRequestRejectedException(string message) : base(message)
    {
    }

    /// <summary>The request was refused because its reference is already in use.</summary>
    public bool IsDuplicateReference { get; init; }
}
