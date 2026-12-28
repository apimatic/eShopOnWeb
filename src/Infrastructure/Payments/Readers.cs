using PayPalServerSdk.Errors;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

/// <summary>Reads the typed error body of each operation (accessor names come from the SDK map).</summary>
internal static class Readers
{
    public static PayPalErr R(CreateOrderError e) => e.TryGetError(out var x) ? PayPalCalls.From(x) : default;
    public static PayPalErr R(AuthorizeOrderError e) => e.TryGetError(out var x) ? PayPalCalls.From(x) : default;
    public static PayPalErr R(GetOrderError e) => e.TryGetError(out var x) ? PayPalCalls.From(x) : default;
    public static PayPalErr R(GetAuthorizedPaymentError e) => e.TryGetError(out var x) ? PayPalCalls.From(x) : default;
    public static PayPalErr R(CaptureAuthorizedPaymentError e) => e.TryGetError(out var x) ? PayPalCalls.From(x) : default;
    public static PayPalErr R(ReauthorizePaymentError e) => e.TryGetError(out var x) ? PayPalCalls.From(x) : default;
    public static PayPalErr R(VoidPaymentError e) => e.TryGetError(out var x) ? PayPalCalls.From(x) : default;
    public static PayPalErr R(RefundCapturedPaymentError e) => e.TryGetError(out var x) ? PayPalCalls.From(x) : default;
    public static PayPalErr R(GetCapturedPaymentError e) => e.TryGetError(out var x) ? PayPalCalls.From(x) : default;
    public static PayPalErr R(CreateSetupTokenError e) => e.TryGetErrorPaymentMethodTokens(out var x) ? PayPalCalls.From(x) : default;
    public static PayPalErr R(CreatePaymentTokenError e) => e.TryGetErrorPaymentMethodTokens(out var x) ? PayPalCalls.From(x) : default;
    public static PayPalErr R(DeletePaymentTokenError e) => e.TryGetErrorPaymentMethodTokens(out var x) ? PayPalCalls.From(x) : default;
}
