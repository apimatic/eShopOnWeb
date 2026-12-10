namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public enum PaymentStatus
{
    /// <summary>An authorization attempt has been started; its outcome is not known yet.</summary>
    Authorizing = 0,
    /// <summary>Funds are held at PayPal and can be captured.</summary>
    Authorized = 1,
    /// <summary>PayPal placed the authorization under review; it cannot be captured until PayPal clears it.</summary>
    AuthorizationPending = 2,
    /// <summary>PayPal asked for shopper approval in a browser (e.g. 3-D Secure). Not supported by this API.</summary>
    PayerActionRequired = 3,
    /// <summary>The card was declined or PayPal rejected the payment.</summary>
    Declined = 4,
    /// <summary>The hold lapsed and could not be renewed; the shopper must pay again.</summary>
    AuthorizationExpired = 5,
    /// <summary>The hold was released (order cancelled); no money moved.</summary>
    Voided = 6,
    /// <summary>The funds were captured.</summary>
    Captured = 7,
    /// <summary>The capture was accepted by PayPal but is still pending settlement.</summary>
    CapturePending = 8,
    PartiallyRefunded = 9,
    Refunded = 10,
    /// <summary>PayPal could not process the attempt for a reason that is not a card decline (e.g. PayPal unavailable).</summary>
    Failed = 11
}

/// <summary>
/// A PayPal write whose outcome is not yet known (connection dropped after the request may have
/// reached PayPal). Repeating the same operation settles it by replaying the same PayPal-Request-Id.
/// </summary>
public enum UnsettledPaymentOperation
{
    None = 0,
    Authorize = 1,
    Capture = 2,
    Void = 3
}

public enum RefundStatus
{
    /// <summary>Recorded locally and reserved against the captured amount; PayPal not yet answered.</summary>
    Requested = 0,
    Pending = 1,
    Completed = 2,
    Failed = 3,
    /// <summary>The refund call's outcome is unknown; repeating the request with the same idempotency key settles it.</summary>
    Unknown = 4
}
