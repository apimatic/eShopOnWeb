using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>Saves a card in PayPal's vault for the signed-in shopper.</summary>
public class SavePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SavePaymentMethodRequest request, ClaimsPrincipal user, PaymentMethodService service, ILogger<SavePaymentMethodEndpoint> logger) =>
                await PaymentEndpointHelpers.ExecuteAsync(user, logger, async buyer =>
                {
                    var dto = await service.SaveAsync(buyer, request.Card, request.IdempotencyKey);
                    return Results.Created($"api/payment-methods/{dto.PaymentMethodId}", dto);
                }))
            .Produces<PaymentMethodDto>(StatusCodes.Status201Created)
            .WithTags("PaymentMethodEndpoints");
    }
}

public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, PaymentMethodService service, ILogger<ListPaymentMethodsEndpoint> logger) =>
                await PaymentEndpointHelpers.ExecuteAsync(user, logger, async buyer =>
                    Results.Ok(new { paymentMethods = await service.ListAsync(buyer) })))
            .WithTags("PaymentMethodEndpoints");
    }
}

public class DeletePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string paymentMethodId, ClaimsPrincipal user, PaymentMethodService service, ILogger<DeletePaymentMethodEndpoint> logger) =>
                await PaymentEndpointHelpers.ExecuteAsync(user, logger, async buyer =>
                    await service.DeleteAsync(buyer, paymentMethodId)
                        ? Results.Ok(new { paymentMethodId, deleted = true })
                        : Results.NotFound()))
            .WithTags("PaymentMethodEndpoints");
    }
}
