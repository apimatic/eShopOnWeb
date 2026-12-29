using System;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;
using static Microsoft.eShopWeb.PublicApi.PaymentEndpoints.PaymentEndpointSupport;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>Places an order from catalog items (awaiting payment).</summary>
public class PlaceOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = Jwt)] (PlaceOrderRequest request, ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
                Run(async () => Results.Ok(await svc.PlaceOrderAsync(BuyerId(user), request, ct))))
            .WithTags("PaymentEndpoints");
}

/// <summary>Authorizes (holds) the order total with a one-off card or a saved card.</summary>
public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = Jwt)] (int orderId, PayOrderRequest request, ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
                Run(async () => Results.Ok(await svc.PayAsync(BuyerId(user), orderId, request, ct))))
            .WithTags("PaymentEndpoints");
}

/// <summary>Operator: marks the order fulfilled and captures the held funds.</summary>
public class FulfilOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId:int}/fulfil",
            [Authorize(Roles = Admins, AuthenticationSchemes = Jwt)] (int orderId, PaymentService svc, CancellationToken ct) =>
                Run(async () => Results.Ok(await svc.FulfilAsync(orderId, ct))))
            .WithTags("PaymentEndpoints");
}

/// <summary>Operator: cancels before fulfilment, releasing the held funds.</summary>
public class CancelOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId:int}/cancel",
            [Authorize(Roles = Admins, AuthenticationSchemes = Jwt)] (int orderId, PaymentService svc, CancellationToken ct) =>
                Run(async () => Results.Ok(await svc.CancelAsync(orderId, ct))))
            .WithTags("PaymentEndpoints");
}

/// <summary>Refunds a fulfilled order in full or in part, idempotently per caller-supplied key.</summary>
public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = Jwt)] (int orderId, RefundOrderRequest request, ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
                Run(async () => Results.Ok(await svc.RefundAsync(BuyerId(user), orderId, request, ct))))
            .WithTags("PaymentEndpoints");
}

/// <summary>The caller's orders with their payment state.</summary>
public class MyOrdersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = Jwt)] (ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
                Run(async () => Results.Ok(await svc.MyOrdersAsync(BuyerId(user), ct))))
            .WithTags("PaymentEndpoints");
}

/// <summary>Operator: PayPal's transaction records for a date range, lined up against eShop orders.</summary>
public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/reconciliation",
            [Authorize(Roles = Admins, AuthenticationSchemes = Jwt)] (string? from, string? to, PaymentService svc, CancellationToken ct) =>
                Run(async () =>
                {
                    if (!DateTimeOffset.TryParse(from, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var f)
                        || !DateTimeOffset.TryParse(to, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var t))
                        throw new PaymentException(400, "INVALID_RANGE", "'from' and 'to' must be ISO-8601 date-times.");
                    return Results.Ok(await svc.ReconcileAsync(f, t, ct));
                }))
            .WithTags("PaymentEndpoints");
}
