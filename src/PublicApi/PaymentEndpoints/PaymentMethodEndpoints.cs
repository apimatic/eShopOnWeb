using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>POST /api/payment-methods — save (vault) a card for the signed-in shopper.</summary>
public class SavePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = Caller.Shopper)] async (CardDto body, ClaimsPrincipal user, PaymentMethodService svc)
                => Results.Ok(await svc.SaveAsync(Caller.Id(user), body)))
            .Produces<SavedCardView>().WithTags("PaymentEndpoints");
    }
}

/// <summary>GET /api/payment-methods — the caller's saved cards.</summary>
public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = Caller.Shopper)] async (ClaimsPrincipal user, PaymentMethodService svc, CancellationToken ct)
                => Results.Ok(await svc.ListAsync(Caller.Id(user), ct)))
            .Produces<SavedCardView[]>().WithTags("PaymentEndpoints");
    }
}

/// <summary>DELETE /api/payment-methods/{paymentMethodId} — remove a saved card.</summary>
public class DeletePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId:int}",
            [Authorize(AuthenticationSchemes = Caller.Shopper)] async (int paymentMethodId, ClaimsPrincipal user, PaymentMethodService svc) =>
            {
                await svc.DeleteAsync(Caller.Id(user), paymentMethodId);
                return Results.NoContent();
            })
            .WithTags("PaymentEndpoints");
    }
}
