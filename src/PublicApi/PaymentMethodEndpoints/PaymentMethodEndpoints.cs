using System.Threading;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.OrderEndpoints;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;
using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodEndpoints;

public class SaveCardRequest : CardDetails
{
    public string? IdempotencyKey { get; set; }
}

/// <summary>Saves a card for the signed-in shopper (vaulted at PayPal; only a safe description is kept here).</summary>
public class SavePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = "Bearer")] async (SaveCardRequest request, HttpRequest http, ClaimsPrincipal user, SavedCardService svc, CancellationToken ct) =>
            {
                var key = !string.IsNullOrWhiteSpace(request.IdempotencyKey) ? request.IdempotencyKey : (string?)http.Headers["Idempotency-Key"];
                return Results.Created("api/payment-methods", await svc.SaveAsync(Auth.Buyer(user), request, key, ct));
            })
            .WithTags("PaymentMethodEndpoints");
    }
}

public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = "Bearer")] async (ClaimsPrincipal user, SavedCardService svc, CancellationToken ct) =>
                Results.Ok(await svc.ListAsync(Auth.Buyer(user), ct)))
            .WithTags("PaymentMethodEndpoints");
    }
}

public class DeletePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = "Bearer")] async (string paymentMethodId, ClaimsPrincipal user, SavedCardService svc, CancellationToken ct) =>
                await svc.DeleteAsync(Auth.Buyer(user), paymentMethodId, ct) ? Results.NoContent() : Results.NotFound(new { message = "Saved card not found." }))
            .WithTags("PaymentMethodEndpoints");
    }
}
