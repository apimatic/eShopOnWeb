using System;
using System.Collections.Generic;
using System.Net;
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

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

internal static class PaymentEndpointSupport
{
    public const string Jwt = JwtBearerDefaults.AuthenticationScheme;
    public const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>The caller's identity comes from the JWT, never from the request.</summary>
    public static string Buyer(ClaimsPrincipal user) =>
        user.FindFirst(ClaimTypes.Name)?.Value is { Length: > 0 } name ? name
        : throw new PaymentException(HttpStatusCode.Unauthorized, "The token carries no user name.");
}

// ---- Orders -------------------------------------------------------------------------------------

public record CreateOrderBody(List<NewOrderItem>? Items, NewOrderAddress? ShipToAddress);

/// <summary>Places an order from catalog items. The order starts in AwaitingPayment.</summary>
public class CreateOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = PaymentEndpointSupport.Jwt)] async (CreateOrderBody body, ClaimsPrincipal user, PaymentService service, CancellationToken ct) =>
            {
                var view = await service.PlaceOrderAsync(PaymentEndpointSupport.Buyer(user), body.Items, body.ShipToAddress, ct);
                return Results.Ok(new { orderId = view.OrderId, status = view.Status, total = view.Total, currency = view.Currency, order = view });
            }).Produces(200).WithTags("PaymentEndpoints");
}

public class MyOrdersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = PaymentEndpointSupport.Jwt)] async (ClaimsPrincipal user, PaymentService service, CancellationToken ct) =>
                Results.Ok(new { orders = await service.MyOrdersAsync(PaymentEndpointSupport.Buyer(user), ct) }))
            .Produces(200).WithTags("PaymentEndpoints");
}

/// <summary>Card details for a one-off payment, or the id of one of the caller's saved cards.</summary>
public class PayBody : CardInput
{
    public CardInput? Card { get; set; }
    public string? PaymentMethodId { get; set; }
}

/// <summary>Authorizes (holds, does not take) the order total.</summary>
public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = PaymentEndpointSupport.Jwt)] async (int orderId, PayBody? body, ClaimsPrincipal user, PaymentService service, CancellationToken ct) =>
            {
                body ??= new PayBody();
                var card = body.Card is { HasAny: true } ? body.Card : body;
                var view = await service.PayAsync(PaymentEndpointSupport.Buyer(user), orderId, card, body.PaymentMethodId, ct);
                return Results.Ok(new { orderId, status = view.Status, order = view });
            }).Produces(200).WithTags("PaymentEndpoints");
}

/// <summary>Operator: marks the order fulfilled, which captures the held money.</summary>
public class FulfilOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId:int}/fulfil",
            [Authorize(Roles = PaymentEndpointSupport.Admins, AuthenticationSchemes = PaymentEndpointSupport.Jwt)] async (int orderId, PaymentService service, CancellationToken ct) =>
            {
                var view = await service.FulfilAsync(orderId, ct);
                return Results.Ok(new { orderId, status = view.Status, order = view });
            }).Produces(200).WithTags("PaymentEndpoints");
}

/// <summary>Operator: cancels before fulfilment, releasing the held funds.</summary>
public class CancelOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId:int}/cancel",
            [Authorize(Roles = PaymentEndpointSupport.Admins, AuthenticationSchemes = PaymentEndpointSupport.Jwt)] async (int orderId, PaymentService service, CancellationToken ct) =>
            {
                var view = await service.CancelAsync(orderId, ct);
                return Results.Ok(new { orderId, status = view.Status, order = view });
            }).Produces(200).WithTags("PaymentEndpoints");
}

public record RefundBody(decimal? Amount, string? IdempotencyKey);

/// <summary>Refunds a captured payment, fully or partly. Repeating an idempotency key returns the original refund.</summary>
public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = PaymentEndpointSupport.Jwt)] async (int orderId, RefundBody? body, HttpRequest http, ClaimsPrincipal user, PaymentService service, CancellationToken ct) =>
            {
                var key = body?.IdempotencyKey;
                if (string.IsNullOrWhiteSpace(key)) key = http.Headers["Idempotency-Key"].ToString();
                var result = await service.RefundAsync(PaymentEndpointSupport.Buyer(user), orderId, body?.Amount, key, ct);
                return Results.Ok(new { refundId = result.RefundId, orderId, status = result.Status, amount = result.Amount, replayed = result.Replayed, payment = result.Payment });
            }).Produces(200).WithTags("PaymentEndpoints");
}

public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/reconciliation",
            [Authorize(Roles = PaymentEndpointSupport.Admins, AuthenticationSchemes = PaymentEndpointSupport.Jwt)] async (string? from, string? to, ReconciliationService service, CancellationToken ct) =>
            {
                if (!ReconciliationService.TryParseInstant(from, out var f) || !ReconciliationService.TryParseInstant(to, out var t))
                    throw new PaymentException(HttpStatusCode.BadRequest, "'from' and 'to' are required ISO-8601 date-times.");
                return Results.Ok(await service.BuildAsync(f, t, ct));
            }).Produces(200).WithTags("PaymentEndpoints");
}

// ---- Saved cards --------------------------------------------------------------------------------

public class SaveCardBody : CardInput
{
    public string? IdempotencyKey { get; set; }
}

public class SavePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = PaymentEndpointSupport.Jwt)] async (SaveCardBody? body, ClaimsPrincipal user, PaymentService service, CancellationToken ct) =>
            {
                var card = await service.SaveCardAsync(PaymentEndpointSupport.Buyer(user), body, body?.IdempotencyKey, ct);
                return Results.Ok(new { paymentMethodId = card.PaymentMethodId, brand = card.Brand, lastDigits = card.LastDigits, expiry = card.Expiry, cardholderName = card.CardholderName, paymentMethod = card });
            }).Produces(200).WithTags("PaymentEndpoints");
}

public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = PaymentEndpointSupport.Jwt)] async (ClaimsPrincipal user, PaymentService service, CancellationToken ct) =>
                Results.Ok(new { paymentMethods = await service.ListCardsAsync(PaymentEndpointSupport.Buyer(user), ct) }))
            .Produces(200).WithTags("PaymentEndpoints");
}

public class DeletePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = PaymentEndpointSupport.Jwt)] async (string paymentMethodId, ClaimsPrincipal user, PaymentService service, CancellationToken ct) =>
            {
                await service.DeleteCardAsync(PaymentEndpointSupport.Buyer(user), paymentMethodId, ct);
                return Results.Ok(new { paymentMethodId, deleted = true });
            }).Produces(200).WithTags("PaymentEndpoints");
}
