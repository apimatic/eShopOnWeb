using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PayOrderRequest request, HttpContext httpContext, IOrderPaymentService paymentService, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(orderId, request, httpContext, paymentService, cancellationToken);
            })
            .Produces<PayOrderResponse>()
            .WithTags("OrderPaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(
        int orderId,
        PayOrderRequest request,
        HttpContext httpContext,
        IOrderPaymentService paymentService,
        CancellationToken cancellationToken)
    {
        var username = PaymentEndpointHelpers.GetUsername(httpContext);
        var savedPaymentMethodId = request.PaymentMethodId ?? request.SavedPaymentMethodId ?? request.SavedCardId;

        CardDetailsInput? card;
        if (request.Card is not null)
        {
            card = PaymentEndpointHelpers.BuildCard(
                request.Card.Number ?? request.Card.CardNumber,
                request.Card.Expiry ?? request.Card.ExpiryDate,
                request.Card.Cvv ?? request.Card.Cvc ?? request.Card.SecurityCode,
                request.Card.Name ?? request.Card.CardholderName,
                request.Card.Brand,
                request.Card.BillingAddress);
        }
        else
        {
            card = PaymentEndpointHelpers.BuildCard(
                request.Number ?? request.CardNumber,
                request.Expiry ?? request.ExpiryDate,
                request.Cvv ?? request.Cvc ?? request.SecurityCode,
                request.Name ?? request.CardholderName,
                request.Brand,
                request.BillingAddress);
        }

        var order = await paymentService.PayOrderAsync(
            username,
            orderId,
            new PayOrderInput(card, savedPaymentMethodId),
            cancellationToken);

        var response = new PayOrderResponse
        {
            OrderId = order.Id,
            Status = order.PaymentStatus.ToString(),
            PaymentStatus = order.PaymentStatus.ToString(),
            Total = order.Total(),
            Currency = order.Currency ?? string.Empty,
            PayPalOrderId = order.PayPalOrderId,
            AuthorizationId = order.PayPalAuthorizationId,
            AuthorizationStatus = order.AuthorizationStatus,
            AuthorizationExpiresAt = order.AuthorizationExpiresAt,
            PaymentMethod = order.PaymentMethodDescription
        };
        return Results.Ok(response);
    }
}

public class PayOrderRequest : BaseRequest
{
    public PayCardRequest? Card { get; set; }
    public int? PaymentMethodId { get; set; }
    public int? SavedPaymentMethodId { get; set; }
    public int? SavedCardId { get; set; }

    public string? CardNumber { get; set; }
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public string? ExpiryDate { get; set; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public string? SecurityCode { get; set; }
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public string? Brand { get; set; }
    public BillingAddressRequest? BillingAddress { get; set; }
}

public class PayCardRequest
{
    public string? CardNumber { get; set; }
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public string? ExpiryDate { get; set; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public string? SecurityCode { get; set; }
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public string? Brand { get; set; }
    public BillingAddressRequest? BillingAddress { get; set; }
}

public class PayOrderResponse : BaseResponse
{
    public int OrderId { get; set; }
    public string Status { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public string? PaymentMethod { get; set; }
}
