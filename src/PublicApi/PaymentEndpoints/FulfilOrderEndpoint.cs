using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class FulfilOrderEndpoint : IEndpoint<IResult, FulfilOrderRequest, OrderPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/fulfil",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, OrderPaymentService service) =>
            {
                return await HandleAsync(new FulfilOrderRequest { OrderId = orderId }, service);
            })
            .Produces<FulfilOrderResponse>()
            .WithTags("OrderPayments");
    }

    public async Task<IResult> HandleAsync(FulfilOrderRequest request, OrderPaymentService service)
    {
        var result = await service.FulfilOrderAsync(request.OrderId);
        var order = result.Order;
        var payment = order.Payment;
        var response = new FulfilOrderResponse
        {
            OrderId = order.Id,
            Status = order.Status.ToString(),
            PaymentStatus = payment?.Status.ToString() ?? string.Empty,
            CaptureId = payment?.CaptureId,
            CaptureStatus = payment?.CaptureStatus,
            CapturedAmount = payment?.CapturedAmount,
            PayPalFee = payment?.PayPalFee,
            NetAmount = payment?.NetAmount,
            Currency = payment?.Currency ?? string.Empty,
            Reauthorized = result.Reauthorized,
            AlreadyFulfilled = result.AlreadyFulfilled,
            Payment = PaymentDtoMapper.ToDto(payment)
        };
        return Results.Ok(response);
    }
}
