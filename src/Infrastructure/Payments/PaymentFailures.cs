using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public static class PaymentFailures
{
    /// <summary>One mapping from a PayPal failure to the status the caller sees, used by every operation.</summary>
    public static PaymentException Translate(PayPalCallException ex)
    {
        if (ex.OutcomeUnknown)
            return PaymentException.Upstream(
                $"PayPal did not confirm {ex.Operation}; its outcome is unknown. Repeat the same request: it is safe and will return the original result.", ex);
        if (ex.HttpStatus is null or 401 or 403 or >= 500)
            return PaymentException.Upstream(
                ex.ErrorName == "AUTHENTICATION"
                    ? "The payment provider is unavailable (application credentials problem). Contact an operator."
                    : $"The payment provider is unavailable ({ex.Operation}).", ex);
        return PaymentException.Rejected(ex.Message, ex);
    }
}
