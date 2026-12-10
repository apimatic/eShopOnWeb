using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentMethodAggregate;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodEndpoints;

/// <summary>A saved card as the shopper sees it — enough to recognise it, never the card details.</summary>
public class PaymentMethodDto
{
    public int PaymentMethodId { get; set; }
    public string Type { get; set; } = "card";
    public string? Brand { get; set; }
    public string? LastDigits { get; set; }
    public string? Expiry { get; set; }

    /// <summary>e.g. "VISA ending 1111, expires 2030-12".</summary>
    public string Description { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }

    public static PaymentMethodDto From(SavedPaymentMethod m) => new()
    {
        PaymentMethodId = m.Id,
        Brand = m.Brand,
        LastDigits = m.LastDigits,
        Expiry = m.Expiry,
        Description = $"{m.Brand ?? "Card"} ending {m.LastDigits ?? "????"}{(m.Expiry is null ? "" : $", expires {m.Expiry}")}",
        CreatedAt = m.CreatedAt,
    };
}

public class CreatePaymentMethodRequest : BaseRequest
{
    /// <summary>The card to save (the card fields may also be sent at the top level of the body).</summary>
    public CardInput? Card { get; set; }

    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public string? Name { get; set; }
    public BillingAddressInput? BillingAddress { get; set; }

    internal CardInput? EffectiveCard => Card ?? (Number is null ? null : new CardInput
    {
        Number = Number,
        Expiry = Expiry,
        SecurityCode = SecurityCode,
        Name = Name,
        BillingAddress = BillingAddress,
    });

    [JsonIgnore] internal string BuyerId { get; set; } = "";
    [JsonIgnore] internal string? IdempotencyKey { get; set; }
    [JsonIgnore] internal CancellationToken CancellationToken { get; set; }

    public override string ToString() => "CreatePaymentMethodRequest { redacted }";
}

public class PaymentMethodResponse : BaseResponse
{
    public PaymentMethodResponse(Guid correlationId) : base(correlationId) { }
    public int PaymentMethodId { get; set; }
    public PaymentMethodDto PaymentMethod { get; set; } = new();
}

/// <summary>
/// Saves a card for the signed-in shopper in PayPal's vault. Only PayPal's token and display details are kept.
/// An optional <c>Idempotency-Key</c> header makes a repeated save return the same card.
/// </summary>
public class CreatePaymentMethodEndpoint : IEndpoint<IResult, CreatePaymentMethodRequest, SavedCardService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreatePaymentMethodRequest request, [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
                ClaimsPrincipal user, SavedCardService service, CancellationToken cancellationToken) =>
            {
                request.BuyerId = user.BuyerId();
                request.IdempotencyKey = string.IsNullOrWhiteSpace(idempotencyKey) ? null : idempotencyKey;
                request.CancellationToken = cancellationToken;
                return await HandleAsync(request, service);
            })
            .Produces<PaymentMethodResponse>(StatusCodes.Status201Created)
            .WithTags("PaymentMethodEndpoints");
    }

    public async Task<IResult> HandleAsync(CreatePaymentMethodRequest request, SavedCardService service)
    {
        var card = request.EffectiveCard
            ?? throw new PaymentException(PaymentErrorCode.Validation, "Card details are required.");

        var outcome = await service.SaveAsync(request.BuyerId, card.ToCardDetails(), request.IdempotencyKey, request.CancellationToken);
        var response = new PaymentMethodResponse(request.CorrelationId())
        {
            PaymentMethodId = outcome.PaymentMethod.Id,
            PaymentMethod = PaymentMethodDto.From(outcome.PaymentMethod),
        };
        return outcome.Created
            ? Results.Created($"api/payment-methods/{response.PaymentMethodId}", response)
            : Results.Ok(response);
    }
}

public class ListPaymentMethodsRequest : BaseRequest
{
    public ListPaymentMethodsRequest(string buyerId, CancellationToken cancellationToken)
    {
        BuyerId = buyerId;
        CancellationToken = cancellationToken;
    }

    public string BuyerId { get; }
    public CancellationToken CancellationToken { get; }
}

public class ListPaymentMethodsResponse : BaseResponse
{
    public ListPaymentMethodsResponse(Guid correlationId) : base(correlationId) { }
    public List<PaymentMethodDto> PaymentMethods { get; set; } = new();
}

/// <summary>The caller's saved cards.</summary>
public class ListPaymentMethodsEndpoint : IEndpoint<IResult, ListPaymentMethodsRequest, SavedCardService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, SavedCardService service, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(new ListPaymentMethodsRequest(user.BuyerId(), cancellationToken), service);
            })
            .Produces<ListPaymentMethodsResponse>()
            .WithTags("PaymentMethodEndpoints");
    }

    public async Task<IResult> HandleAsync(ListPaymentMethodsRequest request, SavedCardService service)
    {
        var cards = await service.ListAsync(request.BuyerId, request.CancellationToken);
        return Results.Ok(new ListPaymentMethodsResponse(request.CorrelationId())
        {
            PaymentMethods = cards.Select(PaymentMethodDto.From).ToList(),
        });
    }
}

public class DeletePaymentMethodRequest : BaseRequest
{
    public DeletePaymentMethodRequest(int paymentMethodId, string buyerId, CancellationToken cancellationToken)
    {
        PaymentMethodId = paymentMethodId;
        BuyerId = buyerId;
        CancellationToken = cancellationToken;
    }

    public int PaymentMethodId { get; }
    public string BuyerId { get; }
    public CancellationToken CancellationToken { get; }
}

public class DeletePaymentMethodResponse : BaseResponse
{
    public DeletePaymentMethodResponse(Guid correlationId) : base(correlationId) { }
    public int PaymentMethodId { get; set; }
    public string Status { get; set; } = "";
    public string Message { get; set; } = "";
}

/// <summary>
/// Removes one of the caller's saved cards: it is no longer listed nor usable to pay from this moment, and its
/// PayPal vault token is deleted (204). If PayPal could not be reached the card is still removed here (202) and a
/// repeated DELETE retries the vault deletion.
/// </summary>
public class DeletePaymentMethodEndpoint : IEndpoint<IResult, DeletePaymentMethodRequest, SavedCardService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId:int}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int paymentMethodId, ClaimsPrincipal user, SavedCardService service, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(new DeletePaymentMethodRequest(paymentMethodId, user.BuyerId(), cancellationToken), service);
            })
            .Produces(StatusCodes.Status204NoContent)
            .Produces<DeletePaymentMethodResponse>(StatusCodes.Status202Accepted)
            .WithTags("PaymentMethodEndpoints");
    }

    public async Task<IResult> HandleAsync(DeletePaymentMethodRequest request, SavedCardService service)
    {
        var deletedAtProvider = await service.DeleteAsync(request.BuyerId, request.PaymentMethodId, request.CancellationToken);
        if (deletedAtProvider)
            return Results.NoContent();

        return Results.Accepted(value: new DeletePaymentMethodResponse(request.CorrelationId())
        {
            PaymentMethodId = request.PaymentMethodId,
            Status = "RemovedPendingProviderDeletion",
            Message = "The card was removed and can no longer be used. PayPal's copy could not be deleted yet; repeat the DELETE to retry.",
        });
    }
}
