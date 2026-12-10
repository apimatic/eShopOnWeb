using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.OrderEndpoints;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodEndpoints;

/// <summary>Saves a card (vaulted at PayPal) for the signed-in shopper. Only a safe description comes back.</summary>
public class SavePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (SavePaymentMethodRequestDto request, ClaimsPrincipal user, IPaymentService payments, CancellationToken ct) =>
            {
                var saved = await payments.SavePaymentMethodAsync(Caller.Buyer(user), request, ct);
                return Results.Created($"api/payment-methods/{saved.PaymentMethodId}", saved);
            })
            .Produces<PaymentMethodDto>(StatusCodes.Status201Created)
            .WithTags("PaymentMethodEndpoints");
    }
}

/// <summary>The caller's saved cards.</summary>
public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (ClaimsPrincipal user, IPaymentService payments, CancellationToken ct) =>
                Results.Ok(await payments.ListPaymentMethodsAsync(Caller.Buyer(user), ct)))
            .Produces<PaymentMethodDto[]>()
            .WithTags("PaymentMethodEndpoints");
    }
}

/// <summary>Removes one of the caller's saved cards.</summary>
public class DeletePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (string paymentMethodId, ClaimsPrincipal user, IPaymentService payments, CancellationToken ct) =>
            {
                await payments.DeletePaymentMethodAsync(Caller.Buyer(user), paymentMethodId, ct);
                return Results.NoContent();
            })
            .WithTags("PaymentMethodEndpoints");
    }
}
