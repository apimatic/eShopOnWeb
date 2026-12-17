using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class PayOrderEndpoint : IEndpoint
{
    private readonly IPaymentService _paymentService;

    public PayOrderEndpoint(IPaymentService paymentService)
    {
        _paymentService = paymentService;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PayOrderRequest request, HttpContext httpContext) =>
            {
                var buyerId = httpContext.User.Identity?.Name;
                if (string.IsNullOrWhiteSpace(buyerId))
                {
                    return Results.Unauthorized();
                }

                PaymentRequestParser.ParseSavedCardReference(request, out var savedPaymentMethodId, out var savedVaultId);
                PayPalCardDetails? card = null;
                if (!savedPaymentMethodId.HasValue && string.IsNullOrWhiteSpace(savedVaultId))
                {
                    card = PaymentRequestParser.ParsePayOrderCard(request);
                }

                var order = await _paymentService.PayOrderAsync(
                    buyerId,
                    orderId,
                    card,
                    savedPaymentMethodId,
                    savedVaultId);
                return Results.Ok(order);
            })
            .Produces<OrderView>()
            .WithTags("OrderEndpoints");
    }
}
