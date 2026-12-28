using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public record SaveCardRequest(CardDto? Card, string? IdempotencyKey);

/// <summary>Saves (vaults) a card for the signed-in shopper.</summary>
public class SavePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SaveCardRequest request, ClaimsPrincipal user, IPaymentService payments, HttpRequest http, CancellationToken ct) =>
            {
                if (request.Card == null) throw Microsoft.eShopWeb.ApplicationCore.Exceptions.PaymentException.Invalid("card is required.");
                var key = request.IdempotencyKey ?? (http.Headers.TryGetValue("Idempotency-Key", out var h) ? h.ToString() : null);
                var saved = await payments.SaveCardAsync(user.BuyerId(), request.Card.ToInput(), string.IsNullOrWhiteSpace(key) ? null : key, ct);
                return Results.Created($"api/payment-methods", Shape.Card(saved));
            })
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>The caller's saved cards.</summary>
public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, IPaymentService payments, CancellationToken ct) =>
            {
                var cards = await payments.GetSavedCardsAsync(user.BuyerId(), ct);
                return Results.Ok(cards.Select(Shape.Card));
            })
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>Removes one of the caller's saved cards.</summary>
public class DeletePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string paymentMethodId, ClaimsPrincipal user, IPaymentService payments, CancellationToken ct) =>
            {
                await payments.DeleteSavedCardAsync(user.BuyerId(), paymentMethodId, ct);
                return Results.NoContent();
            })
            .WithTags("PaymentEndpoints");
    }
}
