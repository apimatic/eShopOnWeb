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

public class FulfilOrderEndpoint : IEndpoint<IResult, FulfilOrderRequest, IPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/fulfil",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, IPaymentService paymentService) =>
            {
                return await HandleAsync(new FulfilOrderRequest { OrderId = orderId }, paymentService);
            })
            .Produces<FulfilOrderResponse>()
            .Produces(401)
            .Produces(403)
            .Produces(404)
            .Produces(409)
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(FulfilOrderRequest request, IPaymentService paymentService)
    {
        var result = await paymentService.FulfilOrderAsync(request.OrderId);
        if (!result.Success || result.Value is null)
        {
            return PaymentEndpointResults.Error(result);
        }

        var summary = result.Value;
        var payment = summary.Payment;
        var response = new FulfilOrderResponse(request.CorrelationId())
        {
            OrderId = summary.OrderId,
            PaymentStatus = summary.PaymentStatus,
            FulfilmentStatus = summary.FulfilmentStatus,
            PayPalCaptureId = payment?.PayPalCaptureId,
            CaptureId = payment?.PayPalCaptureId,
            CaptureStatus = payment?.CaptureStatus,
            CapturedAmount = payment?.CapturedAmount ?? 0m,
            PayPalFee = payment?.PayPalFee ?? 0m,
            Fee = payment?.PayPalFee ?? 0m,
            NetAmount = payment?.NetAmount ?? 0m,
            NetProceeds = payment?.NetAmount ?? 0m,
            Currency = summary.Currency,
            Order = summary,
            Payment = payment
        };

        return Results.Ok(response);
    }
}
