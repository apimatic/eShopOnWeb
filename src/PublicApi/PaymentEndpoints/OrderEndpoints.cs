using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;
using static Microsoft.eShopWeb.PublicApi.PaymentEndpoints.PaymentEndpointSupport;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public record PlaceOrderItem(int CatalogItemId, int Quantity);
public record PlaceOrderBody(List<PlaceOrderItem>? Items, ShipTo? ShipToAddress);

public record PayOrderBody(string? PaymentMethodId, CardBody? Card);
/// <summary>Card details of a one-off payment. Used only in transit to PayPal — never stored or logged.</summary>
public sealed class CardBody
{
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public string? Name { get; set; }
    public override string ToString() => "CardBody { ... }";
}

public record RefundBody(string? IdempotencyKey, decimal? Amount);

/// <summary>POST /api/orders — place an order (awaiting payment).</summary>
public class PlaceOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PlaceOrderBody body, ClaimsPrincipal user, ShopOrderService orders, CancellationToken ct) =>
                await Run(async () =>
                {
                    var view = await orders.PlaceAsync(Buyer(user), body.Items?.Select(i => new OrderLine(i.CatalogItemId, i.Quantity)).ToList(), body.ShipToAddress, ct);
                    return Results.Json(new { orderId = view.OrderId, order = view }, statusCode: StatusCodes.Status201Created);
                }))
            .WithTags("OrderPaymentEndpoints");
    }
}

/// <summary>POST /api/orders/{orderId}/pay — authorize (hold) the order total with a one-off card or a saved card.</summary>
public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PayOrderBody body, ClaimsPrincipal user, PaymentService payments, CancellationToken ct) =>
                await Run(async () =>
                {
                    CardInput? card = body.Card == null ? null
                        : PaymentMethodService.ValidateCard(body.Card.Number, body.Card.Expiry, body.Card.SecurityCode, body.Card.Name);
                    var view = await payments.PayAsync(Buyer(user), orderId, card, body.PaymentMethodId, ct);
                    return Results.Ok(new { orderId, order = view });
                }))
            .WithTags("OrderPaymentEndpoints");
    }
}

/// <summary>POST /api/orders/{orderId}/fulfil — operator: capture the held funds.</summary>
public class FulfilOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/fulfil",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PaymentService payments, CancellationToken ct) =>
                await Run(async () => Results.Ok(new { orderId, order = await payments.FulfilAsync(orderId, ct) })))
            .WithTags("OrderPaymentEndpoints");
    }
}

/// <summary>POST /api/orders/{orderId}/cancel — operator: release the hold before fulfilment.</summary>
public class CancelOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/cancel",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PaymentService payments, CancellationToken ct) =>
                await Run(async () => Results.Ok(new { orderId, order = await payments.CancelAsync(orderId, ct) })))
            .WithTags("OrderPaymentEndpoints");
    }
}

/// <summary>POST /api/orders/{orderId}/refunds — refund the captured payment, in full or in part.</summary>
public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundBody body, ClaimsPrincipal user, PaymentService payments, CancellationToken ct) =>
                await Run(async () =>
                {
                    var r = await payments.RefundAsync(Buyer(user), orderId, body.IdempotencyKey, body.Amount, ct);
                    return Results.Json(new { refundId = r.RefundId, refund = r.Refund, replayed = r.Replayed, order = r.Order },
                        statusCode: r.Replayed ? StatusCodes.Status200OK : StatusCodes.Status201Created);
                }))
            .WithTags("OrderPaymentEndpoints");
    }
}

/// <summary>GET /api/my-orders — the caller's orders with payment state.</summary>
public class MyOrdersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, ShopOrderService orders, CancellationToken ct, int? skip, int? take) =>
                await Run(async () =>
                {
                    var (list, hasMore) = await orders.ListAsync(Buyer(user), skip ?? 0, take ?? 50, ct);
                    return Results.Ok(new { orders = list, hasMore });
                }))
            .WithTags("OrderPaymentEndpoints");
    }
}

/// <summary>GET /api/reconciliation?from=&amp;to= — operator: PayPal's record against eShop's.</summary>
public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, ReconciliationService reconciliation, CancellationToken ct) =>
                await Run(async () =>
                {
                    if (!ReconciliationService.TryParseTimestamp(from, out var f) || !ReconciliationService.TryParseTimestamp(to, out var t))
                        throw new PaymentException(400, "invalid_range", "'from' and 'to' are required ISO-8601 date-times.");
                    return Results.Ok(await reconciliation.RunAsync(f, t, ct));
                }))
            .WithTags("OrderPaymentEndpoints");
    }
}
