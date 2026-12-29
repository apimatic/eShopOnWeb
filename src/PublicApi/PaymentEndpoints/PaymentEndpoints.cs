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
using Roles = BlazorShared.Authorization.Constants.Roles;
using static Microsoft.eShopWeb.PublicApi.PaymentEndpoints.PaymentEndpointSupport;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public record PlaceOrderRequest(System.Collections.Generic.List<PlaceOrderItem>? Items, ShipTo? ShipToAddress);
public record PayRequest(CardInput? Card, string? PaymentMethodId);
public record RefundRequest(string? IdempotencyKey, decimal? Amount);

/// <summary>Places an order for the signed-in shopper. The order starts awaiting payment.</summary>
public class PlaceOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PlaceOrderRequest request, ClaimsPrincipal user, OrderPaymentService service, CancellationToken ct) =>
            {
                var order = await service.PlaceOrderAsync(UserId(user), new PlaceOrderCommand(request.Items, request.ShipToAddress), ct);
                return Results.Created($"api/orders/{order.OrderId}", new { orderId = order.OrderId, order });
            }).Produces<OrderView>(201).WithTags(Tag);
}

/// <summary>Authorizes (holds, does not take) the order total with a one-off card or one of the shopper's saved cards.</summary>
public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PayRequest request, ClaimsPrincipal user, OrderPaymentService service, CancellationToken ct) =>
                Results.Ok(await service.PayAsync(orderId, UserId(user), new PayCommand(request.Card, request.PaymentMethodId), ct)))
            .Produces<OrderView>().WithTags(Tag);
}

/// <summary>Operator: marks the order fulfilled, which is when the held money is captured.</summary>
public class FulfilOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId:int}/fulfil",
            [Authorize(Roles = Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, OrderPaymentService service, CancellationToken ct) =>
                Results.Ok(await service.FulfilAsync(orderId, ct)))
            .Produces<OrderView>().WithTags(Tag);
}

/// <summary>Operator: cancels before fulfilment and releases the held funds.</summary>
public class CancelOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId:int}/cancel",
            [Authorize(Roles = Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, OrderPaymentService service, CancellationToken ct) =>
                Results.Ok(await service.CancelAsync(orderId, ct)))
            .Produces<OrderView>().WithTags(Tag);
}

/// <summary>Refunds (fully or partly) the captured payment of the caller's own fulfilled order; idempotent per key.</summary>
public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundRequest request, HttpRequest http, ClaimsPrincipal user, OrderPaymentService service, CancellationToken ct) =>
            {
                var key = request.IdempotencyKey ?? http.Headers["Idempotency-Key"].ToString();
                var result = await service.RefundAsync(orderId, UserId(user), new RefundCommand(key, request.Amount), ct);
                return Results.Ok(result);
            }).Produces<RefundResultView>().WithTags(Tag);
}

/// <summary>The caller's orders with their payment state.</summary>
public class MyOrdersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, OrderPaymentService service, CancellationToken ct) =>
                Results.Ok(new { orders = await service.MyOrdersAsync(UserId(user), ct) }))
            .WithTags(Tag);
}

/// <summary>Operator: PayPal's transaction record for a range lined up against eShop orders.</summary>
public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/reconciliation",
            [Authorize(Roles = Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, ReconciliationService service, CancellationToken ct) =>
            {
                if (!DateTimeOffset.TryParse(from, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var f) ||
                    !DateTimeOffset.TryParse(to, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var t))
                    throw PaymentException.Invalid("'from' and 'to' are required ISO-8601 date-times.");
                return Results.Ok(await service.ReconcileAsync(f, t, ct));
            }).Produces<ReconciliationReport>().WithTags(Tag);
}

/// <summary>Saves a card for the signed-in shopper.</summary>
public class SavePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CardInput card, ClaimsPrincipal user, PaymentMethodService service, CancellationToken ct) =>
            {
                var method = await service.SaveAsync(UserId(user), card, ct);
                return Results.Created($"api/payment-methods/{method.PaymentMethodId}", method);
            }).Produces<PaymentMethodView>(201).WithTags(Tag);
}

/// <summary>The caller's saved cards.</summary>
public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, PaymentMethodService service, CancellationToken ct) =>
                Results.Ok(new { paymentMethods = await service.ListAsync(UserId(user), ct) }))
            .WithTags(Tag);
}

/// <summary>Removes one of the caller's saved cards.</summary>
public class DeletePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string paymentMethodId, ClaimsPrincipal user, PaymentMethodService service, CancellationToken ct) =>
            {
                await service.DeleteAsync(UserId(user), paymentMethodId, ct);
                return Results.NoContent();
            }).WithTags(Tag);
}
