using System;
using System.Globalization;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

internal static class Auth
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    public static string? Buyer(ClaimsPrincipal u) => u.Identity?.Name;
}

/// <summary>POST /api/orders</summary>
public class PlaceOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders", [Authorize(AuthenticationSchemes = Auth.Scheme)] async (
            PlaceOrderRequest request, ClaimsPrincipal user, PaymentService svc, ILogger<PlaceOrderEndpoint> log) =>
            await PaymentEndpointSupport.Run(async () =>
            {
                var orderId = await svc.PlaceOrderAsync(Auth.Buyer(user)!, request);
                return Results.Created($"api/my-orders", new { orderId, status = "AwaitingPayment" });
            }, log)).WithTags("OrderEndpoints");
}

/// <summary>POST /api/orders/{orderId}/pay</summary>
public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId:int}/pay", [Authorize(AuthenticationSchemes = Auth.Scheme)] async (
            int orderId, PayRequest request, ClaimsPrincipal user, PaymentService svc, ILogger<PayOrderEndpoint> log) =>
            await PaymentEndpointSupport.Run(async () =>
                Results.Ok(new { orderId, payment = await svc.PayAsync(Auth.Buyer(user)!, orderId, request) }), log)).WithTags("OrderEndpoints");
}

/// <summary>POST /api/orders/{orderId}/fulfil (administrators)</summary>
public class FulfilOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId:int}/fulfil", [Authorize(Roles = Auth.Admin, AuthenticationSchemes = Auth.Scheme)] async (
            int orderId, PaymentService svc, ILogger<FulfilOrderEndpoint> log) =>
            await PaymentEndpointSupport.Run(async () =>
                Results.Ok(new { orderId, payment = await svc.FulfilAsync(orderId) }), log)).WithTags("OrderEndpoints");
}

/// <summary>POST /api/orders/{orderId}/cancel (administrators)</summary>
public class CancelOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId:int}/cancel", [Authorize(Roles = Auth.Admin, AuthenticationSchemes = Auth.Scheme)] async (
            int orderId, PaymentService svc, ILogger<CancelOrderEndpoint> log) =>
            await PaymentEndpointSupport.Run(async () =>
                Results.Ok(new { orderId, payment = await svc.CancelAsync(orderId) }), log)).WithTags("OrderEndpoints");
}

/// <summary>POST /api/orders/{orderId}/refunds (the order's owner, or an administrator)</summary>
public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId:int}/refunds", [Authorize(AuthenticationSchemes = Auth.Scheme)] async (
            int orderId, RefundRequestDto request, ClaimsPrincipal user, PaymentService svc, ILogger<RefundOrderEndpoint> log) =>
            await PaymentEndpointSupport.Run(async () =>
            {
                var (refund, payment) = await svc.RefundAsync(Auth.Buyer(user)!, user.IsInRole(Auth.Admin), orderId, request);
                return Results.Ok(new { refundId = refund.RefundId, refund, orderId, payment });
            }, log)).WithTags("OrderEndpoints");
}

/// <summary>GET /api/my-orders</summary>
public class MyOrdersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/my-orders", [Authorize(AuthenticationSchemes = Auth.Scheme)] async (
            ClaimsPrincipal user, PaymentService svc, ILogger<MyOrdersEndpoint> log) =>
            await PaymentEndpointSupport.Run(async () =>
                Results.Ok(new { orders = await svc.MyOrdersAsync(Auth.Buyer(user)!) }), log)).WithTags("OrderEndpoints");
}

/// <summary>GET /api/reconciliation?from=&amp;to= (administrators)</summary>
public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/reconciliation", [Authorize(Roles = Auth.Admin, AuthenticationSchemes = Auth.Scheme)] async (
            string? from, string? to, PaymentService svc, ILogger<ReconciliationEndpoint> log, CancellationToken ct) =>
            await PaymentEndpointSupport.Run(async () =>
            {
                if (!TryParse(from, out var f) || !TryParse(to, out var t))
                    return Results.Problem(detail: "'from' and 'to' are required ISO-8601 date-times.", statusCode: 400);
                return Results.Ok(await svc.ReconcileAsync(f, t, ct));
            }, log)).WithTags("OrderEndpoints");

    private static bool TryParse(string? s, out DateTimeOffset v) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out v);
}
