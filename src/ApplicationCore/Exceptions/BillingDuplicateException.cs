using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing system already holds, or is already creating, a record with the same reference.
/// </summary>
public class BillingDuplicateException : Exception
{
    public BillingDuplicateException(string reference)
        : base($"A billing record with reference '{reference}' already exists.")
    {
    }
}
