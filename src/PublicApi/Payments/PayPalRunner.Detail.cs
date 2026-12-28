using System.Linq;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Errors;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed partial class PayPalRunner
{
    /// <summary>The provider's error name + issue codes for operations where a caller can act on them. No request data is echoed.</summary>
    private static string? ExtractDetail(ApiException ex)
    {
        switch (ex)
        {
            case ApiException<AuthorizeOrderError> a when a.Error.TryGetError(out var e):
                return $"{e.Name}: {string.Join(", ", (e.Details ?? []).Select(d => d.Field != null ? $"{d.Issue}({d.Field})" : d.Issue))}";
            case ApiException<CaptureAuthorizedPaymentError> c when c.Error.TryGetError(out var e):
                return $"{e.Name}: {string.Join(", ", (e.Details ?? []).Select(d => d.Field != null ? $"{d.Issue}({d.Field})" : d.Issue))}";
            case ApiException<ReauthorizePaymentError> r when r.Error.TryGetError(out var e):
                return $"{e.Name}: {string.Join(", ", (e.Details ?? []).Select(d => d.Field != null ? $"{d.Issue}({d.Field})" : d.Issue))}";
            case ApiException<RefundCapturedPaymentError> f when f.Error.TryGetError(out var e):
                return $"{e.Name}: {string.Join(", ", (e.Details ?? []).Select(d => d.Field != null ? $"{d.Issue}({d.Field})" : d.Issue))}";
            case ApiException<CreateSetupTokenError> s when s.Error.TryGetErrorPaymentMethodTokens(out var e):
                return $"{e.Name}: {string.Join(", ", (e.Details ?? []).Select(d => d.Field != null ? $"{d.Issue}({d.Field})" : d.Issue))}";
            case ApiException<CreatePaymentTokenError> p when p.Error.TryGetErrorPaymentMethodTokens(out var e):
                return $"{e.Name}: {string.Join(", ", (e.Details ?? []).Select(d => d.Field != null ? $"{d.Issue}({d.Field})" : d.Issue))}";
            default:
                return null;
        }
    }
}
