using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models;
using Microsoft.eShopWeb.PublicApi.PaymentEndpoints;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class PayOrderEndpoint : IEndpoint<IResult, PayOrderRequest>
{
    private readonly IPaymentService _paymentService;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public PayOrderEndpoint(IPaymentService paymentService, IHttpContextAccessor httpContextAccessor)
    {
        _paymentService = paymentService;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/pay",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                    (int orderId, PayOrderRequest request) =>
                {
                    request.OrderId = orderId;
                    return await HandleAsync(request);
                })
            .Produces<OrderResponse>()
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(PayOrderRequest request)
    {
        var username = _httpContextAccessor.HttpContext?.User.GetRequiredUsername();
        var cancellationToken = _httpContextAccessor.HttpContext?.RequestAborted ?? default;

        var cardRequest = request.Card ?? request;
        var card = cardRequest.ToPayPalCard(request.BillingAddress);
        var paymentMethodId = request.PaymentMethodId ?? request.SavedPaymentMethodId;

        var summary = await _paymentService.PayOrderAsync(username!, request.OrderId, new PayOrderInput
        {
            Card = card,
            PaymentMethodId = paymentMethodId
        }, cancellationToken);

        return Results.Ok(OrderResponse.FromSummary(summary, request.CorrelationId()));
    }
}
