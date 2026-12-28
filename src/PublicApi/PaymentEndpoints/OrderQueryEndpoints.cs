using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public record RefundOrderRequest(decimal? Amount, string? IdempotencyKey);

/// <summary>Refunds a fulfilled order in full (no amount) or in part. Repeating an idempotencyKey returns the original refund.</summary>
public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundOrderRequest request, ClaimsPrincipal user, IPaymentService payments, HttpRequest http, CancellationToken ct) =>
            {
                var key = request.IdempotencyKey ?? http.Headers["Idempotency-Key"].ToString();
                var refund = await payments.RefundAsync(user.BuyerId(), orderId, request.Amount, key, ct);
                return Results.Created($"api/orders/{orderId}/refunds/{refund.RefundId}", Shape.Refund(refund));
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
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, IPaymentService payments, CancellationToken ct) =>
            {
                var orders = await payments.GetMyOrdersAsync(user.BuyerId(), ct);
                return Results.Ok(orders.Select(Shape.Order));
            })
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>Operator: PayPal's transaction records for a range, lined up against eShop orders.</summary>
public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, IPaymentService payments, CancellationToken ct) =>
            {
                const System.Globalization.DateTimeStyles styles = System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal;
                if (!DateTimeOffset.TryParse(from, System.Globalization.CultureInfo.InvariantCulture, styles, out var f) ||
                    !DateTimeOffset.TryParse(to, System.Globalization.CultureInfo.InvariantCulture, styles, out var t))
                    throw Microsoft.eShopWeb.ApplicationCore.Exceptions.PaymentException.Invalid("'from' and 'to' are required ISO-8601 date-times.");
                return Results.Ok(await payments.ReconcileAsync(f, t, ct));
            })
            .WithTags("PaymentEndpoints");
    }
}
