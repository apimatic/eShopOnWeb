using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>POST /api/payment-methods: save a card for the signed-in shopper (vaulted at PayPal).</summary>
public class SavePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = PaymentEndpointAuth.Scheme)] async (CardDto card, ClaimsPrincipal user, IPaymentService payments, CancellationToken ct) =>
                Results.Ok(await payments.SaveCardAsync(PaymentEndpointAuth.Caller(user), card.ToDetails(), ct)))
            .Produces<SavedCardView>()
            .WithTags("PaymentMethodEndpoints");
}

/// <summary>GET /api/payment-methods: the caller's saved cards.</summary>
public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = PaymentEndpointAuth.Scheme)] async (ClaimsPrincipal user, IPaymentService payments, CancellationToken ct) =>
                Results.Ok(new { paymentMethods = await payments.GetSavedCardsAsync(PaymentEndpointAuth.Caller(user), ct) }))
            .WithTags("PaymentMethodEndpoints");
}

/// <summary>DELETE /api/payment-methods/{paymentMethodId}: remove a saved card.</summary>
public class DeletePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapDelete("api/payment-methods/{paymentMethodId:int}",
            [Authorize(AuthenticationSchemes = PaymentEndpointAuth.Scheme)] async (int paymentMethodId, ClaimsPrincipal user, IPaymentService payments, CancellationToken ct) =>
            {
                await payments.DeleteSavedCardAsync(PaymentEndpointAuth.Caller(user), paymentMethodId, ct);
                return Results.Ok(new { paymentMethodId, deleted = true });
            })
            .WithTags("PaymentMethodEndpoints");
}
