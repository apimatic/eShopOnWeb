using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing integration is missing settings, or its settings do not work (bad credentials, unknown catalog).
/// The message is meant for operators and must not be shown to shoppers.
/// </summary>
public class BillingNotConfiguredException : BillingException
{
    public BillingNotConfiguredException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}
