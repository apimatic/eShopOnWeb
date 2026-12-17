using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodEndpoints;

public class SavePaymentMethodEndpoint : IEndpoint<IResult, SavePaymentMethodRequest, PaymentService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public SavePaymentMethodEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SavePaymentMethodRequest request, PaymentService paymentService) =>
            {
                return await HandleAsync(request, paymentService);
            })
            .Produces<SavedCardView>(StatusCodes.Status201Created)
            .WithTags("PaymentMethodEndpoints");
    }

    public async Task<IResult> HandleAsync(SavePaymentMethodRequest request, PaymentService paymentService)
    {
        try
        {
            var ownerId = EndpointHelpers.GetCallerId(_httpContextAccessor.HttpContext);
            var card = request.ResolveCard()
                ?? throw new PaymentOperationException(400, "CARD_DETAILS_REQUIRED", "Card details are required.");
            var result = await paymentService.SaveCardAsync(ownerId, card);
            return Results.Created($"api/payment-methods/{result.PaymentMethodId}", result);
        }
        catch (PaymentOperationException ex)
        {
            return EndpointHelpers.Error(ex);
        }
    }
}

public class SavePaymentMethodRequest : BaseRequest
{
    public CardDetailsDto? Card { get; set; }

    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public string? Number { get; set; }
    public string? CardNumber { get; set; }
    public string? Expiry { get; set; }
    public string? Expiration { get; set; }
    public string? ExpirationDate { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public BillingAddressDto? BillingAddress { get; set; }
    public string? cardholder_name { get; set; }
    public string? card_number { get; set; }
    public string? security_code { get; set; }
    public BillingAddressDto? billing_address { get; set; }

    public CardDetailsDto? ResolveCard()
    {
        if (Card is not null)
        {
            if (Card.BillingAddress is null)
            {
                Card.BillingAddress = BillingAddress ?? billing_address;
            }

            return Card;
        }

        if (string.IsNullOrWhiteSpace(Number) &&
            string.IsNullOrWhiteSpace(CardNumber) &&
            string.IsNullOrWhiteSpace(card_number) &&
            string.IsNullOrWhiteSpace(Expiry) &&
            string.IsNullOrWhiteSpace(Expiration) &&
            string.IsNullOrWhiteSpace(ExpirationDate) &&
            string.IsNullOrWhiteSpace(SecurityCode) &&
            string.IsNullOrWhiteSpace(security_code) &&
            string.IsNullOrWhiteSpace(Cvv) &&
            string.IsNullOrWhiteSpace(Cvc))
        {
            return null;
        }

        return new CardDetailsDto
        {
            Name = Name,
            CardholderName = CardholderName ?? cardholder_name,
            Number = Number,
            CardNumber = CardNumber ?? card_number,
            Expiry = Expiry,
            Expiration = Expiration ?? ExpirationDate,
            SecurityCode = SecurityCode ?? security_code,
            Cvv = Cvv,
            Cvc = Cvc,
            BillingAddress = BillingAddress ?? billing_address
        };
    }
}
