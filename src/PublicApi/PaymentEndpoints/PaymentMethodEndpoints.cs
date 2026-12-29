using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class SavePaymentMethodRequest : BaseRequest
{
    public string? CardholderName { get; set; }
    public string? Number { get; set; }
    public int ExpiryMonth { get; set; }
    public int ExpiryYear { get; set; }
    public string? SecurityCode { get; set; }
    [JsonIgnore] public string BuyerId { get; set; } = string.Empty;

    public override string ToString() => "SavePaymentMethodRequest(redacted)";
}

public class PaymentMethodResponse : BaseResponse
{
    public PaymentMethodResponse() { }
    public PaymentMethodResponse(System.Guid correlationId) : base(correlationId) { }
    public Guid PaymentMethodId { get; set; }
    public PaymentMethodView? PaymentMethod { get; set; }
    public string? Brand { get; set; }
    public string? Last4 { get; set; }
    public string? Expiry { get; set; }
    public string? Description { get; set; }
}

/// <summary>Saves a card for the signed-in shopper (vaulted at PayPal; only a safe description is kept here).</summary>
public class SavePaymentMethodEndpoint : IEndpoint<IResult, SavePaymentMethodRequest, SavedCardService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SavePaymentMethodRequest request, ClaimsPrincipal user, SavedCardService service) =>
            {
                request.BuyerId = user.BuyerId();
                return await HandleAsync(request, service);
            })
            .Produces<PaymentMethodResponse>(StatusCodes.Status201Created)
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(SavePaymentMethodRequest request, SavedCardService service)
    {
        var card = new PaymentCard
        {
            CardholderName = request.CardholderName, Number = request.Number, ExpiryMonth = request.ExpiryMonth,
            ExpiryYear = request.ExpiryYear, SecurityCode = request.SecurityCode
        };
        var view = await service.SaveAsync(request.BuyerId, card, CancellationToken.None);
        return Results.Created($"api/payment-methods", new PaymentMethodResponse(request.CorrelationId())
        {
            PaymentMethodId = view.PaymentMethodId, PaymentMethod = view, Brand = view.Brand, Last4 = view.Last4, Expiry = view.Expiry, Description = view.Description
        });
    }
}

public class ListPaymentMethodsRequest : BaseRequest
{
    public string BuyerId { get; set; } = string.Empty;
}

public class ListPaymentMethodsResponse : BaseResponse
{
    public ListPaymentMethodsResponse() { }
    public ListPaymentMethodsResponse(System.Guid correlationId) : base(correlationId) { }
    public IReadOnlyList<PaymentMethodView> PaymentMethods { get; set; } = new List<PaymentMethodView>();
}

/// <summary>The caller's saved cards.</summary>
public class ListPaymentMethodsEndpoint : IEndpoint<IResult, ListPaymentMethodsRequest, SavedCardService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, SavedCardService service) =>
                await HandleAsync(new ListPaymentMethodsRequest { BuyerId = user.BuyerId() }, service))
            .Produces<ListPaymentMethodsResponse>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(ListPaymentMethodsRequest request, SavedCardService service) =>
        Results.Ok(new ListPaymentMethodsResponse(request.CorrelationId()) { PaymentMethods = await service.ListAsync(request.BuyerId, CancellationToken.None) });
}

public class DeletePaymentMethodRequest : BaseRequest
{
    public Guid PaymentMethodId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
}

/// <summary>Removes one of the caller's saved cards; it can no longer be used to pay.</summary>
public class DeletePaymentMethodEndpoint : IEndpoint<IResult, DeletePaymentMethodRequest, SavedCardService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId:guid}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (Guid paymentMethodId, ClaimsPrincipal user, SavedCardService service) =>
                await HandleAsync(new DeletePaymentMethodRequest { PaymentMethodId = paymentMethodId, BuyerId = user.BuyerId() }, service))
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(DeletePaymentMethodRequest request, SavedCardService service)
    {
        await service.DeleteAsync(request.BuyerId, request.PaymentMethodId, CancellationToken.None);
        return Results.NoContent();
    }
}
