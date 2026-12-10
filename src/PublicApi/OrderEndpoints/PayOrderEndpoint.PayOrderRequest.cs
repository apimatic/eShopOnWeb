namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

/// <summary>Pay with exactly one of: one-off card details, or one of the caller's saved cards.</summary>
public class PayOrderRequest : BaseRequest
{
    public CardInputDto? Card { get; set; }
    public int? PaymentMethodId { get; set; }

    public override string ToString() => $"PayOrderRequest(card: {(Card is null ? "none" : "redacted")}, paymentMethodId: {PaymentMethodId})";
}
