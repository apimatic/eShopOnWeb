using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class SavePaymentMethodRequest
{
    public string? Name { get; set; }
    public string? Number { get; set; }
    /// <summary>YYYY-MM</summary>
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    /// <summary>Optional: repeating a save with the same key returns the same saved card.</summary>
    public string? IdempotencyKey { get; set; }
    public override string ToString() => "SavePaymentMethodRequest(redacted)";
}

/// <summary>Saves (vaults) a card for the signed-in shopper.</summary>
public class SavePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SavePaymentMethodRequest request, ClaimsPrincipal user, PaymentMethodService service) =>
            {
                var card = new CardInput { Name = request.Name, Number = request.Number, Expiry = request.Expiry, SecurityCode = request.SecurityCode };
                var saved = await service.SaveAsync(Caller.BuyerId(user), card, request.IdempotencyKey);
                return Results.Ok(saved);
            })
            .Produces<SavedCardView>()
            .WithTags("PaymentMethodEndpoints");
    }
}

/// <summary>Lists the caller's saved cards.</summary>
public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, PaymentMethodService service) =>
                Results.Ok(new { paymentMethods = await service.ListAsync(Caller.BuyerId(user)) }))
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
            (string paymentMethodId, ClaimsPrincipal user, PaymentMethodService service) =>
            {
                await service.DeleteAsync(Caller.BuyerId(user), paymentMethodId);
                return Results.Ok(new { paymentMethodId, deleted = true });
            })
            .WithTags("PaymentMethodEndpoints");
    }
}
