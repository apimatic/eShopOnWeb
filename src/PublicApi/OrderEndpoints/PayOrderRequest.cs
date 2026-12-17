using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class PayOrderRequest : BaseRequest
{
    [JsonIgnore]
    public int OrderId { get; set; }

    public CardPaymentRequest? Card { get; set; }
    public int? PaymentMethodId { get; set; }

    public string? CardNumber { get; set; }
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public string? CardholderName { get; set; }
    public string? Name { get; set; }
    public BillingAddressDto? BillingAddress { get; set; }

    public CardPaymentRequest? ResolveCard()
    {
        if (Card is not null)
        {
            return Card;
        }

        var number = !string.IsNullOrWhiteSpace(CardNumber) ? CardNumber : Number;
        var securityCode = !string.IsNullOrWhiteSpace(SecurityCode) ? SecurityCode : Cvv;
        var name = !string.IsNullOrWhiteSpace(CardholderName) ? CardholderName : Name;

        if (string.IsNullOrWhiteSpace(number) &&
            string.IsNullOrWhiteSpace(Expiry) &&
            string.IsNullOrWhiteSpace(securityCode) &&
            string.IsNullOrWhiteSpace(name) &&
            BillingAddress is null)
        {
            return null;
        }

        return new CardPaymentRequest
        {
            CardNumber = number ?? string.Empty,
            Expiry = Expiry ?? string.Empty,
            SecurityCode = securityCode ?? string.Empty,
            CardholderName = name ?? string.Empty,
            BillingAddress = BillingAddress
        };
    }
}
