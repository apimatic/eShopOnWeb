using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing system already holds a record with the reference we tried to create.
/// </summary>
public class DuplicateBillingReferenceException : Exception
{
    public DuplicateBillingReferenceException(string reference) : base($"The billing reference '{reference}' is already in use")
    {
    }
}
