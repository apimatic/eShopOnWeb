using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing provider could not fulfil a request. The message is for operators, not for shoppers.
/// </summary>
public class BillingProviderException : Exception
{
    public BillingProviderException(string message, bool isUnavailable, Exception? innerException = null)
        : base(message, innerException)
    {
        IsUnavailable = isUnavailable;
    }

    /// <summary>
    /// True when billing is temporarily out of reach and trying again later may help; false when the provider
    /// answered with something this application did not expect.
    /// </summary>
    public bool IsUnavailable { get; }
}
