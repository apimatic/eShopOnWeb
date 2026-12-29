using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>Saves a card for the signed-in shopper (vaulted at PayPal; only a safe description is returned).</summary>
public class SavePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SaveCardRequest request, ClaimsPrincipal user, PaymentService payments) =>
            {
                var owner = user.OwnerId() ?? throw new PaymentException(401, "Unknown caller.");
                var card = request.ResolveCard() ?? throw new PaymentException(400, "Card details are required.");
                return Results.Ok(await payments.SaveCardAsync(owner, card, CancellationToken.None));
            })
            .Produces<PaymentMethodView>()
            .WithTags("PaymentMethodEndpoints");
    }
}

/// <summary>The caller's saved cards.</summary>
public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, PaymentService payments, CancellationToken ct) =>
            {
                var owner = user.OwnerId() ?? throw new PaymentException(401, "Unknown caller.");
                return Results.Ok(await payments.ListCardsAsync(owner, ct));
            })
            .Produces<PaymentMethodView[]>()
            .WithTags("PaymentMethodEndpoints");
    }
}

/// <summary>Removes one of the caller's saved cards.</summary>
public class DeletePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string paymentMethodId, ClaimsPrincipal user, PaymentService payments) =>
            {
                var owner = user.OwnerId() ?? throw new PaymentException(401, "Unknown caller.");
                await payments.DeleteCardAsync(owner, paymentMethodId, CancellationToken.None);
                return Results.NoContent();
            })
            .WithTags("PaymentMethodEndpoints");
    }
}
