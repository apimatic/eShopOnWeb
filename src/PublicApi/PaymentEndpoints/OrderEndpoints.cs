using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.PayPal;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>POST /api/orders — place an order from catalog items (state: AwaitingPayment).</summary>
public class PlaceOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PlaceOrderRequest request, ClaimsPrincipal user, OrderPlacementService service, HttpContext http) =>
            {
                var view = await service.PlaceAsync(CallerIdentity.BuyerId(user), request, http.RequestAborted);
                return Results.Created($"api/my-orders", view);
            })
            .Produces<OrderView>(StatusCodes.Status201Created)
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>GET /api/my-orders — the caller's orders with their payment state.</summary>
public class MyOrdersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, OrderPaymentService service, HttpContext http) =>
            {
                var orders = await service.MyOrdersAsync(CallerIdentity.BuyerId(user), http.RequestAborted);
                return Results.Ok(new { orders });
            })
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>POST /api/orders/{orderId}/pay — authorize (hold) the order total; nothing is captured.</summary>
public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PayOrderRequest request, ClaimsPrincipal user, OrderPaymentService service) =>
            {
                // the payment must finish even if the caller hangs up: do not tie it to RequestAborted
                var view = await service.PayAsync(CallerIdentity.BuyerId(user), orderId, request, default);
                return Results.Ok(view);
            })
            .Produces<OrderView>()
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>POST /api/orders/{orderId}/fulfil — operator: captures the authorized money.</summary>
public class FulfilOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/fulfil",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, OrderPaymentService service) => Results.Ok(await service.FulfilAsync(orderId, default)))
            .Produces<OrderView>()
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>POST /api/orders/{orderId}/cancel — operator: release held funds before fulfilment.</summary>
public class CancelOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/cancel",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, OrderPaymentService service) => Results.Ok(await service.CancelAsync(orderId, default)))
            .Produces<OrderView>()
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>POST /api/orders/{orderId}/refunds — return after fulfilment, in full or in part.</summary>
public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundOrderRequest request, ClaimsPrincipal user, OrderPaymentService service, HttpContext http) =>
            {
                if (string.IsNullOrWhiteSpace(request.IdempotencyKey) && http.Request.Headers.TryGetValue("Idempotency-Key", out var header))
                    request.IdempotencyKey = header.ToString();
                var result = await service.RefundAsync(CallerIdentity.BuyerId(user), orderId, request, default);
                return Results.Ok(result);
            })
            .Produces<RefundResult>()
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>GET /api/reconciliation?from=&amp;to= — operator: PayPal's records vs eShop orders.</summary>
public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, ReconciliationService service, HttpContext http) =>
            {
                if (!TryParse(from, out var f) || !TryParse(to, out var t))
                    throw new PaymentException(400, "INVALID_RANGE", "'from' and 'to' are required ISO-8601 date-times, e.g. 2026-12-01T00:00:00Z.");
                return Results.Ok(await service.RunAsync(f, t, http.RequestAborted));
            })
            .Produces<ReconciliationReport>()
            .WithTags("PaymentEndpoints");
    }

    private static bool TryParse(string? s, out DateTimeOffset value)
        => DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out value);
}

/// <summary>POST/GET/DELETE /api/payment-methods — saved cards.</summary>
public class PaymentMethodEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SaveCardRequest request, ClaimsPrincipal user, SavedCardService service) =>
            {
                var card = await service.SaveAsync(CallerIdentity.BuyerId(user), request, default);
                return Results.Created($"api/payment-methods", card);
            })
            .Produces<SavedCardView>(StatusCodes.Status201Created)
            .WithTags("PaymentEndpoints");

        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, SavedCardService service, HttpContext http) =>
            {
                var cards = await service.ListAsync(CallerIdentity.BuyerId(user), http.RequestAborted);
                return Results.Ok(new { paymentMethods = cards });
            })
            .WithTags("PaymentEndpoints");

        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string paymentMethodId, ClaimsPrincipal user, SavedCardService service) =>
            {
                var removed = await service.DeleteAsync(CallerIdentity.BuyerId(user), paymentMethodId, default);
                return removed == null ? Results.NotFound(new { message = "Saved card not found." }) : Results.Ok(removed);
            })
            .WithTags("PaymentEndpoints");
    }
}
