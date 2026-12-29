using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.OrderEndpoints;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodEndpoints;

public record SaveCardRequest(CardInput? Card, string? IdempotencyKey);

/// <summary>Saves (vaults) a card for the signed-in shopper.</summary>
public class SavePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = EndpointUser.Shopper)] async (SaveCardRequest request, ClaimsPrincipal user, SavedCardService cards, CancellationToken ct) =>
            {
                var saved = await cards.SaveAsync(EndpointUser.Id(user), request.Card, request.IdempotencyKey, ct);
                return Results.Created($"api/payment-methods", saved);
            })
            .Produces<SavedCardView>(StatusCodes.Status201Created)
            .WithTags("PaymentMethodEndpoints");
    }
}

/// <summary>Lists the caller's saved cards.</summary>
public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = EndpointUser.Shopper)] async (ClaimsPrincipal user, SavedCardService cards, CancellationToken ct) =>
                Results.Ok(await cards.ListAsync(EndpointUser.Id(user), ct)))
            .Produces<IReadOnlyList<SavedCardView>>()
            .WithTags("PaymentMethodEndpoints");
    }
}

/// <summary>Removes one of the caller's saved cards.</summary>
public class DeletePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = EndpointUser.Shopper)] async (string paymentMethodId, ClaimsPrincipal user, SavedCardService cards, CancellationToken ct) =>
            {
                await cards.DeleteAsync(EndpointUser.Id(user), paymentMethodId, ct);
                return Results.NoContent();
            })
            .WithTags("PaymentMethodEndpoints");
    }
}
