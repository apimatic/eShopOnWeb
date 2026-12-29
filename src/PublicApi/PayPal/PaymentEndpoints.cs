using System;
using System.Globalization;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

internal static class PaymentApi
{
    public const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    public static string Caller(ClaimsPrincipal user)
        => user.Identity?.Name ?? throw new PaymentException(401, "unauthenticated", "No caller identity in the token.");

    /// <summary>The single place where a translated failure becomes an HTTP answer. Messages never carry card data.</summary>
    public static async Task<IResult> Run(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (PaymentException ex)
        {
            return Results.Json(new { error = ex.Code, message = ex.Message, debugId = ex.DebugId, outcomeUnknown = ex.OutcomeUnknown ? true : (bool?)null },
                statusCode: ex.StatusCode);
        }
    }
}

public class PlaceOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (PlaceOrderRequest request, ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
                PaymentApi.Run(async () =>
                {
                    var order = await svc.PlaceOrderAsync(PaymentApi.Caller(user), request, ct);
                    return Results.Created($"api/my-orders", order);
                }))
            .Produces<OrderView>(StatusCodes.Status201Created)
            .WithTags("PaymentEndpoints");
}

public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (int orderId, PayRequest request, ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
                PaymentApi.Run(async () => Results.Ok(await svc.PayAsync(PaymentApi.Caller(user), orderId, request, ct))))
            .Produces<OrderView>()
            .WithTags("PaymentEndpoints");
}

public class FulfilOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId:int}/fulfil",
            [Authorize(Roles = PaymentApi.Admin, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (int orderId, PaymentService svc, CancellationToken ct) =>
                PaymentApi.Run(async () => Results.Ok(await svc.FulfilAsync(orderId, ct))))
            .Produces<OrderView>()
            .WithTags("PaymentEndpoints");
}

public class CancelOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId:int}/cancel",
            [Authorize(Roles = PaymentApi.Admin, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (int orderId, PaymentService svc, CancellationToken ct) =>
                PaymentApi.Run(async () => Results.Ok(await svc.CancelAsync(orderId, ct))))
            .Produces<OrderView>()
            .WithTags("PaymentEndpoints");
}

public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (int orderId, RefundOrderRequest request, ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
                PaymentApi.Run(async () =>
                {
                    var (refund, order, replayed) = await svc.RefundAsync(PaymentApi.Caller(user), orderId, request, ct);
                    return Results.Ok(new
                    {
                        refundId = refund.RefundId,
                        orderId = refund.OrderId,
                        status = refund.Status,
                        amount = refund.Amount,
                        currency = refund.Currency,
                        idempotencyKey = refund.IdempotencyKey,
                        replayed,
                        order,
                    });
                }))
            .WithTags("PaymentEndpoints");
}

public class MyOrdersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
                PaymentApi.Run(async () => Results.Ok(await svc.MyOrdersAsync(PaymentApi.Caller(user), ct))))
            .WithTags("PaymentEndpoints");
}

public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/reconciliation",
            [Authorize(Roles = PaymentApi.Admin, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (string? from, string? to, PaymentService svc, CancellationToken ct) =>
                PaymentApi.Run(async () =>
                {
                    if (!TryParse(from, out var f) || !TryParse(to, out var t))
                        throw PaymentException.Invalid("'from' and 'to' are required ISO-8601 date-times.");
                    return Results.Ok(await svc.ReconcileAsync(f, t, ct));
                }))
            .Produces<ReconciliationReport>()
            .WithTags("PaymentEndpoints");

    private static bool TryParse(string? s, out DateTimeOffset value)
        => DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out value);
}

public class SavePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (SavePaymentMethodRequest request, ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
                PaymentApi.Run(async () => Results.Created("api/payment-methods", await svc.SaveCardAsync(PaymentApi.Caller(user), request, ct))))
            .Produces<PaymentMethodView>(StatusCodes.Status201Created)
            .WithTags("PaymentEndpoints");
}

public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
                PaymentApi.Run(async () => Results.Ok(await svc.ListCardsAsync(PaymentApi.Caller(user), ct))))
            .WithTags("PaymentEndpoints");
}

public class DeletePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (string paymentMethodId, ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
                PaymentApi.Run(async () =>
                {
                    await svc.DeleteCardAsync(PaymentApi.Caller(user), paymentMethodId, ct);
                    return Results.NoContent();
                }))
            .WithTags("PaymentEndpoints");
}
