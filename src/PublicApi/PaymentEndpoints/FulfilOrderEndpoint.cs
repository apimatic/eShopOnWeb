using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class FulfilOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/fulfil",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, IOrderPaymentService paymentService, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(orderId, paymentService, cancellationToken);
            })
            .Produces<FulfilOrderResponse>()
            .WithTags("OrderPaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(
        int orderId,
        IOrderPaymentService paymentService,
        CancellationToken cancellationToken)
    {
        var order = await paymentService.FulfilOrderAsync(orderId, cancellationToken);
        var response = new FulfilOrderResponse
        {
            OrderId = order.Id,
            Status = order.PaymentStatus.ToString(),
            PaymentStatus = order.PaymentStatus.ToString(),
            CaptureId = order.CapturedPaymentId,
            CaptureStatus = order.CaptureStatus,
            CapturedAmount = order.CapturedAmount,
            PayPalFee = order.PayPalFee,
            NetAmount = order.NetAmount,
            Currency = order.Currency,
            RefundedAmount = order.RefundedAmount,
            FulfilledAt = order.FulfilledAt
        };
        return Results.Ok(response);
    }
}

public class FulfilOrderResponse : BaseResponse
{
    public int OrderId { get; set; }
    public string Status { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public string? Currency { get; set; }
    public decimal RefundedAmount { get; set; }
    public DateTimeOffset? FulfilledAt { get; set; }
}
