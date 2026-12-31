using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing system understood the request and refused it.
/// </summary>
public class BillingRejectedException : Exception
{
    /// <summary>True when the refusal was because a record with the same reference already exists.</summary>
    public bool IsDuplicateReference { get; }

    public BillingRejectedException(IReadOnlyCollection<string> errors, bool isDuplicateReference = false)
        : base(errors.Count > 0 ? string.Join(" ", errors) : "The billing system rejected the request.")
    {
        IsDuplicateReference = isDuplicateReference;
    }
}
