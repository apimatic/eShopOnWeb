using System.Linq;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;
using static Microsoft.eShopWeb.PublicApi.PaymentEndpoints.PaymentEndpointSupport;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public record SaveCardBody(string? Number, string? Expiry, string? SecurityCode, string? Name);

/// <summary>POST /api/payment-methods — save a card (vault it at PayPal).</summary>
public class SavePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SaveCardBody body, ClaimsPrincipal user, PaymentMethodService methods, CancellationToken ct) =>
                await Run(async () =>
                {
                    var card = PaymentMethodService.ValidateCard(body.Number, body.Expiry, body.SecurityCode, body.Name);
                    var saved = await methods.SaveAsync(Buyer(user), card, ct);
                    var view = SavedCardView.From(saved);
                    return Results.Json(new { paymentMethodId = view.PaymentMethodId, paymentMethod = view }, statusCode: StatusCodes.Status201Created);
                }))
            .WithTags("PaymentMethodEndpoints");
    }
}

/// <summary>GET /api/payment-methods — the caller's saved cards.</summary>
public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, PaymentMethodService methods, CancellationToken ct) =>
                await Run(async () =>
                {
                    var list = await methods.ListAsync(Buyer(user), ct);
                    return Results.Ok(new { paymentMethods = list.Select(SavedCardView.From).ToList() });
                }))
            .WithTags("PaymentMethodEndpoints");
    }
}

/// <summary>DELETE /api/payment-methods/{paymentMethodId} — remove a saved card.</summary>
public class DeletePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string paymentMethodId, ClaimsPrincipal user, PaymentMethodService methods, CancellationToken ct) =>
                await Run(async () =>
                {
                    await methods.DeleteAsync(Buyer(user), paymentMethodId, ct);
                    return Results.Ok(new { paymentMethodId, deleted = true });
                }))
            .WithTags("PaymentMethodEndpoints");
    }
}
