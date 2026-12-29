using System.Linq;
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

public class PaymentMethodRequest : BaseRequest
{
    public string BuyerId { get; init; } = "";
    public string? PaymentMethodId { get; init; }
    public PaymentCardDto? Card { get; init; }
    public CancellationToken Ct { get; init; }
}

/// <summary>Saves a card for the signed-in shopper; only masked details come back.</summary>
public class SavePaymentMethodEndpoint : IEndpoint<IResult, PaymentMethodRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PaymentCardDto card, ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
                await HandleAsync(new PaymentMethodRequest { BuyerId = user.BuyerId(), Card = card, Ct = ct }, svc))
            .Produces<SavedCardDto>(StatusCodes.Status201Created)
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(PaymentMethodRequest request, PaymentService svc)
    {
        var saved = await svc.SaveCardAsync(request.BuyerId, request.Card!.ToCardDetails(), request.Ct);
        var dto = saved.ToDto();
        return Results.Created($"api/payment-methods", new
        {
            paymentMethodId = dto.PaymentMethodId,
            dto.Brand,
            dto.LastDigits,
            dto.Expiry,
            dto.NameOnCard,
            dto.CreatedAt
        });
    }
}

public class ListPaymentMethodsEndpoint : IEndpoint<IResult, PaymentMethodRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
                await HandleAsync(new PaymentMethodRequest { BuyerId = user.BuyerId(), Ct = ct }, svc))
            .Produces<object>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(PaymentMethodRequest request, PaymentService svc) =>
        Results.Ok(new { paymentMethods = (await svc.ListCardsAsync(request.BuyerId, request.Ct)).Select(m => m.ToDto()).ToList() });
}

public class DeletePaymentMethodEndpoint : IEndpoint<IResult, PaymentMethodRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string paymentMethodId, ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
                await HandleAsync(new PaymentMethodRequest { BuyerId = user.BuyerId(), PaymentMethodId = paymentMethodId, Ct = ct }, svc))
            .Produces(StatusCodes.Status204NoContent)
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(PaymentMethodRequest request, PaymentService svc)
    {
        await svc.DeleteCardAsync(request.BuyerId, request.PaymentMethodId!, request.Ct);
        return Results.NoContent();
    }
}
