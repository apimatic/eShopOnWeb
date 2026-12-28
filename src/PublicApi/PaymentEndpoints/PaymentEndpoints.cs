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
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>Shared plumbing: caller identity from the JWT and one failure-to-HTTP mapping for every payment endpoint.</summary>
internal static class PaymentApi
{
    public const string Jwt = JwtBearerDefaults.AuthenticationScheme;
    public const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    public static string Buyer(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) ?? throw new PaymentProblem(401, "unauthenticated", "The token carries no user name.");

    public static async Task<IResult> Run(ILogger log, Func<Task<IResult>> action)
    {
        try { return await action(); }
        catch (PaymentProblem p)
        {
            return Results.Json(new { code = p.Code, message = p.Message }, statusCode: p.Status);
        }
        catch (PayPalCallException ex)
        {
            log.LogWarning("PayPal call failed: {Operation} {Status} {Issues} debug_id={DebugId}", ex.Operation, (int?)ex.StatusCode, string.Join(",", ex.Issues), ex.DebugId);
            var unknown = ex.OutcomeUnknown;
            return Results.Json(new
            {
                code = unknown ? "outcome_unknown" : "paypal_error",
                message = unknown ? "PayPal did not answer; the outcome is unknown. Repeat the request to settle it." : "PayPal rejected the request.",
                paypalIssues = ex.Issues,
                paypalDebugId = ex.DebugId
            }, statusCode: unknown ? 504 : 502);
        }
    }
}

public class CreateOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = PaymentApi.Jwt)] (PlaceOrderRequest request, ClaimsPrincipal user, CheckoutService orders, ILogger<CreateOrderEndpoint> log, CancellationToken ct) =>
                PaymentApi.Run(log, async () => Results.Ok(await orders.CreateOrderAsync(PaymentApi.Buyer(user), request, ct))))
            .Produces<OrderView>().WithTags("PaymentEndpoints");
    }
}

public class MyOrdersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = PaymentApi.Jwt)] (ClaimsPrincipal user, CheckoutService orders, ILogger<MyOrdersEndpoint> log, CancellationToken ct) =>
                PaymentApi.Run(log, async () => Results.Ok(new { orders = await orders.MyOrdersAsync(PaymentApi.Buyer(user), ct) })))
            .WithTags("PaymentEndpoints");
    }
}

public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = PaymentApi.Jwt)] (int orderId, PayRequest request, ClaimsPrincipal user, OrderPaymentService payments, ILogger<PayOrderEndpoint> log) =>
                PaymentApi.Run(log, async () => Results.Ok(await payments.PayAsync(PaymentApi.Buyer(user), orderId, request))))
            .Produces<OrderView>().WithTags("PaymentEndpoints");
    }
}

public class FulfilOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/fulfil",
            [Authorize(Roles = PaymentApi.Admin, AuthenticationSchemes = PaymentApi.Jwt)] (int orderId, OrderPaymentService payments, ILogger<FulfilOrderEndpoint> log) =>
                PaymentApi.Run(log, async () => Results.Ok(await payments.FulfilAsync(orderId))))
            .Produces<OrderView>().WithTags("PaymentEndpoints");
    }
}

public class CancelOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/cancel",
            [Authorize(Roles = PaymentApi.Admin, AuthenticationSchemes = PaymentApi.Jwt)] (int orderId, OrderPaymentService payments, ILogger<CancelOrderEndpoint> log) =>
                PaymentApi.Run(log, async () => Results.Ok(await payments.CancelAsync(orderId))))
            .Produces<OrderView>().WithTags("PaymentEndpoints");
    }
}

public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = PaymentApi.Jwt)] (int orderId, RefundRequestBody request, ClaimsPrincipal user,
                [FromHeader(Name = "Idempotency-Key")] string? headerKey, OrderPaymentService payments, ILogger<RefundOrderEndpoint> log) =>
                PaymentApi.Run(log, async () =>
                    Results.Ok(await payments.RefundAsync(PaymentApi.Buyer(user), orderId, request with { IdempotencyKey = request.IdempotencyKey ?? headerKey }))))
            .Produces<RefundResult>().WithTags("PaymentEndpoints");
    }
}

public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = PaymentApi.Admin, AuthenticationSchemes = PaymentApi.Jwt)] (string? from, string? to, ReconciliationService reconciliation, ILogger<ReconciliationEndpoint> log, CancellationToken ct) =>
                PaymentApi.Run(log, async () =>
                {
                    if (!TryParse(from, out var f) || !TryParse(to, out var t))
                        throw PaymentProblem.Invalid("'from' and 'to' are required ISO-8601 date-times.");
                    using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    budget.CancelAfter(TimeSpan.FromMinutes(5));
                    return Results.Ok(await reconciliation.RunAsync(f, t, budget.Token));
                }))
            .Produces<ReconciliationReport>().WithTags("PaymentEndpoints");
    }

    private static bool TryParse(string? s, out DateTimeOffset value) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out value);
}

public class SavePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = PaymentApi.Jwt)] (CardInput card, ClaimsPrincipal user, [FromHeader(Name = "Idempotency-Key")] string? key,
                PaymentMethodService methods, ILogger<SavePaymentMethodEndpoint> log) =>
                PaymentApi.Run(log, async () => Results.Ok(await methods.SaveAsync(PaymentApi.Buyer(user), card, key))))
            .Produces<SavedCardView>().WithTags("PaymentEndpoints");
    }
}

public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = PaymentApi.Jwt)] (ClaimsPrincipal user, PaymentMethodService methods, ILogger<ListPaymentMethodsEndpoint> log, CancellationToken ct) =>
                PaymentApi.Run(log, async () => Results.Ok(new { paymentMethods = await methods.ListAsync(PaymentApi.Buyer(user), ct) })))
            .WithTags("PaymentEndpoints");
    }
}

public class DeletePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = PaymentApi.Jwt)] (string paymentMethodId, ClaimsPrincipal user, PaymentMethodService methods, ILogger<DeletePaymentMethodEndpoint> log) =>
                PaymentApi.Run(log, async () =>
                {
                    await methods.DeleteAsync(PaymentApi.Buyer(user), paymentMethodId);
                    return Results.NoContent();
                }))
            .WithTags("PaymentEndpoints");
    }
}
