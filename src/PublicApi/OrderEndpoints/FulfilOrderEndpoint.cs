using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class FulfilOrderEndpoint : IEndpoint<IResult, int, IOrderPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/fulfil",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, IOrderPaymentService orderPaymentService) =>
            {
                return await HandleAsync(orderId, orderPaymentService);
            })
            .Produces<FulfilOrderResponse>()
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(int orderId, IOrderPaymentService orderPaymentService)
    {
        var result = await orderPaymentService.FulfilOrderAsync(orderId, default);
        var order = result.Order;
        var response = new FulfilOrderResponse
        {
            OrderId = order.Id,
            PaymentStatus = order.PaymentStatus.ToString(),
            FulfilmentStatus = order.FulfilmentStatus.ToString(),
            AuthorizationId = order.PayPalAuthorizationId,
            Reauthorized = result.Reauthorized,
            RenewalNote = result.RenewalNote,
            CaptureId = order.PayPalCaptureId,
            CaptureStatus = order.CaptureStatus,
            CapturedAmount = order.CapturedAmount ?? 0m,
            PayPalFee = order.PayPalFee ?? 0m,
            NetAmount = order.NetAmount ?? 0m,
            Currency = order.PaymentCurrency ?? string.Empty,
            FulfilledAt = order.FulfilledAt
        };

        return Results.Ok(response);
    }
}
