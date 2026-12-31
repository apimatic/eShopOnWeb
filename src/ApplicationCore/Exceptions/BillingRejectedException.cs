using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing system understood the request and refused it. The errors are suitable for showing to the caller.
/// </summary>
public class BillingRejectedException : Exception
{
    public BillingRejectedException(params string[] errors) : base(string.Join(" ", errors))
    {
        Errors = errors;
    }

    public IReadOnlyList<string> Errors { get; }
}
