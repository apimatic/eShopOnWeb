using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// A PayPal call failed. Carries the provider status and correlation id so operators can
/// act on the failure without exposing internal SDK details to the shopper.
/// </summary>
public class PaymentProviderException : Exception
{
    public PaymentProviderException(
        string message,
        int? statusCode = null,
        string? providerCode = null,
        string? debugId = null,
        bool requiresShopperAction = false,
        Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        ProviderCode = providerCode;
        DebugId = debugId;
        RequiresShopperAction = requiresShopperAction;
    }

    public int? StatusCode { get; }
    public string? ProviderCode { get; }
    public string? DebugId { get; }

    /// <summary>
    /// True when PayPal requires a shopper to approve the payment in a browser (e.g. 3DS/SCA).
    /// This integration intentionally does not build an approval round-trip.
    /// </summary>
    public bool RequiresShopperAction { get; }
}
