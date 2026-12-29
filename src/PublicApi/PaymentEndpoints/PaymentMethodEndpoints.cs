using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public record SaveCardCall(string Buyer, CardBody Card);

/// <summary>POST /api/payment-methods - saves (vaults) a card for the signed-in shopper.</summary>
public class SavePaymentMethodEndpoint : IEndpoint<IResult, SaveCardCall, SavedCardService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CardBody card, ClaimsPrincipal user, SavedCardService service) =>
                await HandleAsync(new SaveCardCall(PaymentEndpointSupport.Buyer(user), card), service))
            .Produces(StatusCodes.Status201Created)
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(SaveCardCall call, SavedCardService service)
    {
        var saved = await service.SaveAsync(call.Buyer, call.Card.ToInput(), CancellationToken.None);
        return Results.Created($"api/payment-methods", new
        {
            paymentMethodId = saved.PaymentMethodId,
            saved.Brand,
            saved.LastDigits,
            saved.Expiry,
            saved.CardholderName,
        });
    }
}

/// <summary>GET /api/payment-methods - the caller's saved cards.</summary>
public class ListPaymentMethodsEndpoint : IEndpoint<IResult, string, SavedCardService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, SavedCardService service, CancellationToken ct) =>
                Results.Ok(new { paymentMethods = await service.ListAsync(PaymentEndpointSupport.Buyer(user), ct) }))
            .Produces<IReadOnlyList<SavedCardView>>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(string buyer, SavedCardService service) =>
        Results.Ok(new { paymentMethods = await service.ListAsync(buyer, CancellationToken.None) });
}

public record DeleteCardCall(string Buyer, int PaymentMethodId);

/// <summary>DELETE /api/payment-methods/{paymentMethodId} - removes a saved card at PayPal and locally.</summary>
public class DeletePaymentMethodEndpoint : IEndpoint<IResult, DeleteCardCall, SavedCardService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int paymentMethodId, ClaimsPrincipal user, SavedCardService service) =>
                await HandleAsync(new DeleteCardCall(PaymentEndpointSupport.Buyer(user), paymentMethodId), service))
            .Produces(StatusCodes.Status204NoContent)
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(DeleteCardCall call, SavedCardService service)
    {
        await service.DeleteAsync(call.Buyer, call.PaymentMethodId, CancellationToken.None);
        return Results.NoContent();
    }
}
