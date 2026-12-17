using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodEndpoints;

public class SavePaymentMethodRequest : BaseRequest
{
    public CardPaymentRequest? Card { get; set; }

    public string? CardNumber { get; set; }
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public string? CardholderName { get; set; }
    public string? Name { get; set; }
    public BillingAddressDto? BillingAddress { get; set; }

    public CardPaymentRequest ResolveCard()
    {
        if (Card is not null)
        {
            return Card;
        }

        return new CardPaymentRequest
        {
            CardNumber = !string.IsNullOrWhiteSpace(CardNumber) ? CardNumber : Number ?? string.Empty,
            Expiry = Expiry ?? string.Empty,
            SecurityCode = !string.IsNullOrWhiteSpace(SecurityCode) ? SecurityCode : Cvv ?? string.Empty,
            CardholderName = !string.IsNullOrWhiteSpace(CardholderName) ? CardholderName : Name ?? string.Empty,
            BillingAddress = BillingAddress
        };
    }
}
