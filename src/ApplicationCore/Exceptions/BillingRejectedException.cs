using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>The billing system understood the request and refused it. The message is safe to show the caller.</summary>
public class BillingRejectedException : Exception
{
    public BillingRejectedException(IEnumerable<string> errors) : base(string.Join(" ", errors))
    {
    }
}
