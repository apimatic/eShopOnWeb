using System.Linq;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;
using static Microsoft.eShopWeb.PublicApi.PaymentEndpoints.PaymentEndpointSupport;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class SavePaymentMethodRequest : BaseRequest
{
    public CardDto? Card { get; set; }
    internal string BuyerId { get; set; } = "";
}
public class PaymentMethodIdRequest : BaseRequest { public string PaymentMethodId { get; init; } = ""; public string BuyerId { get; init; } = ""; }

/// <summary>What a saved card looks like to its owner: enough to recognise it, never the card details.</summary>
public record SavedCardResponse(string PaymentMethodId, string Brand, string Last4, string? Expiry, string? Name, string Description, System.DateTimeOffset CreatedAt)
{
    public static SavedCardResponse From(SavedCardView v) => new(v.PaymentMethodId, v.Brand, v.Last4, v.Expiry, v.Name, v.Description, v.CreatedAt);
}

/// <summary>Saves a card for the signed-in shopper (vaulted at PayPal; only brand/last4/expiry stay here).</summary>
public class SavePaymentMethodEndpoint : IEndpoint<IResult, SavePaymentMethodRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = Jwt)] async (SavePaymentMethodRequest request, ClaimsPrincipal user, PaymentService svc) =>
            {
                return await Run(async () => { request.BuyerId = Buyer(user); return await HandleAsync(request, svc); });
            })
            .Produces<SavedCardResponse>(StatusCodes.Status201Created)
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(SavePaymentMethodRequest request, PaymentService svc)
    {
        if (request.Card is null) throw new PaymentApiException(400, "card is required.");
        var saved = await svc.SaveCardAsync(request.BuyerId, request.Card.ToInput(), CancellationToken.None);
        return Results.Created($"api/payment-methods/{saved.PaymentMethodId}", SavedCardResponse.From(saved));
    }
}

/// <summary>The caller's saved cards.</summary>
public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = Jwt)] async (ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
                await Run(async () =>
                {
                    var cards = await svc.ListCardsAsync(Buyer(user), ct);
                    return Results.Ok(new ListPaymentMethodsResponse(cards.Select(SavedCardResponse.From).ToList()));
                }))
            .Produces<ListPaymentMethodsResponse>()
            .WithTags("PaymentEndpoints");
    }
}
public record ListPaymentMethodsResponse(IReadOnlyList<SavedCardResponse> PaymentMethods);

/// <summary>Removes one of the caller's saved cards.</summary>
public class DeletePaymentMethodEndpoint : IEndpoint<IResult, PaymentMethodIdRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = Jwt)] async (string paymentMethodId, ClaimsPrincipal user, PaymentService svc) =>
                await Run(async () => await HandleAsync(new PaymentMethodIdRequest { PaymentMethodId = paymentMethodId, BuyerId = Buyer(user) }, svc)))
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(PaymentMethodIdRequest request, PaymentService svc)
    {
        await svc.DeleteCardAsync(request.BuyerId, request.PaymentMethodId, CancellationToken.None);
        return Results.NoContent();
    }
}
