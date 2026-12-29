using System;
using System.Globalization;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Payments;

internal static class PaymentEndpointSupport
{
    public const string Jwt = JwtBearerDefaults.AuthenticationScheme;
    public const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    public static string? UserName(ClaimsPrincipal user) => user.Identity?.Name ?? user.FindFirstValue(ClaimTypes.Name);

    /// <summary>The one place a payment failure becomes an HTTP answer, so every endpoint maps failures identically.</summary>
    public static async Task<IResult> Run(ClaimsPrincipal? user, ILogger log, Func<string?, Task<IResult>> action)
    {
        try
        {
            string? name = null;
            if (user is not null)
            {
                name = UserName(user);
                if (string.IsNullOrWhiteSpace(name)) return Results.Unauthorized();
            }
            return await action(name);
        }
        catch (PaymentException ex)
        {
            if (ex.StatusCode >= 500) log.LogError(ex, "Payment operation failed: {Code}", ex.Code);
            return Results.Json(new { error = ex.Code, message = ex.Message }, statusCode: ex.StatusCode);
        }
    }
}

public class PlaceOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = PaymentEndpointSupport.Jwt)] async (ClaimsPrincipal user, [FromBody] PlaceOrderRequest request, PaymentService svc, ILogger<PlaceOrderEndpoint> log, CancellationToken ct) =>
                await PaymentEndpointSupport.Run(user, log, async name =>
                {
                    var o = await svc.PlaceOrder(name!, request, ct);
                    return Results.Json(new { orderId = o.OrderId, orderDate = o.OrderDate, total = o.Total, items = o.Items, payment = o.Payment }, statusCode: 201);
                }))
            .WithTags("PaymentEndpoints");
}

public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = PaymentEndpointSupport.Jwt)] async (int orderId, ClaimsPrincipal user, [FromBody] PayRequest request, PaymentService svc, ILogger<PayOrderEndpoint> log, CancellationToken ct) =>
                await PaymentEndpointSupport.Run(user, log, async name =>
                {
                    var o = await svc.Pay(name!, orderId, request, ct);
                    return Results.Ok(new { orderId = o.OrderId, total = o.Total, payment = o.Payment });
                }))
            .WithTags("PaymentEndpoints");
}

public class FulfilOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId:int}/fulfil",
            [Authorize(Roles = PaymentEndpointSupport.Admins, AuthenticationSchemes = PaymentEndpointSupport.Jwt)] async (int orderId, PaymentService svc, ILogger<FulfilOrderEndpoint> log, CancellationToken ct) =>
                await PaymentEndpointSupport.Run(null, log, async _ =>
                {
                    var o = await svc.Fulfil(orderId, ct);
                    return Results.Ok(new { orderId = o.OrderId, total = o.Total, payment = o.Payment });
                }))
            .WithTags("PaymentEndpoints");
}

public class CancelOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId:int}/cancel",
            [Authorize(Roles = PaymentEndpointSupport.Admins, AuthenticationSchemes = PaymentEndpointSupport.Jwt)] async (int orderId, PaymentService svc, ILogger<CancelOrderEndpoint> log, CancellationToken ct) =>
                await PaymentEndpointSupport.Run(null, log, async _ =>
                {
                    var o = await svc.Cancel(orderId, ct);
                    return Results.Ok(new { orderId = o.OrderId, total = o.Total, payment = o.Payment });
                }))
            .WithTags("PaymentEndpoints");
}

public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = PaymentEndpointSupport.Jwt)] async (int orderId, ClaimsPrincipal user, [FromBody] RefundRequestBody request, PaymentService svc, ILogger<RefundOrderEndpoint> log, CancellationToken ct) =>
                await PaymentEndpointSupport.Run(user, log, async name =>
                {
                    var (r, o) = await svc.Refund(name!, orderId, request, ct);
                    return Results.Ok(new { refundId = r.PayPalRefundId, status = r.Status, amount = r.Amount, currency = r.Currency, orderId = o.OrderId, payment = o.Payment });
                }))
            .WithTags("PaymentEndpoints");
}

public class MyOrdersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = PaymentEndpointSupport.Jwt)] async (ClaimsPrincipal user, PaymentService svc, ILogger<MyOrdersEndpoint> log, CancellationToken ct) =>
                await PaymentEndpointSupport.Run(user, log, async name => Results.Ok(new { orders = await svc.MyOrders(name!, ct) })))
            .WithTags("PaymentEndpoints");
}

public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/reconciliation",
            [Authorize(Roles = PaymentEndpointSupport.Admins, AuthenticationSchemes = PaymentEndpointSupport.Jwt)] async (string? from, string? to, PaymentService svc, ILogger<ReconciliationEndpoint> log, CancellationToken ct) =>
                await PaymentEndpointSupport.Run(null, log, async _ =>
                {
                    const DateTimeStyles st = DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal;
                    if (!DateTimeOffset.TryParse(from, CultureInfo.InvariantCulture, st, out var f) || !DateTimeOffset.TryParse(to, CultureInfo.InvariantCulture, st, out var t))
                        throw new PaymentException(400, "bad_dates", "'from' and 'to' must be ISO-8601 date-times.");
                    return Results.Ok(await svc.Reconcile(f, t, ct));
                }))
            .WithTags("PaymentEndpoints");
}

public class SavePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = PaymentEndpointSupport.Jwt)] async (ClaimsPrincipal user, [FromBody] CardDetails card, [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey, PaymentService svc, ILogger<SavePaymentMethodEndpoint> log, CancellationToken ct) =>
                await PaymentEndpointSupport.Run(user, log, async name =>
                {
                    var m = await svc.SaveCard(name!, card, idempotencyKey, ct);
                    return Results.Json(m, statusCode: 201);
                }))
            .WithTags("PaymentEndpoints");
}

public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = PaymentEndpointSupport.Jwt)] async (ClaimsPrincipal user, PaymentService svc, ILogger<ListPaymentMethodsEndpoint> log, CancellationToken ct) =>
                await PaymentEndpointSupport.Run(user, log, async name => Results.Ok(new { paymentMethods = await svc.ListCards(name!, ct) })))
            .WithTags("PaymentEndpoints");
}

public class DeletePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = PaymentEndpointSupport.Jwt)] async (string paymentMethodId, ClaimsPrincipal user, PaymentService svc, ILogger<DeletePaymentMethodEndpoint> log, CancellationToken ct) =>
                await PaymentEndpointSupport.Run(user, log, async name =>
                {
                    await svc.DeleteCard(name!, paymentMethodId, ct);
                    return Results.NoContent();
                }))
            .WithTags("PaymentEndpoints");
}
