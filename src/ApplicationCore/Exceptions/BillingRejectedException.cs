using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing system understood the request and refused it. Repeating it unchanged will not help.
/// </summary>
public class BillingRejectedException : Exception
{
    public BillingRejectedException(IReadOnlyCollection<string> errors)
        : base(errors.Count > 0 ? string.Join(" ", errors) : "The billing system rejected the request.")
    {
        Errors = errors;
    }

    public IReadOnlyCollection<string> Errors { get; }
}
