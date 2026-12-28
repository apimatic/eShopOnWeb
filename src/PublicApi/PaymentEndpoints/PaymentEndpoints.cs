using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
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

public record PlaceOrderItem(int CatalogItemId, int Quantity);
public record PlaceOrderRequest(List<PlaceOrderItem>? Items, ShipTo? ShipToAddress);
public record BillingAddressDto(string? CountryCode, string? PostalCode);
public record CardDto(string? Number, string? Expiry, string? SecurityCode, string? Name, BillingAddressDto? BillingAddress);
public record PayRequest(CardDto? Card, int? PaymentMethodId, decimal? Amount);
public record RefundBody(string? IdempotencyKey, decimal? Amount);

internal static class Http
{
    public const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The JWT carries only ClaimTypes.Name (the user name) — that is the shopper id and Order.BuyerId.</summary>
    public static string? Shopper(ClaimsPrincipal u) => u.Identity?.Name ?? u.FindFirstValue(ClaimTypes.Name);

    public static CardInput? ToCard(CardDto? c)
    {
        if (c is null) return null;
        return new CardInput((c.Number ?? "").Replace(" ", "").Replace("-", ""), PaymentService.NormalizeExpiry(c.Expiry),
            c.SecurityCode, c.Name, c.BillingAddress?.CountryCode, c.BillingAddress?.PostalCode);
    }

    public static async Task<IResult> Run(Func<Task<IResult>> f, ILogger log)
    {
        try { return await f(); }
        catch (PaymentException ex)
        {
            if (ex.StatusCode >= 500) log.LogWarning("Payment request failed: {Status} {Message} debugId={DebugId}", ex.StatusCode, ex.Message, ex.DebugId);
            return Results.Json(new { statusCode = ex.StatusCode, message = ex.Message, payPalDebugId = ex.DebugId, outcomeUnknown = ex.OutcomeUnknown },
                statusCode: ex.StatusCode);
        }
    }
}

public class PlaceOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders", [Authorize(AuthenticationSchemes = Http.Scheme)] async
            (PlaceOrderRequest req, ClaimsPrincipal user, PaymentService svc, ILogger<PlaceOrderEndpoint> log, CancellationToken ct) =>
            await Http.Run(async () =>
            {
                var id = await svc.PlaceOrderAsync(Http.Shopper(user)!, (req.Items ?? new()).ConvertAll(i => new OrderLine(i.CatalogItemId, i.Quantity)), req.ShipToAddress, ct);
                return Results.Ok(new { orderId = id, state = "AwaitingPayment" });
            }, log)).WithTags("PaymentEndpoints");
}

public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId:int}/pay", [Authorize(AuthenticationSchemes = Http.Scheme)] async
            (int orderId, PayRequest req, ClaimsPrincipal user, PaymentService svc, ILogger<PayOrderEndpoint> log, CancellationToken ct) =>
            await Http.Run(async () =>
                Results.Ok(await svc.PayAsync(orderId, Http.Shopper(user)!, new PayInput(Http.ToCard(req.Card), req.PaymentMethodId, req.Amount), CancellationToken.None)), log))
            .WithTags("PaymentEndpoints");
}

public class FulfilOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId:int}/fulfil", [Authorize(Roles = Http.Admin, AuthenticationSchemes = Http.Scheme)] async
            (int orderId, PaymentService svc, ILogger<FulfilOrderEndpoint> log) =>
            await Http.Run(async () => Results.Ok(await svc.FulfilAsync(orderId, CancellationToken.None)), log))
            .WithTags("PaymentEndpoints");
}

public class CancelOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId:int}/cancel", [Authorize(Roles = Http.Admin, AuthenticationSchemes = Http.Scheme)] async
            (int orderId, PaymentService svc, ILogger<CancelOrderEndpoint> log) =>
            await Http.Run(async () => Results.Ok(await svc.CancelAsync(orderId, CancellationToken.None)), log))
            .WithTags("PaymentEndpoints");
}

public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId:int}/refunds", [Authorize(AuthenticationSchemes = Http.Scheme)] async
            (int orderId, RefundBody req, ClaimsPrincipal user, PaymentService svc, ILogger<RefundOrderEndpoint> log) =>
            await Http.Run(async () =>
            {
                var (body, refundId) = await svc.RefundAsync(orderId, Http.Shopper(user)!, req.IdempotencyKey ?? "", req.Amount, CancellationToken.None);
                return Results.Ok(body);
            }, log)).WithTags("PaymentEndpoints");
}

public class MyOrdersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/my-orders", [Authorize(AuthenticationSchemes = Http.Scheme)] async
            (ClaimsPrincipal user, PaymentService svc, ILogger<MyOrdersEndpoint> log, CancellationToken ct) =>
            await Http.Run(async () => Results.Ok(new { orders = await svc.MyOrdersAsync(Http.Shopper(user)!, ct) }), log))
            .WithTags("PaymentEndpoints");
}

public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/reconciliation", [Authorize(Roles = Http.Admin, AuthenticationSchemes = Http.Scheme)] async
            (string? from, string? to, PaymentService svc, ILogger<ReconciliationEndpoint> log, CancellationToken ct) =>
            await Http.Run(async () =>
            {
                if (!DateTimeOffset.TryParse(from, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var f)
                    || !DateTimeOffset.TryParse(to, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var t))
                    throw new PaymentException(400, "'from' and 'to' must be ISO-8601 date-times.");
                return Results.Ok(await svc.ReconcileAsync(f, t, ct));
            }, log)).WithTags("PaymentEndpoints");
}

public class SavePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/payment-methods", [Authorize(AuthenticationSchemes = Http.Scheme)] async
            (CardDto card, ClaimsPrincipal user, PaymentService svc, ILogger<SavePaymentMethodEndpoint> log) =>
            await Http.Run(async () => Results.Ok(await svc.SaveCardAsync(Http.Shopper(user)!, Http.ToCard(card)!, CancellationToken.None)), log))
            .WithTags("PaymentEndpoints");
}

public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/payment-methods", [Authorize(AuthenticationSchemes = Http.Scheme)] async
            (ClaimsPrincipal user, PaymentService svc, ILogger<ListPaymentMethodsEndpoint> log, CancellationToken ct) =>
            await Http.Run(async () => Results.Ok(new { paymentMethods = await svc.ListCardsAsync(Http.Shopper(user)!, ct) }), log))
            .WithTags("PaymentEndpoints");
}

public class DeletePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapDelete("api/payment-methods/{paymentMethodId:int}", [Authorize(AuthenticationSchemes = Http.Scheme)] async
            (int paymentMethodId, ClaimsPrincipal user, PaymentService svc, ILogger<DeletePaymentMethodEndpoint> log) =>
            await Http.Run(async () =>
            {
                await svc.DeleteCardAsync(Http.Shopper(user)!, paymentMethodId, CancellationToken.None);
                return Results.NoContent();
            }, log)).WithTags("PaymentEndpoints");
}
