using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

internal static class Auth
{
    public const string Shopper = JwtBearerDefaults.AuthenticationScheme;

    public static string Buyer(ClaimsPrincipal user) =>
        user.Identity?.Name ?? throw new PaymentException(401, "unauthenticated", "The token carries no identity.");
}

// ---------------------------------------------------------------- requests
// Endpoint instances are shared across requests, so everything request-specific travels in these records.
public record PlaceOrderCall(string Buyer, PlaceOrderRequest Body);
public record PayOrderCall(string Buyer, int OrderId, PayOrderRequest Body);
public record RefundOrderCall(string Buyer, int OrderId, string? HeaderKey, RefundOrderRequest Body);
public record SavePaymentMethodCall(string Buyer, SavePaymentMethodRequest Body);
public record DeletePaymentMethodCall(string Buyer, string PaymentMethodId);

public record PlaceOrderLine(int CatalogItemId, int Quantity);
public record PlaceOrderRequest(List<PlaceOrderLine>? Items, ShipToInput? ShipTo);
public record PayOrderRequest(string? PaymentMethodId, CardInput? Card);
public record RefundOrderRequest(decimal? Amount, string? IdempotencyKey);
public record SavePaymentMethodRequest(CardInput? Card, string? ClientRequestId);

// ------------------------------------------------------------------ orders

/// <summary>Places an order from catalog items (priced from the catalog); it starts awaiting payment.</summary>
public class PlaceOrderEndpoint : IEndpoint<IResult, PlaceOrderCall, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = Auth.Shopper)] async (PlaceOrderRequest request, ClaimsPrincipal user, PaymentService service) =>
            {
                return await HandleAsync(new PlaceOrderCall(Auth.Buyer(user), request), service);
            })
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(PlaceOrderCall call, PaymentService service)
    {
        var buyer = call.Buyer;
        var request = call.Body;
        var id = await service.PlaceOrderAsync(buyer, request.Items?.Select(i => new OrderLineInput(i.CatalogItemId, i.Quantity)).ToList(), request.ShipTo, CancellationToken.None);
        var mine = (await service.MyOrdersAsync(buyer, CancellationToken.None)).First(o => o.OrderId == id);
        return Results.Ok(new { orderId = id, status = mine.Payment.Status, total = mine.Payment.Total, currency = mine.Payment.Currency });
    }
}

/// <summary>Authorizes (holds, does not capture) the order total with a one-off card or a saved card.</summary>
public class PayOrderEndpoint : IEndpoint<IResult, PayOrderCall, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/pay",
            [Authorize(AuthenticationSchemes = Auth.Shopper)] async (int orderId, PayOrderRequest request, ClaimsPrincipal user, PaymentService service) =>
            {
                return await HandleAsync(new PayOrderCall(Auth.Buyer(user), orderId, request), service);
            })
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(PayOrderCall call, PaymentService service) =>
        Results.Ok(await service.PayAsync(call.Buyer, call.OrderId, new PayInput(call.Body.PaymentMethodId, call.Body.Card), CancellationToken.None));
}

/// <summary>Operator: marks the order fulfilled — this is when the money is captured.</summary>
public class FulfilOrderEndpoint : IEndpoint<IResult, int, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/fulfil",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = Auth.Shopper)] async (int orderId, PaymentService service) =>
                await HandleAsync(orderId, service))
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(int orderId, PaymentService service) =>
        Results.Ok(await service.FulfilAsync(orderId, CancellationToken.None));
}

/// <summary>Operator: cancels an unfulfilled order and releases any held funds.</summary>
public class CancelOrderEndpoint : IEndpoint<IResult, int, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/cancel",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = Auth.Shopper)] async (int orderId, PaymentService service) =>
                await HandleAsync(orderId, service))
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(int orderId, PaymentService service) =>
        Results.Ok(await service.CancelAsync(orderId, CancellationToken.None));
}

