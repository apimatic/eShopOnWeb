using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.PayPal;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodEndpoints;

public sealed record SavePaymentMethodRequest(CardDetailsRequest? Card, string? IdempotencyKey);

/// <summary>Saves a card for the signed-in shopper. The response describes it safely, never in full.</summary>
public class SavePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = PaymentAuth.Scheme)] async (SavePaymentMethodRequest request,
                HttpContext http, ClaimsPrincipal user, PaymentMethodService service, CancellationToken ct) =>
            {
                if (request.Card is null) throw PaymentException.BadRequest("card is required.");
                var key = request.IdempotencyKey;
                if (string.IsNullOrWhiteSpace(key)) key = http.Request.Headers["Idempotency-Key"].ToString();
                var saved = await service.SaveAsync(user.Caller(), request.Card.ToInput(), key, ct);
                return Results.Created($"api/payment-methods", saved);
            })
            .Produces<SavedCardView>(StatusCodes.Status201Created)
            .WithTags("PaymentMethodEndpoints");
    }
}

/// <summary>The caller's saved cards.</summary>
public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = PaymentAuth.Scheme)] async (ClaimsPrincipal user,
                PaymentMethodService service, CancellationToken ct) =>
                Results.Ok(new { paymentMethods = await service.ListAsync(user.Caller(), ct) }))
            .WithTags("PaymentMethodEndpoints");
    }
}

/// <summary>Removes one of the caller's saved cards (also from PayPal's vault).</summary>
public class DeletePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = PaymentAuth.Scheme)] async (string paymentMethodId, ClaimsPrincipal user,
                PaymentMethodService service, CancellationToken ct) =>
            {
                await service.DeleteAsync(user.Caller(), paymentMethodId, ct);
                return Results.NoContent();
            })
            .WithTags("PaymentMethodEndpoints");
    }
}
