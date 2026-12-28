using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class SaveCardRequest : BaseRequest
{
    internal string Owner { get; set; } = string.Empty;
    public CardInput? Card { get; set; }
    // The card may also be sent flat (number/expiry/...) for convenience.
    public string? Name { get; set; }
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public BillingAddressInput? BillingAddress { get; set; }

    internal CardInput? Resolve() => Card ?? (Number is null ? null : new CardInput
    {
        Name = Name, Number = Number, Expiry = Expiry, SecurityCode = SecurityCode, BillingAddress = BillingAddress
    });

    public override string ToString() => "[card details redacted]";
}

/// <summary>Saves a card to the PayPal vault for the signed-in shopper. The response never carries full card details.</summary>
public class SavePaymentMethodEndpoint : IEndpoint<IResult, SaveCardRequest, SavedCardService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SaveCardRequest request, ClaimsPrincipal user, SavedCardService service) =>
            {
                request.Owner = CallerIdentity.Owner(user);
                return await HandleAsync(request, service);
            })
            .Produces<SavedCardView>(StatusCodes.Status201Created)
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(SaveCardRequest request, SavedCardService service)
    {
        var card = request.Resolve() ?? throw PaymentException.BadRequest("Card details are required.");
        var saved = await service.SaveAsync(request.Owner, card);
        return Results.Created($"api/payment-methods/{saved.PaymentMethodId}", saved);
    }
}

public class ListPaymentMethodsRequest : BaseRequest
{
    public ListPaymentMethodsRequest(string owner) { Owner = owner; }
    public string Owner { get; }
}

public class ListPaymentMethodsResponse : BaseResponse
{
    public ListPaymentMethodsResponse(Guid correlationId) : base(correlationId) { }
    public List<SavedCardView> PaymentMethods { get; set; } = new();
}

/// <summary>The caller's saved cards.</summary>
public class ListPaymentMethodsEndpoint : IEndpoint<IResult, ListPaymentMethodsRequest, SavedCardService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, SavedCardService service) =>
                await HandleAsync(new ListPaymentMethodsRequest(CallerIdentity.Owner(user)), service))
            .Produces<ListPaymentMethodsResponse>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(ListPaymentMethodsRequest request, SavedCardService service) =>
        Results.Ok(new ListPaymentMethodsResponse(request.CorrelationId()) { PaymentMethods = await service.ListAsync(request.Owner) });
}

public class DeletePaymentMethodRequest : BaseRequest
{
    public DeletePaymentMethodRequest(string owner, string paymentMethodId) { Owner = owner; PaymentMethodId = paymentMethodId; }
    public string Owner { get; }
    public string PaymentMethodId { get; }
}

/// <summary>Removes one of the caller's saved cards (also from the PayPal vault).</summary>
public class DeletePaymentMethodEndpoint : IEndpoint<IResult, DeletePaymentMethodRequest, SavedCardService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string paymentMethodId, ClaimsPrincipal user, SavedCardService service) =>
                await HandleAsync(new DeletePaymentMethodRequest(CallerIdentity.Owner(user), paymentMethodId), service))
            .Produces(StatusCodes.Status204NoContent)
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(DeletePaymentMethodRequest request, SavedCardService service)
    {
        await service.DeleteAsync(request.Owner, request.PaymentMethodId);
        return Results.NoContent();
    }
}
