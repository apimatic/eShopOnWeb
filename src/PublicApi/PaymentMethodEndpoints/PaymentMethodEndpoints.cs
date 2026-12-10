using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.PublicApi.OrderEndpoints;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodEndpoints;

/// <summary>A saved card, described safely: brand, last digits and expiry only.</summary>
public class PaymentMethodDto
{
    public int PaymentMethodId { get; set; }
    public string? Brand { get; set; }
    public string? LastDigits { get; set; }
    public string? Expiry { get; set; }
    public string? Alias { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    public static PaymentMethodDto From(PaymentMethod p) => new()
    {
        PaymentMethodId = p.Id,
        Brand = p.CardBrand,
        LastDigits = p.Last4,
        Expiry = p.Expiry,
        Alias = p.Alias,
        CreatedAt = p.CreatedAt,
    };
}

public class CreatePaymentMethodRequest : BaseRequest
{
    public CardInput? Card { get; set; }
    /// <summary>Optional label, e.g. "work card".</summary>
    public string? Alias { get; set; }

    internal string BuyerId { get; set; } = string.Empty;
    internal string? IdempotencyKey { get; set; }
    internal CancellationToken CancellationToken { get; set; }

    public override string ToString() => "CreatePaymentMethodRequest { Card = redacted }";
}

public class CreatePaymentMethodResponse : BaseResponse
{
    public CreatePaymentMethodResponse(Guid correlationId) : base(correlationId) { }

    public CreatePaymentMethodResponse() { }

    public int PaymentMethodId { get; set; }
    public string? Brand { get; set; }
    public string? LastDigits { get; set; }
    public string? Expiry { get; set; }
    public string? Alias { get; set; }
}

public class ListPaymentMethodsResponse : BaseResponse
{
    public ListPaymentMethodsResponse(Guid correlationId) : base(correlationId) { }

    public ListPaymentMethodsResponse() { }

    public List<PaymentMethodDto> PaymentMethods { get; set; } = new();
}

public class PaymentMethodQuery : BaseRequest
{
    public PaymentMethodQuery(string buyerId, int paymentMethodId, CancellationToken cancellationToken)
    {
        BuyerId = buyerId;
        PaymentMethodId = paymentMethodId;
        CancellationToken = cancellationToken;
    }

    public string BuyerId { get; }
    public int PaymentMethodId { get; }
    public CancellationToken CancellationToken { get; }
}

/// <summary>Saves a card for the caller in the PayPal vault. Optional Idempotency-Key header makes a repeat return the same card.</summary>
public class CreatePaymentMethodEndpoint : IEndpoint<IResult, CreatePaymentMethodRequest, SavedCardService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreatePaymentMethodRequest request, [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
                ClaimsPrincipal user, SavedCardService service, CancellationToken ct) =>
            {
                request.BuyerId = PaymentResults.BuyerId(user);
                request.IdempotencyKey = string.IsNullOrWhiteSpace(idempotencyKey) ? null : idempotencyKey.Trim();
                request.CancellationToken = ct;
                return await HandleAsync(request, service);
            })
            .Produces<CreatePaymentMethodResponse>(StatusCodes.Status201Created)
            .WithTags("PaymentMethodEndpoints");
    }

    public async Task<IResult> HandleAsync(CreatePaymentMethodRequest request, SavedCardService service)
    {
        if (request.Card is null) throw new PaymentValidationException("'card' is required.");
        var (method, created) = await service.SaveCardAsync(request.BuyerId, request.Card.ToCardDetails(), request.Alias,
            request.IdempotencyKey, request.CancellationToken);
        var response = new CreatePaymentMethodResponse(request.CorrelationId())
        {
            PaymentMethodId = method.Id,
            Brand = method.CardBrand,
            LastDigits = method.Last4,
            Expiry = method.Expiry,
            Alias = method.Alias,
        };
        return created ? Results.Created($"api/payment-methods/{method.Id}", response) : Results.Ok(response);
    }
}

/// <summary>The caller's saved cards.</summary>
public class ListPaymentMethodsEndpoint : IEndpoint<IResult, PaymentMethodQuery, SavedCardService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, SavedCardService service, CancellationToken ct) =>
            {
                return await HandleAsync(new PaymentMethodQuery(PaymentResults.BuyerId(user), 0, ct), service);
            })
            .Produces<ListPaymentMethodsResponse>()
            .WithTags("PaymentMethodEndpoints");
    }

    public async Task<IResult> HandleAsync(PaymentMethodQuery request, SavedCardService service)
    {
        var methods = await service.ListAsync(request.BuyerId, request.CancellationToken);
        return Results.Ok(new ListPaymentMethodsResponse(request.CorrelationId())
        {
            PaymentMethods = methods.Select(PaymentMethodDto.From).ToList(),
        });
    }
}

/// <summary>Removes one of the caller's saved cards (from the PayPal vault too). It can no longer be listed or used to pay.</summary>
public class DeletePaymentMethodEndpoint : IEndpoint<IResult, PaymentMethodQuery, SavedCardService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId:int}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int paymentMethodId, ClaimsPrincipal user, SavedCardService service, CancellationToken ct) =>
            {
                return await HandleAsync(new PaymentMethodQuery(PaymentResults.BuyerId(user), paymentMethodId, ct), service);
            })
            .Produces(StatusCodes.Status204NoContent)
            .WithTags("PaymentMethodEndpoints");
    }

    public async Task<IResult> HandleAsync(PaymentMethodQuery request, SavedCardService service)
    {
        var outcome = await service.DeleteAsync(request.BuyerId, request.PaymentMethodId, request.CancellationToken);
        return outcome == DeleteCardOutcome.Deleted
            ? Results.NoContent()
            : Results.Json(new
            {
                paymentMethodId = request.PaymentMethodId,
                status = "Deleting",
                message = "The card is disabled and no longer usable; PayPal has not confirmed the vault deletion yet. Repeat the DELETE to settle it.",
            }, statusCode: StatusCodes.Status202Accepted);
    }
}
