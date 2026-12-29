using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>Saved cards: save, list and delete, always scoped to the caller.</summary>
public class PaymentMethodEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = ApiResults.Scheme)] (CardInput card, ClaimsPrincipal user, SavedCardService svc) =>
                ApiResults.Run(async () =>
                {
                    var m = await svc.SaveAsync(ApiResults.Caller(user), card);
                    return Results.Json(new { paymentMethodId = m.PaymentMethodId, paymentMethod = m }, statusCode: 201);
                }))
            .WithTags("PaymentEndpoints");

        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = ApiResults.Scheme)] (ClaimsPrincipal user, SavedCardService svc) =>
                ApiResults.Run(async () => Results.Ok(new { paymentMethods = await svc.ListAsync(ApiResults.Caller(user)) })))
            .WithTags("PaymentEndpoints");

        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = ApiResults.Scheme)] (int paymentMethodId, ClaimsPrincipal user, SavedCardService svc) =>
                ApiResults.Run(async () =>
                {
                    await svc.DeleteAsync(ApiResults.Caller(user), paymentMethodId);
                    return Results.NoContent();
                }))
            .WithTags("PaymentEndpoints");
    }
}
