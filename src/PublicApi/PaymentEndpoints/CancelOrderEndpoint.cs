using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class CancelOrderEndpoint : IEndpoint<IResult, CancelOrderRequest, IPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/cancel",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, IPaymentService paymentService) =>
            {
                return await HandleAsync(new CancelOrderRequest { OrderId = orderId }, paymentService);
            })
            .Produces<CancelOrderResponse>()
            .Produces(401)
            .Produces(403)
            .Produces(404)
            .Produces(409)
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(CancelOrderRequest request, IPaymentService paymentService)
    {
        var result = await paymentService.CancelOrderAsync(request.OrderId);
        if (!result.Success || result.Value is null)
        {
            return PaymentEndpointResults.Error(result);
        }

        var summary = result.Value;
        var payment = summary.Payment;
        var response = new CancelOrderResponse(request.CorrelationId())
        {
            OrderId = summary.OrderId,
            PaymentStatus = summary.PaymentStatus,
            FulfilmentStatus = summary.FulfilmentStatus,
            PayPalAuthorizationId = payment?.PayPalAuthorizationId,
            AuthorizationStatus = payment?.AuthorizationStatus,
            Order = summary,
            Payment = payment
        };

        return Results.Ok(response);
    }
}
