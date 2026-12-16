using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.PublicApi.OrdersEndpoints;

public class PayOrderRequest : CardRequest
{
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int? PaymentMethodId { get; set; }

    public string? PaymentMethod { get; set; }
    public string? SavedPaymentMethodId { get; set; }
    public CardRequest? Card { get; set; }

    public int? ResolvePaymentMethodId()
    {
        if (PaymentMethodId.HasValue)
        {
            return PaymentMethodId;
        }
        var raw = PaymentMethod ?? SavedPaymentMethodId;
        if (!string.IsNullOrWhiteSpace(raw) && int.TryParse(raw, out var id))
        {
            return id;
        }
        return null;
    }

    public PayOrderInput ToInput()
    {
        var cardInput = Card is not null && (Card.HasAnyCardDetails() || Card.Name is not null || Card.CardholderName is not null)
            ? Card.ToCardInput()
            : HasAnyCardDetails() || Name is not null || CardholderName is not null
                ? ToCardInput()
                : null;

        return new PayOrderInput
        {
            PaymentMethodId = ResolvePaymentMethodId(),
            Card = cardInput
        };
    }
}
