using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing system understood the request and refused it.
/// </summary>
public class BillingRejectedException : Exception
{
    public BillingRejectedException(IReadOnlyList<string> errors)
        : base(errors.Count > 0 ? string.Join(" ", errors) : "The billing provider rejected the request")
    {
        Errors = errors;
    }

    public IReadOnlyList<string> Errors { get; }
}
