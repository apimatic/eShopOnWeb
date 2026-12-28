using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public sealed record SavePaymentMethodRequest(CardInput? Card, string? Name, string? Number, string? Expiry, string? SecurityCode, BillingAddressInput? BillingAddress, string? IdempotencyKey = null);

/// <summary>Saves a card for the signed-in shopper (vaulted at PayPal; only a safe description is kept here).</summary>
public class SavePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods", [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (SavePaymentMethodRequest request, ClaimsPrincipal user, SavedCardService cards, CancellationToken ct) =>
                await PaymentEndpointSupport.RunAsync(async () =>
                {
                    var card = request?.Card ?? new CardInput(request?.Name, request?.Number, request?.Expiry, request?.SecurityCode, request?.BillingAddress);
                    var saved = await cards.SaveAsync(PaymentEndpointSupport.Buyer(user), card, request?.IdempotencyKey, ct);
                    return Results.Json(new { paymentMethodId = saved.PaymentMethodId, brand = saved.Brand, lastDigits = saved.LastDigits, expiry = saved.Expiry, createdAt = saved.CreatedAt },
                        statusCode: StatusCodes.Status201Created);
                }))
            .WithTags(PaymentEndpointSupport.Tag);
    }
}

/// <summary>The caller's saved cards.</summary>
public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods", [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (ClaimsPrincipal user, SavedCardService cards, CancellationToken ct) =>
                await PaymentEndpointSupport.RunAsync(async () => Results.Ok(await cards.ListAsync(PaymentEndpointSupport.Buyer(user), ct))))
            .WithTags(PaymentEndpointSupport.Tag);
    }
}

/// <summary>Removes one of the caller's saved cards.</summary>
public class DeletePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}", [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (string paymentMethodId, ClaimsPrincipal user, SavedCardService cards, CancellationToken ct) =>
                await PaymentEndpointSupport.RunAsync(async () =>
                {
                    await cards.DeleteAsync(PaymentEndpointSupport.Buyer(user), paymentMethodId, ct);
                    return Results.NoContent();
                }))
            .WithTags(PaymentEndpointSupport.Tag);
    }
}
