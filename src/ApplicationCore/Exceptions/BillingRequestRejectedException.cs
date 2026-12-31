using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing system understood the request and refused it; repeating it unchanged will not help.
/// </summary>
public class BillingRequestRejectedException : Exception
{
    public BillingRequestRejectedException(IReadOnlyCollection<string> errors)
        : base(errors.Count > 0
            ? $"The billing system rejected the request: {string.Join(" ", errors)}"
            : "The billing system rejected the request.")
    {
    }
}
