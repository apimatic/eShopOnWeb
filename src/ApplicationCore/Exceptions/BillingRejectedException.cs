using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing provider refused the request; nothing was created.
/// </summary>
public class BillingRejectedException : Exception
{
    public BillingRejectedException(IReadOnlyList<string> errors, Exception? innerException = null)
        : base(errors.Count > 0
            ? $"The billing provider rejected the request: {string.Join("; ", errors)}"
            : "The billing provider rejected the request.", innerException)
    {
    }
}
