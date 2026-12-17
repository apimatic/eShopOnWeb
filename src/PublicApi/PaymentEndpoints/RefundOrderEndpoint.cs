using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class RefundOrderEndpoint : IEndpoint<IResult, RefundOrderRequest, IPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundOrderRequest request, HttpContext httpContext, ClaimsPrincipal user, IPaymentService paymentService) =>
            {
                request.OrderId = orderId;
                request.BuyerId = CallerIdentity.GetBuyerId(user);
                request.HeaderIdempotencyKey = FirstHeader(httpContext,
                    "Idempotency-Key",
                    "X-Idempotency-Key",
                    "IdempotencyKey",
                    "X-Request-Id",
                    "PayPal-Request-Id");
                return await HandleAsync(request, paymentService);
            })
            .Produces<RefundResponse>(201)
            .Produces<RefundResponse>(200)
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(RefundOrderRequest request, IPaymentService paymentService)
    {
        var amount = request.ResolveAmount();
        var idempotencyKey = request.ResolveIdempotencyKey();
        var result = await paymentService.RefundOrderAsync(request.BuyerId, request.OrderId, amount, idempotencyKey);
        var response = PaymentResponseMapper.ToResponse(result);
        return result.AlreadyExisted
            ? Results.Ok(response)
            : Results.Created($"api/orders/{request.OrderId}/refunds/{result.Refund.Id}", response);
    }

    private static string? FirstHeader(HttpContext context, params string[] names)
    {
        foreach (var name in names)
        {
            if (context.Request.Headers.TryGetValue(name, out var value))
            {
                var headerValue = value.ToString();
                if (!string.IsNullOrWhiteSpace(headerValue))
                {
                    return headerValue.Trim();
                }
            }
        }

        return null;
    }
}
