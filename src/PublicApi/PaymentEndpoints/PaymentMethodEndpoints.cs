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

/// <summary>Saves a card for the signed-in shopper in the PayPal vault. The response describes it without card details.</summary>
public class SavePaymentMethodEndpoint : IEndpoint<IResult, PaymentRequest<CardInput>, SavedCardService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] async (CardInput body, ClaimsPrincipal user, SavedCardService svc, CancellationToken ct) =>
                await HandleAsync(new PaymentRequest<CardInput> { Caller = user.BuyerId(), Body = body, Cancellation = ct }, svc))
            .Produces<SavedCardView>(StatusCodes.Status201Created)
            .WithTags("PaymentMethodEndpoints");
    }

    public async Task<IResult> HandleAsync(PaymentRequest<CardInput> request, SavedCardService svc)
    {
        var saved = await svc.SaveAsync(request.Caller, request.Body ?? new CardInput(), request.Cancellation);
        return Results.Created($"api/payment-methods/{saved.PaymentMethodId}", saved);
    }
}

/// <summary>The caller's saved cards.</summary>
public class ListPaymentMethodsEndpoint : IEndpoint<IResult, PaymentRequest<object>, SavedCardService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] async (ClaimsPrincipal user, SavedCardService svc, CancellationToken ct) =>
                await HandleAsync(new PaymentRequest<object> { Caller = user.BuyerId(), Cancellation = ct }, svc))
            .Produces<SavedCardList>()
            .WithTags("PaymentMethodEndpoints");
    }

    public async Task<IResult> HandleAsync(PaymentRequest<object> request, SavedCardService svc) =>
        Results.Ok(await svc.ListAsync(request.Caller, request.Cancellation));
}

public class DeletePaymentMethodRequest : PaymentRequest<object>
{
    public string PaymentMethodId { get; init; } = string.Empty;
}

/// <summary>Removes one of the caller's saved cards; it can no longer be listed or used to pay.</summary>
public class DeletePaymentMethodEndpoint : IEndpoint<IResult, DeletePaymentMethodRequest, SavedCardService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] async (string paymentMethodId, ClaimsPrincipal user, SavedCardService svc, CancellationToken ct) =>
                await HandleAsync(new DeletePaymentMethodRequest { Caller = user.BuyerId(), PaymentMethodId = paymentMethodId, Cancellation = ct }, svc))
            .WithTags("PaymentMethodEndpoints");
    }

    public async Task<IResult> HandleAsync(DeletePaymentMethodRequest request, SavedCardService svc)
    {
        await svc.DeleteAsync(request.Caller, request.PaymentMethodId, request.Cancellation);
        return Results.Ok(new { paymentMethodId = request.PaymentMethodId, status = "Deleted" });
    }
}
