using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>Places an order for the signed-in shopper; it starts awaiting payment.</summary>
public class PlaceOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PlaceOrderRequest request, ClaimsPrincipal user, OrderPaymentService service, ILogger<PlaceOrderEndpoint> logger) =>
                await PaymentEndpointHelpers.ExecuteAsync(user, logger, async buyer =>
                {
                    var order = await service.PlaceOrderAsync(buyer, request);
                    return Results.Created($"api/my-orders", new { orderId = order.OrderId, order });
                }))
            .WithTags("OrderEndpoints");
    }
}

/// <summary>Authorizes (holds) the order total on a card; nothing is captured yet.</summary>
public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PayOrderRequest request, ClaimsPrincipal user, OrderPaymentService service, ILogger<PayOrderEndpoint> logger) =>
                await PaymentEndpointHelpers.ExecuteAsync(user, logger, async buyer =>
                {
                    var order = await service.PayAsync(buyer, orderId, request);
                    return Results.Ok(new { orderId = order.OrderId, order });
                }))
            .WithTags("OrderEndpoints");
    }
}

/// <summary>Operator: marks the order fulfilled, which captures the held money.</summary>
public class FulfilOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/fulfil",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, ClaimsPrincipal user, OrderPaymentService service, ILogger<FulfilOrderEndpoint> logger) =>
                await PaymentEndpointHelpers.ExecuteAsync(user, logger, async _ =>
                {
                    var order = await service.FulfilAsync(orderId);
                    return Results.Ok(new { orderId = order.OrderId, order });
                }))
            .WithTags("OrderEndpoints");
    }
}

/// <summary>Operator: cancels before fulfilment; the held funds are released.</summary>
public class CancelOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/cancel",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, ClaimsPrincipal user, OrderPaymentService service, ILogger<CancelOrderEndpoint> logger) =>
                await PaymentEndpointHelpers.ExecuteAsync(user, logger, async _ =>
                {
                    var order = await service.CancelAsync(orderId);
                    return Results.Ok(new { orderId = order.OrderId, order });
                }))
            .WithTags("OrderEndpoints");
    }
}

/// <summary>Refunds a fulfilled order, in full or in part, under a caller-supplied idempotency key.</summary>
public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundOrderRequest request, ClaimsPrincipal user, OrderPaymentService service, ILogger<RefundOrderEndpoint> logger) =>
                await PaymentEndpointHelpers.ExecuteAsync(user, logger, async buyer =>
                {
                    var (refund, order) = await service.RefundAsync(buyer, orderId, request);
                    return Results.Ok(new { refundId = refund.RefundId, refund, order });
                }))
            .WithTags("OrderEndpoints");
    }
}

public class MyOrdersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, OrderPaymentService service, ILogger<MyOrdersEndpoint> logger) =>
                await PaymentEndpointHelpers.ExecuteAsync(user, logger, async buyer =>
                    Results.Ok(new { orders = await service.GetMyOrdersAsync(buyer) })))
            .WithTags("OrderEndpoints");
    }
}

/// <summary>Operator: PayPal's own transaction record for a range, lined up against eShop orders.</summary>
public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, ClaimsPrincipal user, ReconciliationService service, ILogger<ReconciliationEndpoint> logger) =>
                await PaymentEndpointHelpers.ExecuteAsync(user, logger, async _ =>
                {
                    if (!PaymentEndpointHelpers.TryParseInstant(from, out var f) || !PaymentEndpointHelpers.TryParseInstant(to, out var t))
                        return Results.Json(new { message = "'from' and 'to' are required ISO-8601 date-times." }, statusCode: StatusCodes.Status400BadRequest);
                    return Results.Ok(await service.RunAsync(f, t));
                }))
            .WithTags("OrderEndpoints");
    }
}
