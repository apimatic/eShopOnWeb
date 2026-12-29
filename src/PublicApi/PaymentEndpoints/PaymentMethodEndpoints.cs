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

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class SavePaymentMethodBody
{
    public CardRequestModel? Card { get; set; }
}

public record SavePaymentMethodRequest(string BuyerId, SavePaymentMethodBody Body, CancellationToken Ct);

/// <summary>Saves a card for the signed-in shopper. The response describes it safely, never with full card details.</summary>
public class SavePaymentMethodEndpoint : IEndpoint<IResult, SavePaymentMethodRequest, SavedCardService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (SavePaymentMethodBody body, ClaimsPrincipal user, SavedCardService service, CancellationToken ct) =>
                await HandleAsync(new SavePaymentMethodRequest(Caller.BuyerId(user), body, ct), service))
            .Produces<SavedCardView>(StatusCodes.Status201Created)
            .WithTags("PaymentMethodEndpoints");
    }

    public async Task<IResult> HandleAsync(SavePaymentMethodRequest request, SavedCardService service)
    {
        var card = await service.SaveAsync(request.BuyerId, request.Body.Card, request.Ct);
        // paymentMethodId is a top-level field of the response body.
        return Results.Created($"api/payment-methods", new
        {
            paymentMethodId = card.PaymentMethodId, brand = card.Brand, lastDigits = card.LastDigits,
            expiry = card.Expiry, description = card.Description
        });
    }
}

public record ListPaymentMethodsRequest(string BuyerId, CancellationToken Ct);

/// <summary>The caller's saved cards.</summary>
public class ListPaymentMethodsEndpoint : IEndpoint<IResult, ListPaymentMethodsRequest, SavedCardService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (ClaimsPrincipal user, SavedCardService service, CancellationToken ct) =>
                await HandleAsync(new ListPaymentMethodsRequest(Caller.BuyerId(user), ct), service))
            .Produces<IReadOnlyList<SavedCardView>>()
            .WithTags("PaymentMethodEndpoints");
    }

    public async Task<IResult> HandleAsync(ListPaymentMethodsRequest request, SavedCardService service) =>
        Results.Ok(new { paymentMethods = await service.ListAsync(request.BuyerId, request.Ct) });
}

public record DeletePaymentMethodRequest(string BuyerId, string PaymentMethodId, CancellationToken Ct);

/// <summary>Removes a saved card: it no longer appears among the caller's cards and can no longer pay.</summary>
public class DeletePaymentMethodEndpoint : IEndpoint<IResult, DeletePaymentMethodRequest, SavedCardService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (string paymentMethodId, ClaimsPrincipal user, SavedCardService service, CancellationToken ct) =>
                await HandleAsync(new DeletePaymentMethodRequest(Caller.BuyerId(user), paymentMethodId, ct), service))
            .WithTags("PaymentMethodEndpoints");
    }

    public async Task<IResult> HandleAsync(DeletePaymentMethodRequest request, SavedCardService service)
    {
        await service.DeleteAsync(request.BuyerId, request.PaymentMethodId, request.Ct);
        return Results.NoContent();
    }
}
