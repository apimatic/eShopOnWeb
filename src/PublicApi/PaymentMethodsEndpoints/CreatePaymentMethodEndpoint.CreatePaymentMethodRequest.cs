using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodsEndpoints;

public class CreatePaymentMethodRequest : CardRequest
{
    public CardRequest? Card { get; set; }

    public CardInput ToResolvedCardInput()
    {
        if (Card is not null)
        {
            return Card.ToCardInput();
        }
        return base.ToCardInput();
    }
}
