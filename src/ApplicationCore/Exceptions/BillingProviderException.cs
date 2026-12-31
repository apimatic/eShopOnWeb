using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing system could not be used: it is unreachable, failing, misconfigured or returned something
/// unexpected. When thrown by a create operation, the record may or may not have been created.
/// </summary>
public class BillingProviderException : Exception
{
    public BillingProviderException(string message, bool isTransient, Exception? innerException = null)
        : base(message, innerException)
    {
        IsTransient = isTransient;
    }

    /// <summary>True when the same request may succeed if repeated later.</summary>
    public bool IsTransient { get; }
}
