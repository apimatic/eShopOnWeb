using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;
using static Microsoft.eShopWeb.PublicApi.PaymentEndpoints.CommonEndpointSupport;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>What the shopper sees of a saved card - never full card details.</summary>
public class PaymentMethodView
{
    public int PaymentMethodId { get; set; }
    public string Brand { get; set; } = "";
    public string Last4 { get; set; } = "";
    public string Description { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }

    public static PaymentMethodView From(SavedPaymentMethod s) => new()
    {
        PaymentMethodId = s.Id, Brand = s.Brand, Last4 = s.Last4, CreatedAt = s.CreatedAt,
        Description = $"{Pretty(s.Brand)} ending {s.Last4}"
    };

    private static string Pretty(string brand) => brand.Length == 0 ? "Card" : char.ToUpper(brand[0]) + brand[1..].ToLowerInvariant();
}

public class SaveCardBody : CardDetails
{
    /// <summary>The card, nested (or put the card fields at the top level).</summary>
    public CardDetails? Card { get; set; }
}

/// <summary>Saves a card for the signed-in shopper (vaulted at PayPal; only a safe description is kept here).</summary>
public class SavePaymentMethodEndpoint : IEndpoint<IResult, Authenticated<SaveCardBody>, SavedCardService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = Jwt)] async (SaveCardBody body, ClaimsPrincipal user, SavedCardService svc) =>
                await HandleAsync(new Authenticated<SaveCardBody>(Caller(user), body), svc))
            .Produces<PaymentMethodView>(StatusCodes.Status201Created)
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(Authenticated<SaveCardBody> r, SavedCardService svc)
    {
        var card = r.Body.Card ?? (r.Body.Present ? r.Body : null) ?? throw PaymentException.Invalid("Card details are required.");
        var saved = await svc.SaveAsync(r.User, card, CancellationToken.None);
        return Results.Created($"/api/payment-methods", PaymentMethodView.From(saved));
    }
}

/// <summary>The caller's saved cards.</summary>
public class ListPaymentMethodsEndpoint : IEndpoint<IResult, string, SavedCardService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = Jwt)] async (ClaimsPrincipal user, SavedCardService svc) => await HandleAsync(Caller(user), svc))
            .Produces<List<PaymentMethodView>>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(string user, SavedCardService svc) =>
        Results.Ok((await svc.ListAsync(user, CancellationToken.None)).Select(PaymentMethodView.From).ToList());
}

/// <summary>Removes a saved card; it is unusable immediately.</summary>
public class DeletePaymentMethodEndpoint : IEndpoint<IResult, (string User, int Id), SavedCardService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = Jwt)] async (int paymentMethodId, ClaimsPrincipal user, SavedCardService svc) =>
                await HandleAsync((Caller(user), paymentMethodId), svc))
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync((string User, int Id) r, SavedCardService svc)
    {
        await svc.DeleteAsync(r.User, r.Id);
        return Results.NoContent();
    }
}
