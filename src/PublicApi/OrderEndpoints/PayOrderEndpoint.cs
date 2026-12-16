using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class PayOrderEndpoint : IEndpoint<IResult, PayOrderRequest, IPaymentService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public PayOrderEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PayOrderRequest request, IPaymentService paymentService) =>
            {
                request.OrderId = orderId;
                return await HandleAsync(request, paymentService);
            })
            .Produces<OrderResponse>()
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(PayOrderRequest request, IPaymentService paymentService)
    {
        var buyerId = _httpContextAccessor.HttpContext?.User.GetRequiredCallerIdentity()
            ?? throw new PaymentOperationException(401, "UNAUTHENTICATED", "A signed-in shopper is required.");

        var paymentMethodId = JsonRequestHelpers.ParseOptionalInt(request.PaymentMethodId, "paymentMethodId")
            ?? JsonRequestHelpers.ParseOptionalInt(request.SavedPaymentMethodId, "paymentMethodId")
            ?? JsonRequestHelpers.ParseOptionalInt(request.SavedCardId, "paymentMethodId");

        PaymentCardInput? card = null;
        if (!paymentMethodId.HasValue && request.HasCardData())
        {
            card = request.ToCardInput();
        }
        else if (!paymentMethodId.HasValue && !request.HasCardData())
        {
            throw new PaymentOperationException(400, "PAYMENT_SOURCE_REQUIRED", "Provide card details or a saved paymentMethodId.");
        }

        var result = await paymentService.PayOrderAsync(buyerId, request.OrderId, card, paymentMethodId);
        return Results.Ok(OrderResponseMapper.Map(result));
    }
}
