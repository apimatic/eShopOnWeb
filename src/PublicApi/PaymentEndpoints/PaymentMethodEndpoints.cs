using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>Saves a card for the signed-in shopper. The response describes it safely (brand, last digits, expiry).</summary>
public class SavePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = EndpointAuth.Scheme)] async
            (ClaimsPrincipal user, CardPayload card, PaymentMethodService methods) =>
            {
                var shopper = EndpointAuth.Shopper(user);
                if (shopper is null) return Results.Unauthorized();
                var saved = await methods.SaveAsync(shopper, card);
                return Results.Created($"api/payment-methods/{saved.PaymentMethodId}", saved);
            })
            .Produces<SavedCardView>(StatusCodes.Status201Created)
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>Lists the caller's saved cards.</summary>
public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = EndpointAuth.Scheme)] async
            (ClaimsPrincipal user, PaymentMethodService methods, CancellationToken ct) =>
            {
                var shopper = EndpointAuth.Shopper(user);
                if (shopper is null) return Results.Unauthorized();
                return Results.Ok(await methods.ListAsync(shopper, ct));
            })
            .Produces<IReadOnlyList<SavedCardView>>()
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>Removes one of the caller's saved cards.</summary>
public class DeletePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = EndpointAuth.Scheme)] async
            (string paymentMethodId, ClaimsPrincipal user, PaymentMethodService methods) =>
            {
                var shopper = EndpointAuth.Shopper(user);
                if (shopper is null) return Results.Unauthorized();
                return await methods.DeleteAsync(shopper, paymentMethodId) ? Results.NoContent() : Results.NotFound();
            })
            .WithTags("PaymentEndpoints");
    }
}
