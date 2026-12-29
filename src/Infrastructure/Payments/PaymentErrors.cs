using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public static class PaymentErrors
{
    /// <summary>One mapping from PayPal failures to caller-facing failures, used at every call site.</summary>
    public static PaymentException From(PayPalCallException ex)
    {
        var debug = ex.Info?.DebugId;
        if (ex.OutcomeUnknown)
            return new PaymentException(PaymentErrorKind.OutcomeUnknown,
                "PayPal did not confirm the outcome of this operation. Repeat the same request: it is safe and will settle against PayPal's record.", debug, ex);
        if (ex.CredentialFailure || ex.HttpStatus is 401 or 403)
            return new PaymentException(PaymentErrorKind.UpstreamFailure, "The payment provider is currently unavailable.", debug, ex);
        if (ex.HttpStatus is 429 or >= 500 || ex.HttpStatus is null)
            return new PaymentException(PaymentErrorKind.UpstreamFailure, "The payment provider is temporarily unavailable.", debug, ex);
        if (ex.HasIssue("DECLINED", "INSTRUMENT_DECLINED", "CARD_"))
            return new PaymentException(PaymentErrorKind.PaymentDeclined, $"The card was declined by PayPal ({ex.Describe()}).", debug, ex);
        if (ex.HttpStatus == 404)
            return new PaymentException(PaymentErrorKind.NotFound, $"PayPal could not find the referenced resource ({ex.Describe()}).", debug, ex);
        if (ex.HttpStatus == 409)
            return new PaymentException(PaymentErrorKind.Conflict, $"PayPal reports a conflicting state ({ex.Describe()}).", debug, ex);
        return new PaymentException(PaymentErrorKind.Unprocessable, $"PayPal rejected the request ({ex.Describe()}).", debug, ex);
    }
}
