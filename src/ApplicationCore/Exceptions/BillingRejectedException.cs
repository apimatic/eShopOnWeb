using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing system understood the request and refused it.
/// </summary>
public class BillingRejectedException : Exception
{
    public BillingRejectedException(IReadOnlyList<string> errors, bool referenceTaken)
        : base($"The billing system rejected the request: {string.Join("; ", errors)}")
    {
        ReferenceTaken = referenceTaken;
    }

    /// <summary>
    /// True when the refusal was caused by another record already holding the requested reference.
    /// </summary>
    public bool ReferenceTaken { get; }
}
