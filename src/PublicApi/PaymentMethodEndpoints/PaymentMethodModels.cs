using System.Collections.Generic;
using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodEndpoints;

public class SavePaymentMethodRequest : CardDetailsRequest
{
    public CardDetailsRequest? Card { get; set; }

    [JsonIgnore]
    public string OwnerId { get; set; } = string.Empty;

    public PayPalCardDetails? ResolveCard()
    {
        if (Card is not null && Card.HasCardData())
        {
            return Card.ToPayPalCardDetails();
        }

        return ToPayPalCardDetails();
    }
}

public class ListPaymentMethodsRequest
{
    [JsonIgnore]
    public string OwnerId { get; set; } = string.Empty;
}

public class PaymentMethodsListResponse
{
    public List<SavedPaymentMethodResult> PaymentMethods { get; set; } = new();
}

public class DeletePaymentMethodRequest
{
    [JsonIgnore]
    public int PaymentMethodId { get; set; }

    [JsonIgnore]
    public string OwnerId { get; set; } = string.Empty;
}

public class DeletePaymentMethodResponse
{
    public int PaymentMethodId { get; set; }
    public bool Deleted { get; set; } = true;
}
