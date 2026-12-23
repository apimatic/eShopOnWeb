using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing system understood the request but refused it, e.g. because of a validation error.
/// </summary>
public class BillingRequestRejectedException : Exception
{
    public BillingRequestRejectedException(params string[] errors)
        : base(errors.Length > 0 ? string.Join(" ", errors) : "The billing system rejected the request.")
    {
        Errors = errors;
    }

    public IReadOnlyList<string> Errors { get; }

    /// <summary>
    /// True when the rejection looks like a reference that is already in use. Only a hint that a concurrent
    /// request may be in flight: always confirm by looking the reference up.
    /// </summary>
    public bool IsReferenceConflict => Errors.Any(e => e.StartsWith("Reference", StringComparison.OrdinalIgnoreCase));
}
