using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class SavePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SavePaymentMethodRequest request, HttpContext httpContext, IPaymentMethodService paymentMethodService, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(request, httpContext, paymentMethodService, cancellationToken);
            })
            .Produces<SavePaymentMethodResponse>(StatusCodes.Status201Created)
            .WithTags("PaymentMethodEndpoints");
    }

    public async Task<IResult> HandleAsync(
        SavePaymentMethodRequest request,
        HttpContext httpContext,
        IPaymentMethodService paymentMethodService,
        CancellationToken cancellationToken)
    {
        var username = PaymentEndpointHelpers.GetUsername(httpContext);
        CardDetailsInput? card;
        if (request.Card is not null)
        {
            card = PaymentEndpointHelpers.BuildCard(
                request.Card.Number ?? request.Card.CardNumber,
                request.Card.Expiry ?? request.Card.ExpiryDate,
                request.Card.Cvv ?? request.Card.Cvc ?? request.Card.SecurityCode,
                request.Card.Name ?? request.Card.CardholderName,
                request.Card.Brand ?? request.Brand,
                request.Card.BillingAddress ?? request.BillingAddress);
        }
        else
        {
            card = PaymentEndpointHelpers.BuildCard(
                request.Number ?? request.CardNumber,
                request.Expiry ?? request.ExpiryDate,
                request.Cvv ?? request.Cvc ?? request.SecurityCode,
                request.Name ?? request.CardholderName,
                request.Brand,
                request.BillingAddress);
        }

        if (card is null)
        {
            throw new ApplicationCore.Exceptions.PaymentException(400, "Card details are required.", "missing_card");
        }

        var saved = await paymentMethodService.SaveCardAsync(username, card, cancellationToken);
        var response = new SavePaymentMethodResponse
        {
            PaymentMethodId = saved.Id,
            Brand = saved.Brand,
            Last4 = saved.Last4,
            Expiry = saved.Expiry,
            CardholderName = saved.CardholderName,
            CreatedAt = saved.CreatedAt
        };
        return Results.Created($"api/payment-methods/{saved.Id}", response);
    }
}

public class SavePaymentMethodRequest : BaseRequest
{
    public PayCardRequest? Card { get; set; }
    public string? CardNumber { get; set; }
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public string? ExpiryDate { get; set; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public string? SecurityCode { get; set; }
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public string? Brand { get; set; }
    public BillingAddressRequest? BillingAddress { get; set; }
}

public class SavePaymentMethodResponse : BaseResponse
{
    public int PaymentMethodId { get; set; }
    public string? Brand { get; set; }
    public string? Last4 { get; set; }
    public string? Expiry { get; set; }
    public string? CardholderName { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext, IPaymentMethodService paymentMethodService, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(httpContext, paymentMethodService, cancellationToken);
            })
            .Produces<ListPaymentMethodsResponse>()
            .WithTags("PaymentMethodEndpoints");
    }

    public async Task<IResult> HandleAsync(
        HttpContext httpContext,
        IPaymentMethodService paymentMethodService,
        CancellationToken cancellationToken)
    {
        var username = PaymentEndpointHelpers.GetUsername(httpContext);
        var cards = await paymentMethodService.GetCardsAsync(username, cancellationToken);
        var response = new ListPaymentMethodsResponse
        {
            PaymentMethods = cards.Select(ToDto).ToList()
        };
        return Results.Ok(response);
    }

    private static PaymentMethodDto ToDto(SavedPaymentMethod saved) => new()
    {
        PaymentMethodId = saved.Id,
        Brand = saved.Brand,
        Last4 = saved.Last4,
        Expiry = saved.Expiry,
        CardholderName = saved.CardholderName,
        CreatedAt = saved.CreatedAt
    };
}

public class ListPaymentMethodsResponse : BaseResponse
{
    public List<PaymentMethodDto> PaymentMethods { get; set; } = new();
}

public class PaymentMethodDto
{
    public int PaymentMethodId { get; set; }
    public string? Brand { get; set; }
    public string? Last4 { get; set; }
    public string? Expiry { get; set; }
    public string? CardholderName { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class DeletePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int paymentMethodId, HttpContext httpContext, IPaymentMethodService paymentMethodService, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(paymentMethodId, httpContext, paymentMethodService, cancellationToken);
            })
            .Produces<DeletePaymentMethodResponse>()
            .WithTags("PaymentMethodEndpoints");
    }

    public async Task<IResult> HandleAsync(
        int paymentMethodId,
        HttpContext httpContext,
        IPaymentMethodService paymentMethodService,
        CancellationToken cancellationToken)
    {
        var username = PaymentEndpointHelpers.GetUsername(httpContext);
        await paymentMethodService.DeleteCardAsync(username, paymentMethodId, cancellationToken);
        return Results.Ok(new DeletePaymentMethodResponse
        {
            PaymentMethodId = paymentMethodId,
            Deleted = true
        });
    }
}

public class DeletePaymentMethodResponse : BaseResponse
{
    public int PaymentMethodId { get; set; }
    public bool Deleted { get; set; }
}
