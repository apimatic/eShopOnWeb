using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing system understood the request and refused it. Nothing was changed.
/// </summary>
public class BillingRequestRejectedException : Exception
{
    public BillingRequestRejectedException(IReadOnlyCollection<string> errors)
        : base(errors.Count > 0 ? string.Join(" ", errors) : "The billing system rejected the request.")
    {
    }
}
