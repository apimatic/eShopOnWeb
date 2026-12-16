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
using Microsoft.eShopWeb.PublicApi.Errors;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.eShopWeb.PublicApi.Reconciliation;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class PaymentEndpoints
{
    public static IEndpointRouteBuilder MapPaymentEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateOrderRequest request, HttpContext http, IPaymentService service, CancellationToken ct) =>
            {
                var buyerId = GetBuyerId(http);
                var response = await service.CreateOrderAsync(buyerId, request, ct);
                return Results.Created($"api/orders/{response.OrderId}", response);
            })
            .Produces<CreateOrderResponse>()
            .WithTags("OrdersEndpoints");

        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PayOrderRequest request, HttpContext http, IPaymentService service, CancellationToken ct) =>
            {
                var buyerId = GetBuyerId(http);
                var response = await service.PayOrderAsync(buyerId, orderId, request, ct);
                return Results.Ok(response);
            })
            .Produces<PaymentResultResponse>()
            .WithTags("OrdersEndpoints");

        app.MapPost("api/orders/{orderId:int}/fulfil",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, IPaymentService service, CancellationToken ct) =>
            {
                var response = await service.FulfilOrderAsync(orderId, ct);
                return Results.Ok(response);
            })
            .Produces<PaymentResultResponse>()
            .WithTags("OrdersEndpoints");

        app.MapPost("api/orders/{orderId:int}/cancel",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, IPaymentService service, CancellationToken ct) =>
            {
                var response = await service.CancelOrderAsync(orderId, ct);
                return Results.Ok(response);
            })
            .Produces<PaymentResultResponse>()
            .WithTags("OrdersEndpoints");

        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundOrderRequest request, HttpContext http, IPaymentService service, CancellationToken ct) =>
            {
                var buyerId = http.User.IsInRole(BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS)
                    ? null
                    : GetBuyerId(http);
                var idempotencyKey = http.Request.Headers["Idempotency-Key"].ToString();
                var response = await service.RefundOrderAsync(buyerId, orderId, request, idempotencyKey, ct);
                return Results.Ok(response);
            })
            .Produces<RefundResponse>()
            .WithTags("OrdersEndpoints");

        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext http, IPaymentService service, CancellationToken ct) =>
            {
                var buyerId = GetBuyerId(http);
                var response = await service.GetMyOrdersAsync(buyerId, ct);
                return Results.Ok(response);
            })
            .Produces<System.Collections.Generic.List<MyOrderResponse>>()
            .WithTags("OrdersEndpoints");

        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SavePaymentMethodRequest request, HttpContext http, ISavedCardService service, CancellationToken ct) =>
            {
                var buyerId = GetBuyerId(http);
                var response = await service.SaveAsync(buyerId, request, ct);
                return Results.Created($"api/payment-methods/{response.PaymentMethodId}", response);
            })
            .Produces<PaymentMethodResponse>()
            .WithTags("PaymentMethodsEndpoints");

        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext http, ISavedCardService service, CancellationToken ct) =>
            {
                var buyerId = GetBuyerId(http);
                var response = await service.ListAsync(buyerId, ct);
                return Results.Ok(response);
            })
            .Produces<System.Collections.Generic.List<PaymentMethodResponse>>()
            .WithTags("PaymentMethodsEndpoints");

        app.MapDelete("api/payment-methods/{paymentMethodId:int}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int paymentMethodId, HttpContext http, ISavedCardService service, CancellationToken ct) =>
            {
                var buyerId = GetBuyerId(http);
                await service.DeleteAsync(buyerId, paymentMethodId, ct);
                return Results.Ok(new { paymentMethodId, deleted = true });
            })
            .WithTags("PaymentMethodsEndpoints");

        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, IReconciliationService service, CancellationToken ct) =>
            {
                var fromDate = ParseDate(from, "from");
                var toDate = ParseDate(to, "to");
                var response = await service.GetReportAsync(fromDate, toDate, ct);
                return Results.Ok(response);
            })
            .Produces<ReconciliationResponse>()
            .WithTags("ReconciliationEndpoints");

        return app;
    }

    private static string GetBuyerId(HttpContext http)
    {
        var user = http.User;
        var buyerId = user.Identity?.Name
            ?? user.FindFirst(ClaimTypes.Name)?.Value
            ?? user.FindFirst("name")?.Value
            ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value
            ?? user.FindFirst("sub")?.Value;
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new AppValidationException("The access token does not contain a shopper identity.");
        }
        return buyerId;
    }

    private static DateTimeOffset ParseDate(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value)
            || !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
        {
            throw new AppValidationException($"Query parameter '{name}' must be an ISO-8601 date-time.");
        }
        return parsed;
    }
}
