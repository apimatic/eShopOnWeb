using System.Threading;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public record SavePaymentMethodRequest(CardDto? Card, string? Name, string? Number, string? Expiry, string? SecurityCode, BillingAddressDto? BillingAddress)
{
    public override string ToString() => "SavePaymentMethodRequest(redacted)";
}

/// <summary>Saves a card for the signed-in shopper. The response describes it without card details.</summary>
public class SavePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (SavePaymentMethodRequest request, HttpContext http, PaymentMethodService methods) =>
            {
                // Accept the card nested ("card": {...}) or flat.
                var card = request.Card ?? new CardDto(request.Name, request.Number, request.Expiry, request.SecurityCode, request.BillingAddress);
                using var cts = Caller.WriteBudget();
                var saved = await methods.SaveAsync(Caller.Buyer(http.User), card, cts.Token);
                return Results.Created($"api/payment-methods/{saved.PaymentMethodId}", saved);
            })
            .Produces<PaymentMethodView>(StatusCodes.Status201Created)
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>The caller's saved cards.</summary>
public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (HttpContext http, PaymentMethodService methods) =>
            {
                using var cts = Caller.ReadBudget(http);
                return Results.Ok(new { paymentMethods = await methods.ListAsync(Caller.Buyer(http.User), cts.Token) });
            })
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>Removes one of the caller's saved cards.</summary>
public class DeletePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (string paymentMethodId, HttpContext http, PaymentMethodService methods) =>
            {
                using var cts = Caller.WriteBudget();
                await methods.DeleteAsync(Caller.Buyer(http.User), paymentMethodId, cts.Token);
                return Results.NoContent();
            })
            .WithTags("PaymentEndpoints");
    }
}
