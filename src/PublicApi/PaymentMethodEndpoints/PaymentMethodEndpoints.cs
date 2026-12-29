using System.Linq;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodEndpoints;

public class SavePaymentMethodRequest : CardDto
{
    /// <summary>Optional: repeating a save under the same key never vaults twice.</summary>
    public string? IdempotencyKey { get; set; }
}

/// <summary>Saves a card for the signed-in shopper.</summary>
public class SavePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SavePaymentMethodRequest request, ClaimsPrincipal user, PaymentService payments, CancellationToken ct) =>
            {
                var saved = await payments.SaveCardAsync(user.UserName(), request.ToInput(), request.IdempotencyKey, ct);
                return Results.Created($"api/payment-methods", PaymentViews.Card(saved));
            })
            .WithTags("PaymentMethodEndpoints");
    }
}

/// <summary>The caller's saved cards.</summary>
public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, PaymentService payments, CancellationToken ct) =>
            {
                var cards = await payments.ListCardsAsync(user.UserName(), ct);
                return Results.Ok(new { paymentMethods = cards.Select(PaymentViews.Card) });
            })
            .WithTags("PaymentMethodEndpoints");
    }
}

/// <summary>Removes a saved card.</summary>
public class DeletePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string paymentMethodId, ClaimsPrincipal user, PaymentService payments, CancellationToken ct) =>
            {
                await payments.DeleteCardAsync(user.UserName(), paymentMethodId, ct);
                return Results.Ok(new { paymentMethodId, deleted = true });
            })
            .WithTags("PaymentMethodEndpoints");
    }
}
