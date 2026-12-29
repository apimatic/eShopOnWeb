using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class PaymentMethodRequest : BaseRequest
{
    public string BuyerId { get; init; } = string.Empty;
    public string? PaymentMethodId { get; init; }
    public CardRequestBody? Card { get; init; }
}

public record PaymentMethodsResponse(IReadOnlyList<SavedCardInfo> PaymentMethods);

/// <summary>
/// Saves a card for the signed-in shopper in the PayPal vault; the response describes it without card details
/// </summary>
public class SavePaymentMethodEndpoint : IEndpoint<IResult, PaymentMethodRequest, SavedCardService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CardRequestBody card, ClaimsPrincipal user, SavedCardService service) =>
            {
                return await HandleAsync(new PaymentMethodRequest { BuyerId = user.Identity!.Name!, Card = card }, service);
            })
            .Produces<SavedCardInfo>(StatusCodes.Status201Created)
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(PaymentMethodRequest request, SavedCardService service)
    {
        var saved = await service.Save(request.BuyerId, request.Card!, default);
        return Results.Created($"api/payment-methods", saved);
    }
}

/// <summary>
/// Lists the signed-in shopper's saved cards
/// </summary>
public class ListPaymentMethodsEndpoint : IEndpoint<IResult, PaymentMethodRequest, SavedCardService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, SavedCardService service) =>
            {
                return await HandleAsync(new PaymentMethodRequest { BuyerId = user.Identity!.Name! }, service);
            })
            .Produces<PaymentMethodsResponse>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(PaymentMethodRequest request, SavedCardService service)
    {
        return Results.Ok(new PaymentMethodsResponse(await service.List(request.BuyerId, default)));
    }
}

/// <summary>
/// Removes one of the signed-in shopper's saved cards
/// </summary>
public class DeletePaymentMethodEndpoint : IEndpoint<IResult, PaymentMethodRequest, SavedCardService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string paymentMethodId, ClaimsPrincipal user, SavedCardService service) =>
            {
                return await HandleAsync(new PaymentMethodRequest { BuyerId = user.Identity!.Name!, PaymentMethodId = paymentMethodId }, service);
            })
            .Produces(StatusCodes.Status204NoContent)
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(PaymentMethodRequest request, SavedCardService service)
    {
        await service.Delete(request.BuyerId, request.PaymentMethodId!, default);
        return Results.NoContent();
    }
}
