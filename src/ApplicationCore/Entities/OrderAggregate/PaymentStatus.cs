namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

/// <summary>
/// The application's view of an order's payment. Provider-reported statuses are kept verbatim
/// alongside (see <see cref="OrderPayment"/>), this is the summarised state the app acts on.
/// </summary>
public enum PaymentStatus
{
    /// <summary>An authorization request is being sent.</summary>
    Authorizing = 0,

    /// <summary>The provider answered the last attempt with a definite refusal; the shopper may retry.</summary>
    Failed = 1,

    /// <summary>The connection failed after the provider may have acted; the next request on the order settles it.</summary>
    OutcomeUnknown = 2,

    /// <summary>The provider holds the authorization but has not approved it yet.</summary>
    AuthorizationPending = 3,

    /// <summary>The order total is on hold.</summary>
    Authorized = 4,

    /// <summary>The hold was released (voided) — no money moved.</summary>
    Voided = 5,

    /// <summary>The held funds were captured and are pending settlement at the provider.</summary>
    CapturePending = 6,

    /// <summary>The held funds were captured.</summary>
    Captured = 7,

    /// <summary>Part of the captured amount was refunded.</summary>
    PartiallyRefunded = 8,

    /// <summary>The whole captured amount was refunded.</summary>
    Refunded = 9,
}
