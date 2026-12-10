namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public enum PaymentStatus
{
    /// <summary>An authorization request is being sent to the provider.</summary>
    Authorizing = 0,
    /// <summary>The order total is held on the card.</summary>
    Authorized = 1,
    /// <summary>The provider accepted the authorization but has not confirmed the hold yet.</summary>
    AuthorizationPending = 2,
    /// <summary>The card or the provider refused the authorization; the shopper can pay again.</summary>
    Declined = 3,
    /// <summary>The provider asked for shopper approval in a browser (e.g. 3-D Secure); not supported.</summary>
    ActionRequired = 4,
    /// <summary>A capture request is being sent to the provider.</summary>
    Capturing = 5,
    /// <summary>The money was taken.</summary>
    Captured = 6,
    /// <summary>The provider accepted the capture but has not completed it yet.</summary>
    CapturePending = 7,
    /// <summary>The hold is being released.</summary>
    Voiding = 8,
    /// <summary>The hold was released; no money moved.</summary>
    Voided = 9,
    /// <summary>The hold expired and the provider would not renew it; the shopper must pay again.</summary>
    AuthorizationExpired = 10,
    /// <summary>Part of the captured amount was returned.</summary>
    PartiallyRefunded = 11,
    /// <summary>All of the captured amount was returned.</summary>
    Refunded = 12,
    /// <summary>A provider call may have taken effect but its result could not be read; see PendingOperation.</summary>
    OutcomeUnknown = 13
}
