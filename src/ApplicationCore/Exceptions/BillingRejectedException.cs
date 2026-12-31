using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing system understood the request and refused it.
/// </summary>
public class BillingRejectedException : BillingException
{
    public BillingRejectedException(IReadOnlyList<string> errors, bool isDuplicateReference = false)
        : base(errors.Count > 0 ? string.Join(" ", errors) : "The billing system rejected the request.")
    {
        Errors = errors;
        IsDuplicateReference = isDuplicateReference;
    }

    public IReadOnlyList<string> Errors { get; }

    /// <summary>True when a record with the same unique reference already exists.</summary>
    public bool IsDuplicateReference { get; }
}
