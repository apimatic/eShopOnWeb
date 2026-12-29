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

public record SaveCardRequest(string BuyerId, CardInput Body);

/// <summary>Saves a card for the signed-in shopper; the response describes it by brand / last digits / expiry only.</summary>
public class SavePaymentMethodEndpoint : IEndpoint<IResult, SaveCardRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CardInput body, ClaimsPrincipal user, PaymentService svc) =>
                await PaymentResults.Run(() => HandleAsync(new SaveCardRequest(PaymentResults.Buyer(user), body), svc)))
            .Produces<PaymentMethodDto>(StatusCodes.Status201Created)
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(SaveCardRequest request, PaymentService svc) =>
        Results.Json(await svc.SaveCardAsync(request.BuyerId, request.Body), statusCode: StatusCodes.Status201Created);
}

/// <summary>The caller's saved cards.</summary>
public class ListPaymentMethodsEndpoint : IEndpoint<IResult, BuyerRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, PaymentService svc) =>
                await PaymentResults.Run(() => HandleAsync(new BuyerRequest(PaymentResults.Buyer(user)), svc)))
            .Produces<PaymentMethodListDto>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(BuyerRequest request, PaymentService svc) =>
        Results.Ok(await svc.ListCardsAsync(request.BuyerId));
}

public record DeleteCardRequest(string BuyerId, string PaymentMethodId);

/// <summary>Removes one of the caller's saved cards.</summary>
public class DeletePaymentMethodEndpoint : IEndpoint<IResult, DeleteCardRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string paymentMethodId, ClaimsPrincipal user, PaymentService svc) =>
                await PaymentResults.Run(() => HandleAsync(new DeleteCardRequest(PaymentResults.Buyer(user), paymentMethodId), svc)))
            .Produces(StatusCodes.Status204NoContent)
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(DeleteCardRequest request, PaymentService svc)
    {
        await svc.DeleteCardAsync(request.BuyerId, request.PaymentMethodId);
        return Results.NoContent();
    }
}
