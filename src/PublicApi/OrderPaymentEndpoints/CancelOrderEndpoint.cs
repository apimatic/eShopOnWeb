using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderPaymentEndpoints;

public class CancelOrderEndpoint : IEndpoint<IResult, int, HttpContext>
{
    private readonly IPaymentService _paymentService;

    public CancelOrderEndpoint(IPaymentService paymentService)
    {
        _paymentService = paymentService;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/cancel",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int orderId, HttpContext httpContext) =>
                await HandleAsync(orderId, httpContext))
            .Produces<CancelOrderResponse>()
            .WithTags("OrderPaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(int orderId, HttpContext httpContext)
    {
        var payment = await _paymentService.CancelOrderAsync(orderId, httpContext.RequestAborted);
        var response = new CancelOrderResponse
        {
            OrderId = payment.OrderId,
            PaymentStatus = payment.Status.ToString(),
            FulfilmentStatus = FulfilmentState.Cancelled.ToString(),
            Currency = payment.Currency,
            AuthorizationId = payment.AuthorizationId,
            AuthorizationStatus = payment.AuthorizationStatus,
            CancelledAt = payment.CancelledAt,
            Payment = OrderPaymentMapper.ToPayment(payment)
        };
        return Results.Ok(response);
    }
}
