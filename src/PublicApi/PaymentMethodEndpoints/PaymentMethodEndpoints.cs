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
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.PublicApi.OrderEndpoints;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodEndpoints;

/// <summary>A saved card, described only well enough for the shopper to recognise it.</summary>
public class PaymentMethodDto
{
    public int PaymentMethodId { get; set; }
    public string Type { get; set; } = "card";
    public string? Brand { get; set; }
    public string? LastDigits { get; set; }

    /// <summary>YYYY-MM.</summary>
    public string? Expiry { get; set; }
    public string? Alias { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    public static PaymentMethodDto From(PaymentMethod paymentMethod) => new()
    {
        PaymentMethodId = paymentMethod.Id,
        Brand = paymentMethod.Brand,
        LastDigits = paymentMethod.Last4,
        Expiry = paymentMethod.Expiry,
        Alias = paymentMethod.Alias,
        CreatedAt = paymentMethod.CreatedAt,
    };
}

public class SavePaymentMethodBody
{
    public CardBody? Card { get; set; }

    /// <summary>Optional label, e.g. "Work Visa".</summary>
    public string? Alias { get; set; }
}

public class SavePaymentMethodRequest : BaseRequest
{
    public SavePaymentMethodRequest(string buyerId, SavePaymentMethodBody body, CancellationToken cancellationToken)
    {
        BuyerId = buyerId;
        Body = body;
        CancellationToken = cancellationToken;
    }

    public string BuyerId { get; }
    public SavePaymentMethodBody Body { get; }
    public CancellationToken CancellationToken { get; }
}

public class PaymentMethodRequest : BaseRequest
{
    public PaymentMethodRequest(string buyerId, int paymentMethodId, CancellationToken cancellationToken)
    {
        BuyerId = buyerId;
        PaymentMethodId = paymentMethodId;
        CancellationToken = cancellationToken;
    }

    public string BuyerId { get; }
    public int PaymentMethodId { get; }
    public CancellationToken CancellationToken { get; }
}

public class SavePaymentMethodResponse : BaseResponse
{
    public SavePaymentMethodResponse(Guid correlationId, PaymentMethodDto paymentMethod) : base(correlationId)
    {
        PaymentMethod = paymentMethod;
        PaymentMethodId = paymentMethod.PaymentMethodId;
    }

    public SavePaymentMethodResponse()
    {
    }

    public int PaymentMethodId { get; set; }
    public PaymentMethodDto PaymentMethod { get; set; } = new();
}

public class ListPaymentMethodsResponse : BaseResponse
{
    public ListPaymentMethodsResponse(Guid correlationId) : base(correlationId)
    {
    }

    public ListPaymentMethodsResponse()
    {
    }

    public List<PaymentMethodDto> PaymentMethods { get; set; } = new();
}

/// <summary>Saves a card (vaulted at PayPal) for the caller.</summary>
public class SavePaymentMethodEndpoint : IEndpoint<IResult, SavePaymentMethodRequest, SavedCardService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SavePaymentMethodBody body, ClaimsPrincipal user, SavedCardService cards, HttpContext context) =>
            {
                return await HandleAsync(new SavePaymentMethodRequest(user.GetBuyerId(), body, context.RequestAborted), cards);
            })
            .Produces<SavePaymentMethodResponse>(StatusCodes.Status201Created)
            .WithTags("PaymentMethodEndpoints");
    }

    public async Task<IResult> HandleAsync(SavePaymentMethodRequest request, SavedCardService cards)
    {
        if (request.Body.Card is null)
        {
            throw PaymentException.Invalid("card is required.");
        }

        var saved = await cards.SaveAsync(request.BuyerId, request.Body.Card.ToCardDetails(), request.Body.Alias?.Trim(), request.CancellationToken);
        var dto = PaymentMethodDto.From(saved);
        return Results.Created($"api/payment-methods/{dto.PaymentMethodId}", new SavePaymentMethodResponse(request.CorrelationId(), dto));
    }
}

/// <summary>The caller's saved cards.</summary>
public class ListPaymentMethodsEndpoint : IEndpoint<IResult, PaymentMethodRequest, SavedCardService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, SavedCardService cards, HttpContext context) =>
            {
                return await HandleAsync(new PaymentMethodRequest(user.GetBuyerId(), 0, context.RequestAborted), cards);
            })
            .Produces<ListPaymentMethodsResponse>()
            .WithTags("PaymentMethodEndpoints");
    }

    public async Task<IResult> HandleAsync(PaymentMethodRequest request, SavedCardService cards)
    {
        var list = await cards.ListAsync(request.BuyerId, request.CancellationToken);
        return Results.Ok(new ListPaymentMethodsResponse(request.CorrelationId())
        {
            PaymentMethods = list.Select(PaymentMethodDto.From).ToList(),
        });
    }
}

/// <summary>Removes one of the caller's saved cards (from PayPal's vault and from the app).</summary>
public class DeletePaymentMethodEndpoint : IEndpoint<IResult, PaymentMethodRequest, SavedCardService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId:int}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int paymentMethodId, ClaimsPrincipal user, SavedCardService cards, HttpContext context) =>
            {
                return await HandleAsync(new PaymentMethodRequest(user.GetBuyerId(), paymentMethodId, context.RequestAborted), cards);
            })
            .Produces(StatusCodes.Status204NoContent)
            .WithTags("PaymentMethodEndpoints");
    }

    public async Task<IResult> HandleAsync(PaymentMethodRequest request, SavedCardService cards)
    {
        await cards.DeleteAsync(request.BuyerId, request.PaymentMethodId, request.CancellationToken);
        return Results.NoContent();
    }
}
