using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Services;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public record SaveCardRequest(string BuyerId, SaveCardBody Body);
public record DeleteCardRequest(string BuyerId, string PaymentMethodId);

/// <summary>Saves a card for the signed-in shopper. The response describes it masked; card details are never echoed.</summary>
public class SaveCardEndpoint : IEndpoint<IResult, SaveCardRequest, SavedCardService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SaveCardBody body, ClaimsPrincipal user, SavedCardService service) =>
                await HandleAsync(new SaveCardRequest(PaymentMapper.Buyer(user), body), service))
            .Produces<SavedCardDto>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(SaveCardRequest request, SavedCardService service)
    {
        var saved = await service.SaveAsync(request.BuyerId, request.Body.ToInput(), default);
        return Results.Ok(PaymentMapper.ToDto(saved));
    }
}

/// <summary>The signed-in shopper's saved cards.</summary>
public class ListSavedCardsEndpoint : IEndpoint<IResult, string, SavedCardService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, SavedCardService service) =>
                await HandleAsync(PaymentMapper.Buyer(user), service))
            .Produces<SavedCardListDto>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(string buyerId, SavedCardService service)
    {
        var cards = await service.ListAsync(buyerId, default);
        return Results.Ok(new SavedCardListDto(cards.Select(PaymentMapper.ToDto).ToList()));
    }
}

/// <summary>Removes one of the signed-in shopper's saved cards.</summary>
public class DeleteSavedCardEndpoint : IEndpoint<IResult, DeleteCardRequest, SavedCardService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string paymentMethodId, ClaimsPrincipal user, SavedCardService service) =>
                await HandleAsync(new DeleteCardRequest(PaymentMapper.Buyer(user), paymentMethodId), service))
            .Produces(StatusCodes.Status204NoContent)
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(DeleteCardRequest request, SavedCardService service)
    {
        await service.DeleteAsync(request.BuyerId, request.PaymentMethodId, default);
        return Results.NoContent();
    }
}
