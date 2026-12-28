using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class SaveCardRequestBody : PayCardBody
{
    /// <summary>Optional: repeating a save under the same key returns the same saved card.</summary>
    public string? IdempotencyKey { get; set; }
}
public class SaveCardRequest : BaseRequest
{
    public string BuyerId { get; init; } = "";
    public SaveCardRequestBody Body { get; init; } = new();
}
public class SavedCardsRequest : BaseRequest { public string BuyerId { get; init; } = ""; }
public class DeleteCardRequest : BaseRequest
{
    public string BuyerId { get; init; } = "";
    public string PaymentMethodId { get; init; } = "";
}
public sealed record SaveCardResponse(string PaymentMethodId, string? Brand, string? LastDigits, string? Expiry, string? NameOnCard, string Description);

/// <summary>Saves a card for the signed-in shopper. The response never contains full card details.</summary>
public class SavePaymentMethodEndpoint : IEndpoint<IResult, SaveCardRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = Caller.Scheme)] async (SaveCardRequestBody body, ClaimsPrincipal user, PaymentService svc) =>
                await HandleAsync(new SaveCardRequest { BuyerId = Caller.Id(user), Body = body }, svc))
            .Produces<SaveCardResponse>(StatusCodes.Status201Created)
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(SaveCardRequest request, PaymentService svc) =>
        await PaymentResults.RunAsync(async () =>
        {
            var b = request.Body;
            var card = new CardInput(b.Name ?? "", b.Number ?? "", b.Expiry ?? "", b.SecurityCode, b.BillingAddress?.ToInput());
            var v = await svc.SaveCardAsync(request.BuyerId, card, b.IdempotencyKey, default);
            return Results.Created($"api/payment-methods", new SaveCardResponse(v.PaymentMethodId, v.Brand, v.LastDigits, v.Expiry, v.NameOnCard, v.Description));
        }, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
}

public class ListPaymentMethodsEndpoint : IEndpoint<IResult, SavedCardsRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = Caller.Scheme)] async (ClaimsPrincipal user, PaymentService svc) =>
                await HandleAsync(new SavedCardsRequest { BuyerId = Caller.Id(user) }, svc))
            .Produces<List<SavedCardView>>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(SavedCardsRequest request, PaymentService svc) =>
        await PaymentResults.RunAsync(async () => Results.Ok(await svc.ListCardsAsync(request.BuyerId, default)),
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
}

public class DeletePaymentMethodEndpoint : IEndpoint<IResult, DeleteCardRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = Caller.Scheme)] async (string paymentMethodId, ClaimsPrincipal user, PaymentService svc) =>
                await HandleAsync(new DeleteCardRequest { BuyerId = Caller.Id(user), PaymentMethodId = paymentMethodId }, svc))
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(DeleteCardRequest request, PaymentService svc) =>
        await PaymentResults.RunAsync(async () =>
        {
            await svc.DeleteCardAsync(request.BuyerId, request.PaymentMethodId, default);
            return Results.NoContent();
        }, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
}
