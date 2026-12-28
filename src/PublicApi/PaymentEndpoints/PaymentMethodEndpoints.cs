using System;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;
using static Microsoft.eShopWeb.PublicApi.PaymentEndpoints.EndpointHelpers;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>A shopper's saved cards. Every call acts only on the caller's own cards.</summary>
public class PaymentMethodEndpoints : IEndpoint
{
    private const string Jwt = JwtBearerDefaults.AuthenticationScheme;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods", [Authorize(AuthenticationSchemes = Jwt)] async (SaveCardInput input, HttpRequest request, ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
        {
            try
            {
                var saved = await svc.SaveCardAsync(UserName(user), input, request.Headers["Idempotency-Key"].ToString(), ct);
                return Results.Created($"api/payment-methods", saved);
            }
            catch (PaymentException ex) { return Problem(ex); }
        }).WithTags("PaymentMethodEndpoints");

        app.MapGet("api/payment-methods", [Authorize(AuthenticationSchemes = Jwt)] async (ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
        {
            try { return Results.Ok(await svc.ListCardsAsync(UserName(user), ct)); }
            catch (PaymentException ex) { return Problem(ex); }
        }).WithTags("PaymentMethodEndpoints");

        app.MapDelete("api/payment-methods/{paymentMethodId:guid}", [Authorize(AuthenticationSchemes = Jwt)] async (Guid paymentMethodId, ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
        {
            try
            {
                await svc.DeleteCardAsync(UserName(user), paymentMethodId, ct);
                return Results.NoContent();
            }
            catch (PaymentException ex) { return Problem(ex); }
        }).WithTags("PaymentMethodEndpoints");
    }
}
