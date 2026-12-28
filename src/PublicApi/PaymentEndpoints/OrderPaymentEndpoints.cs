using System;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

internal static class Caller
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>The shopper identity is the token's name claim, the same value eShop uses as Order.BuyerId.</summary>
    public static string BuyerId(ClaimsPrincipal user) =>
        user.Identity?.Name is { Length: > 0 } n ? n : throw new PaymentException(401, "No caller identity in the token.");
}

/// <summary>Place an order from catalog items. The order starts awaiting payment.</summary>
public class PlaceOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = Caller.Scheme)] async (PlaceOrderRequest request, ClaimsPrincipal user, PaymentService service, CancellationToken ct) =>
            {
                var orderId = await service.PlaceOrderAsync(Caller.BuyerId(user), request, ct);
                return Results.Ok(new { orderId, state = "AwaitingPayment" });
            })
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>Authorize (hold) the order total with a card or a saved payment method.</summary>
public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/pay",
            [Authorize(AuthenticationSchemes = Caller.Scheme)] async (int orderId, PayOrderRequest request, ClaimsPrincipal user, PaymentService service, CancellationToken ct) =>
            {
                var payment = await service.PayAsync(Caller.BuyerId(user), orderId, request, ct);
                return Results.Ok(new { orderId, payment });
            })
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>Operator: mark fulfilled — this captures the held money.</summary>
public class FulfilOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/fulfil",
            [Authorize(Roles = Caller.Admin, AuthenticationSchemes = Caller.Scheme)] async (int orderId, PaymentService service, CancellationToken ct) =>
            {
                var payment = await service.FulfilAsync(orderId, ct);
                return Results.Ok(new { orderId, payment });
            })
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>Operator: cancel before fulfilment — releases the held funds.</summary>
public class CancelOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/cancel",
            [Authorize(Roles = Caller.Admin, AuthenticationSchemes = Caller.Scheme)] async (int orderId, PaymentService service, CancellationToken ct) =>
            {
                var payment = await service.CancelAsync(orderId, ct);
                return Results.Ok(new { orderId, payment });
            })
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>Refund (fully or partly) a fulfilled order, under a caller-supplied idempotency key.</summary>
public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/refunds",
            [Authorize(AuthenticationSchemes = Caller.Scheme)] async (int orderId, RefundOrderRequest request, ClaimsPrincipal user, PaymentService service, CancellationToken ct) =>
            {
                var r = await service.RefundAsync(Caller.BuyerId(user), orderId, request, ct);
                return Results.Ok(new { refundId = r.RefundId, orderId, status = r.Status, amount = r.Amount, currency = r.Currency, idempotencyKey = r.IdempotencyKey });
            })
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>The caller's orders with their payment state.</summary>
public class MyOrdersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = Caller.Scheme)] async (ClaimsPrincipal user, PaymentService service, CancellationToken ct) =>
                Results.Ok(new { orders = await service.MyOrdersAsync(Caller.BuyerId(user), ct) }))
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>Operator: PayPal's transactions for a date range lined up against eShop orders.</summary>
public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = Caller.Admin, AuthenticationSchemes = Caller.Scheme)] async (string? from, string? to, ReconciliationService service, CancellationToken ct) =>
            {
                if (!DateTimeOffset.TryParse(from, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var f) ||
                    !DateTimeOffset.TryParse(to, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var t))
                    throw new PaymentException(400, "from and to are required ISO-8601 date-times.");
                return Results.Ok(await service.RunAsync(f, t, ct));
            })
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>Saved cards for the signed-in shopper.</summary>
public class PaymentMethodEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = Caller.Scheme)] async (SavePaymentMethodRequest request, ClaimsPrincipal user, PaymentMethodService service, HttpRequest http, CancellationToken ct) =>
            {
                if (request.Card == null) throw new PaymentException(400, "card is required.");
                var m = await service.SaveAsync(Caller.BuyerId(user), request.Card, http.Headers["Idempotency-Key"].ToString(), ct);
                return Results.Ok(new { paymentMethodId = m.PaymentMethodId, brand = m.Brand, last4 = m.Last4, expiry = m.Expiry });
            })
            .WithTags("PaymentEndpoints");

        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = Caller.Scheme)] async (ClaimsPrincipal user, PaymentMethodService service, CancellationToken ct) =>
                Results.Ok(new { paymentMethods = await service.ListAsync(Caller.BuyerId(user), ct) }))
            .WithTags("PaymentEndpoints");

        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = Caller.Scheme)] async (string paymentMethodId, ClaimsPrincipal user, PaymentMethodService service, CancellationToken ct) =>
            {
                await service.DeleteAsync(Caller.BuyerId(user), paymentMethodId, ct);
                return Results.NoContent();
            })
            .WithTags("PaymentEndpoints");
    }
}
