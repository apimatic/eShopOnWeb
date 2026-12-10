using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public enum PaymentActionOutcome
{
    /// <summary>The action was performed now.</summary>
    Succeeded,
    /// <summary>The action had already been performed; nothing was sent to PayPal again.</summary>
    AlreadyDone,
    /// <summary>PayPal declined / rejected it (card declined, refund refused, ...). See the message.</summary>
    Declined,
    /// <summary>PayPal requires shopper approval in a browser, which this API does not support.</summary>
    PayerActionRequired,
    /// <summary>PayPal accepted it but it is not final yet (review / pending settlement).</summary>
    Pending,
    /// <summary>The outcome at PayPal is unknown; repeating the same request settles it without acting twice.</summary>
    OutcomeUnknown
}

public sealed record PaymentActionResult(Order Order, PaymentActionOutcome Outcome, string? Message = null, PaymentRefund? Refund = null);
