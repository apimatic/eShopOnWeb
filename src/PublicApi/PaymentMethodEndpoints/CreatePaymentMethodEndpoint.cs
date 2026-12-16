using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.PublicApi.OrderEndpoints;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodEndpoints;

public class CreatePaymentMethodEndpoint : IEndpoint<IResult, CreatePaymentMethodRequest, IOrderPaymentService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public CreatePaymentMethodEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreatePaymentMethodRequest request, IOrderPaymentService orderPaymentService) =>
            {
                return await HandleAsync(request, orderPaymentService);
            })
            .Produces<CreatePaymentMethodResponse>()
            .WithTags("PaymentMethodEndpoints");
    }

    public async Task<IResult> HandleAsync(CreatePaymentMethodRequest request, IOrderPaymentService orderPaymentService)
    {
        var buyerId = UserIdentity.GetUserName(_httpContextAccessor.HttpContext);
        var card = request.ResolveCard();
        if (card is null)
        {
            throw new PaymentOperationException(400, "Card details are required to save a payment method.");
        }

        var paymentMethod = await orderPaymentService.SavePaymentMethodAsync(buyerId, card.ToPayPalCardDetails(), default);
        var response = new CreatePaymentMethodResponse(request.CorrelationId())
        {
            PaymentMethodId = paymentMethod.Id,
            Brand = paymentMethod.Brand,
            Last4 = paymentMethod.Last4,
            Expiry = paymentMethod.Expiry,
            CardholderName = paymentMethod.CardholderName,
            Alias = paymentMethod.Alias,
            CreatedAt = paymentMethod.CreatedAt
        };

        return Results.Created($"api/payment-methods/{paymentMethod.Id}", response);
    }
}
