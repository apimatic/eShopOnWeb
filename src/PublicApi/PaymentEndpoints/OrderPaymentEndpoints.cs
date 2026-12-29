using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;
using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class CardDetailsDto
{
    public string? Number { get; set; }
    public string? Expiry { get; set; }          // YYYY-MM
    public string? SecurityCode { get; set; }
    public string? Name { get; set; }
    public BillingAddressDto? BillingAddress { get; set; }

    public CardInput ToInput() => CardValidator.Normalise(Number, Expiry, SecurityCode, Name, BillingAddress?.AddressLine1, BillingAddress?.City,
        BillingAddress?.State, BillingAddress?.PostalCode, BillingAddress?.CountryCode);
}
public class BillingAddressDto { public string? AddressLine1 { get; set; } public string? City { get; set; } public string? State { get; set; } public string? PostalCode { get; set; } public string? CountryCode { get; set; } }

public class PayOrderRequest
{
    public CardDetailsDto? Card { get; set; }
    public string? PaymentMethodId { get; set; }
}

/// <summary>Authorizes (holds) the order total on a card or a saved card. Takes no money.</summary>
public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (int orderId, PayOrderRequest request, ClaimsPrincipal user, HttpContext http, OrderPaymentService payments) =>
                PaymentApi.RunAsync(http, true, async ct =>
                {
                    var buyer = PaymentApi.BuyerId(user);
                    var p = await payments.PayAsync(buyer, orderId, new PayRequestInput(request.Card?.ToInput(), request.PaymentMethodId), ct);
                    var (order, payment) = await payments.GetAsync(buyer, orderId, ct);
                    return Results.Ok(PaymentApi.ToDto(order, payment));
                }))
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>Operator: marks the order fulfilled, which captures the held funds.</summary>
public class FulfilOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/fulfil",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (int orderId, HttpContext http, OrderPaymentService payments) =>
                PaymentApi.RunAsync(http, true, async ct =>
                {
                    var p = await payments.FulfilAsync(orderId, ct);
                    return Results.Ok(new { orderId, status = "Fulfilled", payment = PaymentApi.PaymentDto(p) });
                }))
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>Operator: cancels an unfulfilled order, releasing the held funds.</summary>
public class CancelOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/cancel",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (int orderId, HttpContext http, OrderPaymentService payments) =>
                PaymentApi.RunAsync(http, true, async ct =>
                {
                    var p = await payments.CancelAsync(orderId, ct);
                    return Results.Ok(new { orderId, status = "Cancelled", payment = p == null ? null : PaymentApi.PaymentDto(p) });
                }))
            .WithTags("PaymentEndpoints");
    }
}

public class RefundRequestDto
{
    /// <summary>Omit for a full refund of what remains.</summary>
    public decimal? Amount { get; set; }
    public string? IdempotencyKey { get; set; }
}

/// <summary>Refunds a fulfilled order's captured payment, in full or in part; the key makes a repeat harmless.</summary>
public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (int orderId, RefundRequestDto request, ClaimsPrincipal user, HttpContext http, OrderPaymentService payments) =>
                PaymentApi.RunAsync(http, true, async ct =>
                {
                    // The key may travel in the body or in an Idempotency-Key header.
                    var key = request.IdempotencyKey ?? http.Request.Headers["Idempotency-Key"].ToString();
                    var refund = await payments.RefundAsync(PaymentApi.BuyerId(user), orderId, request.Amount, key, ct);
                    var (order, payment) = await payments.GetAsync(PaymentApi.BuyerId(user), orderId, ct);
                    return Results.Ok(new
                    {
                        refundId = refund.PayPalRefundId,
                        status = refund.Status,
                        amount = refund.Amount,
                        currency = refund.Currency,
                        orderId,
                        orderStatus = order.Status.ToString(),
                        refundedAmount = payment!.RefundedAmount,
                    });
                }))
            .WithTags("PaymentEndpoints");
    }
}
