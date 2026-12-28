using System;
using System.Globalization;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Payments;

internal static class PaymentEndpointAuth
{
    public const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The caller's identity comes from the JWT only.</summary>
    public static string UserName(ClaimsPrincipal user) =>
        user.Identity?.Name ?? throw new PaymentException(System.Net.HttpStatusCode.Unauthorized, "unauthenticated", "No caller identity.");
}

// ---- Flow 1: orders -------------------------------------------------------------------------------------

/// <summary>Places an order from catalog items; it starts awaiting payment.</summary>
public class PlaceOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = PaymentEndpointAuth.Scheme)] async (PlaceOrderRequest request, ClaimsPrincipal user, PaymentService service, CancellationToken ct) =>
                Results.Ok(await service.PlaceOrderAsync(PaymentEndpointAuth.UserName(user), request, ct)))
            .Produces<PlaceOrderResponse>().WithTags("PaymentEndpoints");
    }
}

/// <summary>Authorizes (holds) the order total with a card or a saved card.</summary>
public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/pay",
            [Authorize(AuthenticationSchemes = PaymentEndpointAuth.Scheme)] async (int orderId, PayRequest request, ClaimsPrincipal user, PaymentService service, CancellationToken ct) =>
                Results.Ok(await service.PayAsync(PaymentEndpointAuth.UserName(user), orderId, request, ct)))
            .Produces<PaymentActionResponse>().WithTags("PaymentEndpoints");
    }
}

/// <summary>Operator: marks the order fulfilled and captures the held money.</summary>
public class FulfilOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/fulfil",
            [Authorize(Roles = PaymentEndpointAuth.Admin, AuthenticationSchemes = PaymentEndpointAuth.Scheme)] async (int orderId, PaymentService service, CancellationToken ct) =>
                Results.Ok(await service.FulfilAsync(orderId, ct)))
            .Produces<PaymentActionResponse>().WithTags("PaymentEndpoints");
    }
}

/// <summary>Operator: cancels before fulfilment and releases the held funds.</summary>
public class CancelOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/cancel",
            [Authorize(Roles = PaymentEndpointAuth.Admin, AuthenticationSchemes = PaymentEndpointAuth.Scheme)] async (int orderId, PaymentService service, CancellationToken ct) =>
                Results.Ok(await service.CancelAsync(orderId, ct)))
            .Produces<PaymentActionResponse>().WithTags("PaymentEndpoints");
    }
}

/// <summary>Refunds a captured payment (full or partial) under a caller-supplied idempotency key.</summary>
public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/refunds",
            [Authorize(AuthenticationSchemes = PaymentEndpointAuth.Scheme)] async (int orderId, RefundOrderRequest request, ClaimsPrincipal user, PaymentService service, CancellationToken ct) =>
                Results.Ok(await service.RefundAsync(PaymentEndpointAuth.UserName(user), orderId, request, ct)))
            .Produces<RefundResponse>().WithTags("PaymentEndpoints");
    }
}

/// <summary>The caller's orders with their payment state.</summary>
public class MyOrdersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = PaymentEndpointAuth.Scheme)] async (ClaimsPrincipal user, PaymentService service, CancellationToken ct) =>
                Results.Ok(await service.MyOrdersAsync(PaymentEndpointAuth.UserName(user), ct)))
            .Produces<System.Collections.Generic.List<OrderView>>().WithTags("PaymentEndpoints");
    }
}

/// <summary>Operator: PayPal's transactions for a date range lined up against eShop orders.</summary>
public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = PaymentEndpointAuth.Admin, AuthenticationSchemes = PaymentEndpointAuth.Scheme)] async (string from, string to, PaymentService service, CancellationToken ct) =>
            {
                if (!TryParse(from, out var f) || !TryParse(to, out var t))
                    throw PaymentException.BadRequest("'from' and 'to' must be ISO-8601 date-times.");
                return Results.Ok(await service.ReconcileAsync(f, t, ct));
            })
            .Produces<ReconciliationReport>().WithTags("PaymentEndpoints");
    }

    private static bool TryParse(string? s, out DateTimeOffset value) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out value);
}

// ---- Flow 2: saved cards --------------------------------------------------------------------------------

public class SavePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = PaymentEndpointAuth.Scheme)] async (SaveCardRequest request, ClaimsPrincipal user, PaymentService service, CancellationToken ct) =>
                Results.Ok(await service.SaveCardAsync(PaymentEndpointAuth.UserName(user), request, ct)))
            .Produces<PaymentMethodView>().WithTags("PaymentEndpoints");
    }
}

public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = PaymentEndpointAuth.Scheme)] async (ClaimsPrincipal user, PaymentService service, CancellationToken ct) =>
                Results.Ok(await service.ListCardsAsync(PaymentEndpointAuth.UserName(user), ct)))
            .Produces<System.Collections.Generic.List<PaymentMethodView>>().WithTags("PaymentEndpoints");
    }
}

public class DeletePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = PaymentEndpointAuth.Scheme)] async (string paymentMethodId, ClaimsPrincipal user, PaymentService service, CancellationToken ct) =>
            {
                await service.DeleteCardAsync(PaymentEndpointAuth.UserName(user), paymentMethodId, ct);
                return Results.NoContent();
            })
            .WithTags("PaymentEndpoints");
    }
}
