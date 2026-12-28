using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;
using Roles = BlazorShared.Authorization.Constants.Roles;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed record PlaceOrderRequest(List<OrderLineInput>? Items, AddressInput? ShipToAddress);
public sealed record PayOrderRequest(string? PaymentMethodId, CardInput? Card);
public sealed record RefundOrderRequest(string? IdempotencyKey, decimal? Amount);
public sealed record SavePaymentMethodRequest(CardInput? Card);

internal static class EndpointAuth
{
    public const string Jwt = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The shopper is identified by the token's name claim (the only identity claim the API issues).</summary>
    public static string Buyer(ClaimsPrincipal user) =>
        user.Identity?.Name is { Length: > 0 } n ? n : throw new PaymentException(401, "The token carries no identity.");
}

/// <summary>POST /api/orders, GET /api/my-orders</summary>
public class OrderPlacementEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
                [Authorize(AuthenticationSchemes = EndpointAuth.Jwt)] async (PlaceOrderRequest request, ClaimsPrincipal user, OrderPaymentService svc, CancellationToken ct) =>
                {
                    var order = await svc.PlaceOrderAsync(EndpointAuth.Buyer(user), request.Items, request.ShipToAddress, ct);
                    return Results.Created($"api/my-orders", new { orderId = order.OrderId, status = order.Status, total = order.Total, currency = order.Currency, items = order.Items });
                })
            .WithTags("PaymentEndpoints");

        app.MapGet("api/my-orders",
                [Authorize(AuthenticationSchemes = EndpointAuth.Jwt)] async (ClaimsPrincipal user, OrderPaymentService svc, CancellationToken ct) =>
                    Results.Ok(new { orders = await svc.MyOrdersAsync(EndpointAuth.Buyer(user), ct) }))
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>pay / fulfil / cancel / refunds on one order</summary>
public class OrderPaymentEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
                [Authorize(AuthenticationSchemes = EndpointAuth.Jwt)] async (int orderId, PayOrderRequest request, ClaimsPrincipal user, OrderPaymentService svc, CancellationToken ct) =>
                {
                    var order = await svc.PayAsync(EndpointAuth.Buyer(user), orderId, request.PaymentMethodId, request.Card, ct);
                    return Results.Ok(new { orderId = order.OrderId, status = order.Status, payment = order.Payment });
                })
            .WithTags("PaymentEndpoints");

        app.MapPost("api/orders/{orderId:int}/fulfil",
                [Authorize(Roles = Roles.ADMINISTRATORS, AuthenticationSchemes = EndpointAuth.Jwt)] async (int orderId, OrderPaymentService svc, CancellationToken ct) =>
                {
                    var order = await svc.FulfilAsync(orderId, ct);
                    return Results.Ok(new { orderId = order.OrderId, status = order.Status, payment = order.Payment });
                })
            .WithTags("PaymentEndpoints");

        app.MapPost("api/orders/{orderId:int}/cancel",
                [Authorize(Roles = Roles.ADMINISTRATORS, AuthenticationSchemes = EndpointAuth.Jwt)] async (int orderId, OrderPaymentService svc, CancellationToken ct) =>
                {
                    var order = await svc.CancelAsync(orderId, ct);
                    return Results.Ok(new { orderId = order.OrderId, status = order.Status, payment = order.Payment });
                })
            .WithTags("PaymentEndpoints");

        app.MapPost("api/orders/{orderId:int}/refunds",
                [Authorize(AuthenticationSchemes = EndpointAuth.Jwt)] async (int orderId, RefundOrderRequest request, HttpRequest http, ClaimsPrincipal user, OrderPaymentService svc, CancellationToken ct) =>
                {
                    var key = request.IdempotencyKey ?? http.Headers["Idempotency-Key"].ToString();
                    var (refund, order) = await svc.RefundAsync(EndpointAuth.Buyer(user), orderId, key, request.Amount, ct);
                    return Results.Ok(new { refundId = refund.RefundId, status = refund.Status, amount = refund.Amount, orderId = order.OrderId, payment = order.Payment });
                })
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>/api/payment-methods</summary>
public class PaymentMethodEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
                [Authorize(AuthenticationSchemes = EndpointAuth.Jwt)] async (SavePaymentMethodRequest request, ClaimsPrincipal user, PaymentMethodService svc, CancellationToken ct) =>
                {
                    if (request.Card is null) throw PaymentException.Invalid("card is required.");
                    var m = await svc.SaveAsync(EndpointAuth.Buyer(user), request.Card, ct);
                    return Results.Ok(new { paymentMethodId = m.PaymentMethodId, brand = m.Brand, last4 = m.Last4, expiry = m.Expiry, description = m.Description });
                })
            .WithTags("PaymentEndpoints");

        app.MapGet("api/payment-methods",
                [Authorize(AuthenticationSchemes = EndpointAuth.Jwt)] async (ClaimsPrincipal user, PaymentMethodService svc, CancellationToken ct) =>
                    Results.Ok(new { paymentMethods = await svc.ListAsync(EndpointAuth.Buyer(user), ct) }))
            .WithTags("PaymentEndpoints");

        app.MapDelete("api/payment-methods/{paymentMethodId}",
                [Authorize(AuthenticationSchemes = EndpointAuth.Jwt)] async (string paymentMethodId, ClaimsPrincipal user, PaymentMethodService svc, CancellationToken ct) =>
                {
                    await svc.DeleteAsync(EndpointAuth.Buyer(user), paymentMethodId, ct);
                    return Results.NoContent();
                })
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>GET /api/reconciliation</summary>
public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
                [Authorize(Roles = Roles.ADMINISTRATORS, AuthenticationSchemes = EndpointAuth.Jwt)] async (string? from, string? to, ReconciliationService svc, CancellationToken ct) =>
                {
                    if (!TryIso(from, out var f) || !TryIso(to, out var t))
                        throw PaymentException.Invalid("'from' and 'to' are required ISO-8601 date-times.");
                    return Results.Ok(await svc.RunAsync(f, t, ct));
                })
            .WithTags("PaymentEndpoints");
    }

    private static bool TryIso(string? s, out DateTimeOffset value) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.RoundtripKind, out value);
}
