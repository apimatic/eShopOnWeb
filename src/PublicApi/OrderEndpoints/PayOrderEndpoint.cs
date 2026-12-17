using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class PayOrderEndpoint : IEndpoint<IResult, PayOrderRequest, PaymentService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public PayOrderEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PayOrderRequest request, PaymentService paymentService) =>
            {
                request.OrderId = orderId;
                return await HandleAsync(request, paymentService);
            })
            .Produces<OrderPaymentView>()
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(PayOrderRequest request, PaymentService paymentService)
    {
        try
        {
            var buyerId = EndpointHelpers.GetCallerId(_httpContextAccessor.HttpContext);
            var paymentMethodId = request.PaymentMethodId
                ?? request.SavedPaymentMethodId
                ?? request.SavedCardId
                ?? request.PaymentMethod;
            var card = request.ResolveCard();
            var input = new PayOrderInput
            {
                PaymentMethodId = paymentMethodId,
                Card = card
            };

            var result = await paymentService.PayOrderAsync(buyerId, request.OrderId, input);
            return Results.Ok(result);
        }
        catch (PaymentOperationException ex)
        {
            return EndpointHelpers.Error(ex);
        }
    }
}

public class PayOrderRequest : BaseRequest
{
    [JsonIgnore]
    public int OrderId { get; set; }

    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int? PaymentMethodId { get; set; }

    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int? SavedPaymentMethodId { get; set; }

    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int? SavedCardId { get; set; }

    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int? PaymentMethod { get; set; }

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
