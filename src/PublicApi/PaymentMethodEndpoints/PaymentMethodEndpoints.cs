using System;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.OrderEndpoints;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodEndpoints;

/// <summary>POST /api/payment-methods: vaults a card at PayPal; only PayPal's token and display data are kept.</summary>
public class SavePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/payment-methods", [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (
            CardRequestDto card, ClaimsPrincipal user, PaymentService svc, ILogger<SavePaymentMethodEndpoint> log,
            HttpRequest http) =>
            await PaymentEndpointSupport.Run(async () =>
            {
                var m = await svc.SaveCardAsync(user.Identity!.Name!, card, http.Headers["Idempotency-Key"].ToString());
                return Results.Created($"api/payment-methods", new
                {
                    paymentMethodId = m.PaymentMethodId, brand = m.Brand, last4 = m.Last4, expiry = m.Expiry, createdAt = m.CreatedAt
                });
            }, log)).WithTags("PaymentMethodEndpoints");
}

/// <summary>GET /api/payment-methods</summary>
public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/payment-methods", [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (
            ClaimsPrincipal user, PaymentService svc, ILogger<ListPaymentMethodsEndpoint> log) =>
            await PaymentEndpointSupport.Run(async () =>
                Results.Ok(new { paymentMethods = await svc.ListCardsAsync(user.Identity!.Name!) }), log)).WithTags("PaymentMethodEndpoints");
}

/// <summary>DELETE /api/payment-methods/{paymentMethodId}</summary>
public class DeletePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapDelete("api/payment-methods/{paymentMethodId:guid}", [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (
            Guid paymentMethodId, ClaimsPrincipal user, PaymentService svc, ILogger<DeletePaymentMethodEndpoint> log) =>
            await PaymentEndpointSupport.Run(async () =>
            {
                await svc.DeleteCardAsync(user.Identity!.Name!, paymentMethodId);
                return Results.Ok(new { paymentMethodId, deleted = true });
            }, log)).WithTags("PaymentMethodEndpoints");
}
