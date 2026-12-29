using System.Security.Claims;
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

/// <summary>Saves a card in the PayPal vault for the signed-in shopper. Only a safe description is returned or stored.</summary>
public class SavePaymentMethodEndpoint : IEndpoint<IResult, ShopperCall<SavePaymentMethodRequest>, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SavePaymentMethodRequest request, ClaimsPrincipal user, PaymentService payments) =>
                await PaymentEndpointSupport.RunAsync(() => HandleAsync(new ShopperCall<SavePaymentMethodRequest>(PaymentEndpointSupport.BuyerId(user), request), payments)))
            .Produces<PaymentMethodView>(StatusCodes.Status201Created)
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(ShopperCall<SavePaymentMethodRequest> request, PaymentService payments)
    {
        var card = await payments.SaveCardAsync(request.BuyerId, request.Body, CancellationToken.None);
        return Results.Created($"api/payment-methods/{card.PaymentMethodId}", card);
    }
}

/// <summary>The caller's saved cards.</summary>
public class ListPaymentMethodsEndpoint : IEndpoint<IResult, string, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, PaymentService payments) =>
                await PaymentEndpointSupport.RunAsync(() => HandleAsync(PaymentEndpointSupport.BuyerId(user), payments)))
            .Produces<PaymentMethodView[]>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(string buyerId, PaymentService payments) =>
        Results.Ok(new { paymentMethods = await payments.ListCardsAsync(buyerId, CancellationToken.None) });
}

/// <summary>Removes one of the caller's saved cards.</summary>
public class DeletePaymentMethodEndpoint : IEndpoint<IResult, ShopperCall<string>, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string paymentMethodId, ClaimsPrincipal user, PaymentService payments) =>
                await PaymentEndpointSupport.RunAsync(() => HandleAsync(new ShopperCall<string>(PaymentEndpointSupport.BuyerId(user), paymentMethodId), payments)))
            .Produces(StatusCodes.Status204NoContent)
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(ShopperCall<string> request, PaymentService payments)
    {
        await payments.DeleteCardAsync(request.BuyerId, request.Body, CancellationToken.None);
        return Results.NoContent();
    }
}
