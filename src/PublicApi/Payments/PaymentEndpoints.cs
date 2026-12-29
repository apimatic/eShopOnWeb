using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record PlaceOrderRequest(List<OrderLineInput>? Items, ShipToInput? ShipTo);

internal static class Caller
{
    public static string Buyer(ClaimsPrincipal user) =>
        user.Identity?.Name ?? user.FindFirstValue(ClaimTypes.Name) ?? throw new PaymentException(401, "Caller identity is missing from the token.");
}

/// <summary>Shopper-scoped endpoints: act only on the caller's own orders and saved cards.</summary>
public class ShopperPaymentEndpoints : IEndpoint
{
    private const string Jwt = JwtBearerDefaults.AuthenticationScheme;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders", [Authorize(AuthenticationSchemes = Jwt)] async (PlaceOrderRequest request, ClaimsPrincipal user, OrderPaymentService svc) =>
        {
            var result = await svc.PlaceOrderAsync(Caller.Buyer(user), request.Items, request.ShipTo);
            return Results.Json(result, statusCode: StatusCodes.Status201Created);
        }).WithTags("PaymentEndpoints");

        app.MapPost("api/orders/{orderId}/pay", [Authorize(AuthenticationSchemes = Jwt)] async (int orderId, PayInput request, ClaimsPrincipal user, OrderPaymentService svc) =>
            Results.Ok(await svc.PayAsync(Caller.Buyer(user), orderId, request))).WithTags("PaymentEndpoints");

        app.MapPost("api/orders/{orderId}/refunds", [Authorize(AuthenticationSchemes = Jwt)] async (int orderId, RefundInput request,
            [FromHeader(Name = "Idempotency-Key")] string? headerKey, ClaimsPrincipal user, OrderPaymentService svc) =>
            Results.Ok(await svc.RefundAsync(Caller.Buyer(user), orderId, request with { IdempotencyKey = request.IdempotencyKey ?? headerKey })))
            .WithTags("PaymentEndpoints");

        app.MapGet("api/my-orders", [Authorize(AuthenticationSchemes = Jwt)] async (ClaimsPrincipal user, OrderPaymentService svc) =>
            Results.Ok(new { orders = await svc.MyOrdersAsync(Caller.Buyer(user)) })).WithTags("PaymentEndpoints");

        app.MapPost("api/payment-methods", [Authorize(AuthenticationSchemes = Jwt)] async (CardInput request, ClaimsPrincipal user, SavedCardService svc) =>
        {
            var saved = await svc.SaveAsync(Caller.Buyer(user), request);
            return Results.Json(saved, statusCode: StatusCodes.Status201Created);
        }).WithTags("PaymentEndpoints");

        app.MapGet("api/payment-methods", [Authorize(AuthenticationSchemes = Jwt)] async (ClaimsPrincipal user, SavedCardService svc) =>
            Results.Ok(new { paymentMethods = await svc.ListAsync(Caller.Buyer(user)), truncated = false })).WithTags("PaymentEndpoints");

        app.MapDelete("api/payment-methods/{paymentMethodId}", [Authorize(AuthenticationSchemes = Jwt)] async (int paymentMethodId, ClaimsPrincipal user, SavedCardService svc) =>
        {
            await svc.DeleteAsync(Caller.Buyer(user), paymentMethodId);
            return Results.NoContent();
        }).WithTags("PaymentEndpoints");
    }
}

/// <summary>Operator endpoints: administrator role only.</summary>
public class OperatorPaymentEndpoints : IEndpoint
{
    private const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    private const string Jwt = JwtBearerDefaults.AuthenticationScheme;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/fulfil", [Authorize(Roles = Admin, AuthenticationSchemes = Jwt)] async (int orderId, OrderPaymentService svc) =>
            Results.Ok(await svc.FulfilAsync(orderId))).WithTags("PaymentEndpoints");

        app.MapPost("api/orders/{orderId}/cancel", [Authorize(Roles = Admin, AuthenticationSchemes = Jwt)] async (int orderId, OrderPaymentService svc) =>
            Results.Ok(await svc.CancelAsync(orderId))).WithTags("PaymentEndpoints");

        app.MapGet("api/reconciliation", [Authorize(Roles = Admin, AuthenticationSchemes = Jwt)] async (DateTimeOffset from, DateTimeOffset to, ReconciliationService svc) =>
            Results.Ok(await svc.ReportAsync(from, to))).WithTags("PaymentEndpoints");
    }
}
