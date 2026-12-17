using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class PayOrderEndpoint : IEndpoint<IResult, PayOrderRequest>
{
    private readonly PaymentService _paymentService;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public PayOrderEndpoint(PaymentService paymentService, IHttpContextAccessor httpContextAccessor)
    {
        _paymentService = paymentService;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (int orderId, PayOrderRequest request) =>
            {
                request.OrderId = orderId;
                return await HandleAsync(request);
            })
            .Produces<OrderView>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(PayOrderRequest request)
    {
        var buyerId = PaymentEndpointHelpers.GetBuyerId(_httpContextAccessor.HttpContext);
        var cardSource = request.Card ?? (PaymentEndpointMapper.HasCardDetails(request) ? request : null);

        if (!request.PaymentMethodId.HasValue && cardSource == null)
        {
            throw new PaymentOperationException(400, "PAYMENT_SOURCE_REQUIRED", "Provide card details or a saved paymentMethodId.");
        }

        PayPalCardInput? card = null;
        if (cardSource != null)
        {
            card = PaymentEndpointMapper.ToPayPalCard(cardSource, request.BillingAddress);
        }

        var order = await _paymentService.PayOrderAsync(
            buyerId,
            request.OrderId,
            request.PaymentMethodId,
            card,
            PaymentEndpointHelpers.GetCancellationToken(_httpContextAccessor.HttpContext));
        return Results.Ok(order);
    }
}