/// <summary>Refunds (fully or partly) the captured payment of the caller's own order. The idempotency key comes from the body or an Idempotency-Key header.</summary>
public class RefundOrderEndpoint : IEndpoint<IResult, RefundOrderCall, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/refunds",
            [Authorize(AuthenticationSchemes = Auth.Shopper)] async (int orderId, RefundOrderRequest request, ClaimsPrincipal user, PaymentService service, [FromHeader(Name = "Idempotency-Key")] string? headerKey) =>
            {
                return await HandleAsync(new RefundOrderCall(Auth.Buyer(user), orderId, headerKey, request), service);
            })
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(RefundOrderCall call, PaymentService service)
    {
        var (refund, order) = await service.RefundAsync(call.Buyer, call.OrderId, call.Body.Amount, call.Body.IdempotencyKey ?? call.HeaderKey, CancellationToken.None);
        return Results.Ok(new { refundId = refund.RefundId, status = refund.Status, amount = refund.Amount, order });
    }
}

/// <summary>The caller's orders with their payment state.</summary>
public class MyOrdersEndpoint : IEndpoint<IResult, ClaimsPrincipal, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = Auth.Shopper)] async (ClaimsPrincipal user, PaymentService service) =>
                await HandleAsync(user, service))
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(ClaimsPrincipal user, PaymentService service) =>
        Results.Ok(new { orders = await service.MyOrdersAsync(Auth.Buyer(user), CancellationToken.None) });
}

/// <summary>Operator: PayPal's transaction record for a date range lined up against eShop orders.</summary>
public class ReconciliationEndpoint : IEndpoint<IResult, (string? From, string? To), PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = Auth.Shopper)] async (string? from, string? to, PaymentService service) =>
                await HandleAsync((from, to), service))
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync((string? From, string? To) range, PaymentService service)
    {
        var from = ParseDate(range.From, "from");
        var to = ParseDate(range.To, "to");
        return Results.Ok(await service.ReconcileAsync(from, to, CancellationToken.None));
    }

    private static DateTimeOffset ParseDate(string? value, string name)
    {
        // A '+' in a query string arrives as a space; restore it.
        if (value is not null && DateTimeOffset.TryParse(value.Trim().Replace(' ', '+'), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d))
            return d;
        throw new PaymentException(400, "invalid_request", $"'{name}' must be an ISO-8601 date-time.");
    }
}

// ------------------------------------------------------------ saved cards

/// <summary>Saves a card for the signed-in shopper (vaulted at PayPal; never stored here).</summary>
public class SavePaymentMethodEndpoint : IEndpoint<IResult, SavePaymentMethodCall, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = Auth.Shopper)] async (SavePaymentMethodRequest request, ClaimsPrincipal user, PaymentService service) =>
            {
                return await HandleAsync(new SavePaymentMethodCall(Auth.Buyer(user), request), service);
            })
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(SavePaymentMethodCall call, PaymentService service)
    {
        if (call.Body.Card is null) throw new PaymentException(400, "invalid_request", "Card details are required.");
        return Results.Ok(await service.SaveCardAsync(call.Buyer, call.Body.Card, call.Body.ClientRequestId, CancellationToken.None));
    }
}

/// <summary>The caller's saved cards.</summary>
public class ListPaymentMethodsEndpoint : IEndpoint<IResult, ClaimsPrincipal, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = Auth.Shopper)] async (ClaimsPrincipal user, PaymentService service) =>
                await HandleAsync(user, service))
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(ClaimsPrincipal user, PaymentService service) =>
        Results.Ok(new { paymentMethods = await service.ListCardsAsync(Auth.Buyer(user), CancellationToken.None) });
}

/// <summary>Removes one of the caller's saved cards.</summary>
public class DeletePaymentMethodEndpoint : IEndpoint<IResult, DeletePaymentMethodCall, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = Auth.Shopper)] async (string paymentMethodId, ClaimsPrincipal user, PaymentService service) =>
            {
                return await HandleAsync(new DeletePaymentMethodCall(Auth.Buyer(user), paymentMethodId), service);
            })
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(DeletePaymentMethodCall call, PaymentService service)
    {
        await service.DeleteCardAsync(call.Buyer, call.PaymentMethodId, CancellationToken.None);
        return Results.NoContent();
    }
}
