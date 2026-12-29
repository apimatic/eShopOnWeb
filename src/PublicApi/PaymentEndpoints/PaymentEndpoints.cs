using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.PayPal;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

internal static class EndpointSupport
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    public static string UserId(ClaimsPrincipal user) =>
        user.Identity?.Name ?? throw new PaymentRuleException(HttpStatusCode.Unauthorized, "No caller identity.");

    /// <summary>One ladder, used by every payment endpoint: failure kind -> distinct, leak-free HTTP outcome.</summary>
    public static async Task<IResult> Guard(Func<Task<IResult>> action, ILogger logger)
    {
        try
        {
            return await action();
        }
        catch (PaymentRuleException ex)
        {
            return Results.Problem(detail: ex.Message, statusCode: (int)ex.Status);
        }
        catch (PayPalGatewayException ex)
        {
            var extensions = ex.DebugId is null ? null : new Dictionary<string, object?> { ["paypalDebugId"] = ex.DebugId };
            return Results.Problem(detail: ex.Message, statusCode: (int)ex.Status, extensions: extensions);
        }
        catch (OperationCanceledException)
        {
            return Results.Problem(detail: "The request took too long.", statusCode: StatusCodes.Status504GatewayTimeout);
        }
    }
}

// ----------------------------------------------------------------------------- orders

public record OrderLineRequest(int CatalogItemId, int Quantity);
public record CreateOrderRequestBody(List<OrderLineRequest>? Items);

public class CreatePaidOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = EndpointSupport.Scheme)] async
            (CreateOrderRequestBody body, ClaimsPrincipal user, PaymentService payments, ILogger<CreatePaidOrderEndpoint> logger, HttpContext http) =>
                await EndpointSupport.Guard(async () =>
                {
                    var lines = (body.Items ?? new()).Select(i => new OrderLineInput { CatalogItemId = i.CatalogItemId, Quantity = i.Quantity }).ToList();
                    var id = await payments.PlaceOrderAsync(EndpointSupport.UserId(user), lines, http.RequestAborted);
                    return Results.Created($"api/my-orders", new { orderId = id, status = "AwaitingPayment" });
                }, logger))
            .WithTags("PaymentEndpoints");
    }
}

public class CardRequestBody : CardInput { }
public record PayRequestBody(CardRequestBody? Card, int? PaymentMethodId);

public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/pay",
            [Authorize(AuthenticationSchemes = EndpointSupport.Scheme)] async
            (int orderId, PayRequestBody body, ClaimsPrincipal user, PaymentService payments, ILogger<PayOrderEndpoint> logger) =>
                await EndpointSupport.Guard(async () =>
                    Results.Ok(await payments.PayAsync(EndpointSupport.UserId(user), orderId, body.Card, body.PaymentMethodId)), logger))
            .WithTags("PaymentEndpoints");
    }
}

public class FulfilOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/fulfil",
            [Authorize(Roles = EndpointSupport.Admin, AuthenticationSchemes = EndpointSupport.Scheme)] async
            (int orderId, PaymentService payments, ILogger<FulfilOrderEndpoint> logger) =>
                await EndpointSupport.Guard(async () => Results.Ok(await payments.FulfilAsync(orderId)), logger))
            .WithTags("PaymentEndpoints");
    }
}

public class CancelOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/cancel",
            [Authorize(Roles = EndpointSupport.Admin, AuthenticationSchemes = EndpointSupport.Scheme)] async
            (int orderId, PaymentService payments, ILogger<CancelOrderEndpoint> logger) =>
                await EndpointSupport.Guard(async () => Results.Ok(await payments.CancelAsync(orderId)), logger))
            .WithTags("PaymentEndpoints");
    }
}

public record RefundRequestBody(string? IdempotencyKey, decimal? Amount);

public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/refunds",
            [Authorize(AuthenticationSchemes = EndpointSupport.Scheme)] async
            (int orderId, ClaimsPrincipal user, PaymentService payments, ILogger<RefundOrderEndpoint> logger,
                [FromHeader(Name = "Idempotency-Key")] string? headerKey, [FromBody] RefundRequestBody? body = null) =>
                await EndpointSupport.Guard(async () =>
                {
                    var key = body?.IdempotencyKey ?? headerKey ?? "";
                    var (refundId, payment) = await payments.RefundAsync(EndpointSupport.UserId(user), orderId, key, body?.Amount);
                    return Results.Ok(new { refundId, payment });
                }, logger))
            .WithTags("PaymentEndpoints");
    }
}

public class MyOrdersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = EndpointSupport.Scheme)] async
            (ClaimsPrincipal user, PaymentService payments, ILogger<MyOrdersEndpoint> logger, HttpContext http) =>
                await EndpointSupport.Guard(async () =>
                    Results.Ok(new { orders = await payments.MyOrdersAsync(EndpointSupport.UserId(user), http.RequestAborted) }), logger))
            .WithTags("PaymentEndpoints");
    }
}

public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = EndpointSupport.Admin, AuthenticationSchemes = EndpointSupport.Scheme)] async
            (string? from, string? to, ReconciliationService reconciliation, ILogger<ReconciliationEndpoint> logger) =>
                await EndpointSupport.Guard(async () =>
                {
                    if (!TryParse(from, out var f) || !TryParse(to, out var t))
                        throw new PaymentRuleException(HttpStatusCode.BadRequest, "'from' and 'to' must be ISO-8601 date-times.");
                    return Results.Ok(await reconciliation.RunAsync(f, t));
                }, logger))
            .WithTags("PaymentEndpoints");
    }

    private static bool TryParse(string? s, out DateTimeOffset value)
    {
        value = default;
        if (string.IsNullOrWhiteSpace(s)) return false;
        // a '+' offset in an unescaped query string arrives as a space
        s = s.Trim().Replace(' ', '+');
        return DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out value);
    }
}

// ----------------------------------------------------------------------------- saved cards

public record SavePaymentMethodBody(CardRequestBody? Card, string? RequestId);

public class SavePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = EndpointSupport.Scheme)] async
            (SavePaymentMethodBody body, ClaimsPrincipal user, PaymentMethodService methods, ILogger<SavePaymentMethodEndpoint> logger) =>
                await EndpointSupport.Guard(async () =>
                {
                    if (body.Card is null) throw new PaymentRuleException(HttpStatusCode.BadRequest, "card is required.");
                    var saved = await methods.SaveAsync(EndpointSupport.UserId(user), body.Card, body.RequestId);
                    return Results.Created($"api/payment-methods", new
                    {
                        paymentMethodId = saved.PaymentMethodId,
                        saved.Brand, saved.LastDigits, saved.Expiry, saved.Description
                    });
                }, logger))
            .WithTags("PaymentEndpoints");
    }
}

public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = EndpointSupport.Scheme)] async
            (ClaimsPrincipal user, PaymentMethodService methods, ILogger<ListPaymentMethodsEndpoint> logger, HttpContext http) =>
                await EndpointSupport.Guard(async () =>
                    Results.Ok(new { paymentMethods = await methods.ListAsync(EndpointSupport.UserId(user), http.RequestAborted) }), logger))
            .WithTags("PaymentEndpoints");
    }
}

public class DeletePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = EndpointSupport.Scheme)] async
            (int paymentMethodId, ClaimsPrincipal user, PaymentMethodService methods, ILogger<DeletePaymentMethodEndpoint> logger) =>
                await EndpointSupport.Guard(async () =>
                {
                    await methods.DeleteAsync(EndpointSupport.UserId(user), paymentMethodId);
                    return Results.Ok(new { status = "Deleted" });
                }, logger))
            .WithTags("PaymentEndpoints");
    }
}
