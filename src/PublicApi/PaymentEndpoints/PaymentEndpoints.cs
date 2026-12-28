using System;
using System.Globalization;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>Shared plumbing: caller identity from the JWT and one failure-to-HTTP mapping for every payment endpoint.</summary>
internal static class PaymentHttp
{
    public const string JwtScheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    public static string Caller(ClaimsPrincipal user) =>
        user.Identity?.Name ?? throw new PaymentException(PaymentFailureKind.Invalid, "The token carries no user name.");

    public static async Task<IResult> Execute(Func<Task<IResult>> action, ILogger logger)
    {
        try
        {
            return await action();
        }
        catch (PaymentException ex)
        {
            var (status, code) = ex.Kind switch
            {
                PaymentFailureKind.Invalid => (StatusCodes.Status400BadRequest, "invalid_request"),
                PaymentFailureKind.NotFound => (StatusCodes.Status404NotFound, "not_found"),
                PaymentFailureKind.Conflict => (StatusCodes.Status409Conflict, "conflict"),
                PaymentFailureKind.Rejected => (StatusCodes.Status422UnprocessableEntity, "payment_rejected"),
                PaymentFailureKind.PayerActionRequired => (StatusCodes.Status422UnprocessableEntity, "payer_action_required"),
                PaymentFailureKind.UnknownOutcome => (StatusCodes.Status502BadGateway, "outcome_unknown"),
                _ => (StatusCodes.Status502BadGateway, "provider_unavailable")
            };
            if (status >= 500) logger.LogError(ex, "Payment request failed ({Code}, PayPal debug id {DebugId})", code, ex.DebugId);
            return Results.Json(new { error = code, message = ex.Message, payPalDebugId = ex.DebugId, payPalIssues = ex.Issues }, statusCode: status);
        }
    }

    public static bool TryParseTime(string? value, out DateTimeOffset result) =>
        DateTimeOffset.TryParse(value?.Replace(' ', '+'), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.RoundtripKind, out result);
}

public class CreateOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
                [Authorize(AuthenticationSchemes = PaymentHttp.JwtScheme)] (CreateOrderPayload request, ClaimsPrincipal user,
                    PaymentService payments, ILogger<CreateOrderEndpoint> logger) =>
                    PaymentHttp.Execute(async () =>
                    {
                        var order = await payments.CreateOrder(PaymentHttp.Caller(user), request);
                        return Results.Created($"api/my-orders", new { orderId = order.OrderId, order });
                    }, logger))
            .Produces(StatusCodes.Status201Created)
            .WithTags("PaymentEndpoints");
    }
}

public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
                [Authorize(AuthenticationSchemes = PaymentHttp.JwtScheme)] (int orderId, PayPayload request, ClaimsPrincipal user,
                    PaymentService payments, ILogger<PayOrderEndpoint> logger) =>
                    PaymentHttp.Execute(async () => Results.Ok(await payments.Pay(PaymentHttp.Caller(user), orderId, request)), logger))
            .WithTags("PaymentEndpoints");
    }
}

public class FulfilOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/fulfil",
                [Authorize(Roles = PaymentHttp.Admins, AuthenticationSchemes = PaymentHttp.JwtScheme)] (int orderId,
                    PaymentService payments, ILogger<FulfilOrderEndpoint> logger) =>
                    PaymentHttp.Execute(async () => Results.Ok(await payments.Fulfil(orderId)), logger))
            .WithTags("PaymentEndpoints");
    }
}

public class CancelOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/cancel",
                [Authorize(Roles = PaymentHttp.Admins, AuthenticationSchemes = PaymentHttp.JwtScheme)] (int orderId,
                    PaymentService payments, ILogger<CancelOrderEndpoint> logger) =>
                    PaymentHttp.Execute(async () => Results.Ok(await payments.Cancel(orderId)), logger))
            .WithTags("PaymentEndpoints");
    }
}

public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
                [Authorize(AuthenticationSchemes = PaymentHttp.JwtScheme)] (int orderId, RefundPayload request, ClaimsPrincipal user,
                    PaymentService payments, ILogger<RefundOrderEndpoint> logger) =>
                    PaymentHttp.Execute(async () => Results.Ok(await payments.Refund(PaymentHttp.Caller(user), orderId, request)), logger))
            .WithTags("PaymentEndpoints");
    }
}

public class MyOrdersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
                [Authorize(AuthenticationSchemes = PaymentHttp.JwtScheme)] (ClaimsPrincipal user,
                    PaymentService payments, ILogger<MyOrdersEndpoint> logger) =>
                    PaymentHttp.Execute(async () => Results.Ok(new { orders = await payments.MyOrders(PaymentHttp.Caller(user)) }), logger))
            .WithTags("PaymentEndpoints");
    }
}

public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
                [Authorize(Roles = PaymentHttp.Admins, AuthenticationSchemes = PaymentHttp.JwtScheme)] (string? from, string? to,
                    PaymentService payments, ILogger<ReconciliationEndpoint> logger) =>
                    PaymentHttp.Execute(async () =>
                    {
                        if (!PaymentHttp.TryParseTime(from, out var f) || !PaymentHttp.TryParseTime(to, out var t))
                            throw new PaymentException(PaymentFailureKind.Invalid, "'from' and 'to' are required ISO-8601 date-times, e.g. 2026-12-01T00:00:00Z.");
                        return Results.Ok(await payments.Reconcile(f, t));
                    }, logger))
            .WithTags("PaymentEndpoints");
    }
}

public class SavePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
                [Authorize(AuthenticationSchemes = PaymentHttp.JwtScheme)] (CardPayload request, ClaimsPrincipal user,
                    PaymentService payments, ILogger<SavePaymentMethodEndpoint> logger) =>
                    PaymentHttp.Execute(async () =>
                    {
                        var saved = await payments.SaveCard(PaymentHttp.Caller(user), request);
                        return Results.Created($"api/payment-methods", saved);
                    }, logger))
            .WithTags("PaymentEndpoints");
    }
}

public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
                [Authorize(AuthenticationSchemes = PaymentHttp.JwtScheme)] (ClaimsPrincipal user,
                    PaymentService payments, ILogger<ListPaymentMethodsEndpoint> logger) =>
                    PaymentHttp.Execute(async () => Results.Ok(new { paymentMethods = await payments.ListCards(PaymentHttp.Caller(user)) }), logger))
            .WithTags("PaymentEndpoints");
    }
}

public class DeletePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId:guid}",
                [Authorize(AuthenticationSchemes = PaymentHttp.JwtScheme)] (Guid paymentMethodId, ClaimsPrincipal user,
                    PaymentService payments, ILogger<DeletePaymentMethodEndpoint> logger) =>
                    PaymentHttp.Execute(async () =>
                    {
                        await payments.DeleteCard(PaymentHttp.Caller(user), paymentMethodId);
                        return Results.NoContent();
                    }, logger))
            .WithTags("PaymentEndpoints");
    }
}
