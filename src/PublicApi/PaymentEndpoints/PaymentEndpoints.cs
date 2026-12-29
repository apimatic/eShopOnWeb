using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.PayPal;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public record PlaceOrderRequest(List<OrderItemInput>? Items, AddressInput? ShipToAddress);
public record CardDto(string? Number, string? Expiry, string? SecurityCode, string? Name, BillingAddressInput? BillingAddress);
public record PayOrderRequest(CardDto? Card, Guid? PaymentMethodId);
public record SaveCardRequest(CardDto? Card);
public record RefundRequestDto(string? IdempotencyKey, decimal? Amount);

internal static class Api
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    public static string User(HttpContext ctx) =>
        ctx.User.Identity?.Name ?? ctx.User.FindFirstValue(ClaimTypes.Name) ?? throw new PaymentException(401, "unauthenticated", "No caller identity in the token.");

    public static CardInput? ToCard(CardDto? c) =>
        c is null ? null : new CardInput(c.Number ?? "", c.Expiry ?? "", c.SecurityCode ?? "", c.Name, c.BillingAddress);

    /// <summary>One boundary: PaymentException -> status + body; nothing card-related is ever echoed or logged.</summary>
    public static async Task<IResult> Run(HttpContext ctx, Func<Task<IResult>> action)
    {
        try { return await action(); }
        catch (PaymentException ex)
        {
            var log = ctx.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Payments");
            if (ex.Status >= 500) log.LogWarning("Payment request failed: {Code} {Status} ({Inner})", ex.Code, ex.Status, ex.InnerException?.GetType().Name);
            return Results.Json(new { error = ex.Code, message = ex.Message }, statusCode: ex.Status);
        }
        catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested) { return Results.StatusCode(499); }
        catch (OperationCanceledException)
        {
            return Results.Json(new { error = "timeout", message = "The operation exceeded its time budget; repeat the same request to settle it." }, statusCode: 504);
        }
    }
}

public class PlaceOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders", [Authorize(AuthenticationSchemes = Api.Scheme)] (HttpContext ctx, PlaceOrderRequest req, PaymentService svc) =>
            Api.Run(ctx, async () =>
            {
                var o = await svc.CreateOrderAsync(Api.User(ctx), req.Items, req.ShipToAddress, ctx.RequestAborted);
                return Results.Json(new { orderId = o.OrderId, o.Total, o.Payment.Currency, status = o.Payment.Status, order = o }, statusCode: 201);
            })).WithTags("PaymentEndpoints");
}

public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId:int}/pay", [Authorize(AuthenticationSchemes = Api.Scheme)] (HttpContext ctx, int orderId, PayOrderRequest req, PaymentService svc) =>
            Api.Run(ctx, async () =>
            {
                var p = await svc.PayAsync(Api.User(ctx), orderId, Api.ToCard(req.Card), req.PaymentMethodId);
                return Results.Ok(new { orderId, status = p.Status, payment = p });
            })).WithTags("PaymentEndpoints");
}

public class FulfilOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId:int}/fulfil", [Authorize(Roles = Api.Admin, AuthenticationSchemes = Api.Scheme)] (HttpContext ctx, int orderId, PaymentService svc) =>
            Api.Run(ctx, async () =>
            {
                var p = await svc.FulfilAsync(orderId);
                return Results.Ok(new { orderId, status = p.Status, payment = p });
            })).WithTags("PaymentEndpoints");
}

public class CancelOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId:int}/cancel", [Authorize(Roles = Api.Admin, AuthenticationSchemes = Api.Scheme)] (HttpContext ctx, int orderId, PaymentService svc) =>
            Api.Run(ctx, async () =>
            {
                var p = await svc.CancelAsync(orderId);
                return Results.Ok(new { orderId, status = p.Status, payment = p });
            })).WithTags("PaymentEndpoints");
}

public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId:int}/refunds", [Authorize(AuthenticationSchemes = Api.Scheme)] (HttpContext ctx, int orderId, RefundRequestDto req, PaymentService svc) =>
            Api.Run(ctx, async () =>
            {
                var key = req.IdempotencyKey ?? ctx.Request.Headers["Idempotency-Key"].FirstOrDefault() ?? "";
                var (refund, payment) = await svc.RefundAsync(Api.User(ctx), orderId, key, req.Amount);
                return Results.Ok(new { refundId = refund.RefundId, orderId, refund, status = payment.Status, payment });
            })).WithTags("PaymentEndpoints");
}

public class MyOrdersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/my-orders", [Authorize(AuthenticationSchemes = Api.Scheme)] (HttpContext ctx, PaymentService svc) =>
            Api.Run(ctx, async () => Results.Ok(new { orders = await svc.MyOrdersAsync(Api.User(ctx), ctx.RequestAborted) })))
            .WithTags("PaymentEndpoints");
}

public class SavePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/payment-methods", [Authorize(AuthenticationSchemes = Api.Scheme)] (HttpContext ctx, SaveCardRequest req, PaymentService svc) =>
            Api.Run(ctx, async () =>
            {
                var card = Api.ToCard(req.Card) ?? throw new PaymentException(400, "bad_card", "Card details are required.");
                var m = await svc.SaveCardAsync(Api.User(ctx), card);
                return Results.Json(new { paymentMethodId = m.PaymentMethodId, m.Brand, m.Last4, m.Expiry, m.Description }, statusCode: 201);
            })).WithTags("PaymentEndpoints");
}

public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/payment-methods", [Authorize(AuthenticationSchemes = Api.Scheme)] (HttpContext ctx, PaymentService svc) =>
            Api.Run(ctx, async () => Results.Ok(new { paymentMethods = await svc.ListCardsAsync(Api.User(ctx), ctx.RequestAborted) })))
            .WithTags("PaymentEndpoints");
}

public class DeletePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapDelete("api/payment-methods/{paymentMethodId:guid}", [Authorize(AuthenticationSchemes = Api.Scheme)] (HttpContext ctx, Guid paymentMethodId, PaymentService svc) =>
            Api.Run(ctx, async () =>
            {
                await svc.DeleteCardAsync(Api.User(ctx), paymentMethodId);
                return Results.Ok(new { paymentMethodId, deleted = true });
            })).WithTags("PaymentEndpoints");
}

public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/reconciliation", [Authorize(Roles = Api.Admin, AuthenticationSchemes = Api.Scheme)] (HttpContext ctx, string from, string to, PaymentService svc) =>
            Api.Run(ctx, async () =>
            {
                if (!DateTimeOffset.TryParse(from, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var f) ||
                    !DateTimeOffset.TryParse(to, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t))
                    throw new PaymentException(400, "bad_range", "'from' and 'to' must be ISO-8601 date-times.");
                return Results.Ok(await svc.ReconcileAsync(f, t));
            })).WithTags("PaymentEndpoints");
}
