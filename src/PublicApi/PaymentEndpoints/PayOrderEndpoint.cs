using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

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
            .Produces<OrderActionResponse>()
            .WithTags("OrderPaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(PayOrderRequest request, IPaymentService paymentService)
    {
        var httpContext = _httpContextAccessor.HttpContext;
        var buyerId = httpContext?.User.GetBuyerId();
        var cancellationToken = httpContext?.RequestAborted ?? default;

        var paymentMethodId = request.PaymentMethodId ?? request.SavedPaymentMethodId ?? request.SavedCardId;
        var command = new PayOrderCommand { PaymentMethodId = paymentMethodId };
        if (!paymentMethodId.HasValue)
        {
            var card = PaymentRequestMapping.ResolveCard(request);
            command.Card = PaymentRequestMapping.ToCardCommand(card);
        }

        var order = await paymentService.PayOrderAsync(buyerId!, request.OrderId, command, cancellationToken);
        var response = new OrderActionResponse(request.CorrelationId());
        PaymentDtoMapper.PopulateOrderAction(response, order);
        return Results.Ok(response);
    }
}
