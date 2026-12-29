using System;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;
using static Microsoft.eShopWeb.PublicApi.PaymentEndpoints.PaymentEndpointSupport;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>Saves a card for the signed-in shopper (vaulted at PayPal; only a safe description is kept here).</summary>
public class SavePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = Jwt)] (SavePaymentMethodRequest request, ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
                Run(async () => Results.Ok(await svc.SavePaymentMethodAsync(BuyerId(user), request, ct))))
            .WithTags("PaymentMethodEndpoints");
}

/// <summary>The caller's saved cards.</summary>
public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = Jwt)] (ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
                Run(async () => Results.Ok(await svc.ListPaymentMethodsAsync(BuyerId(user), ct))))
            .WithTags("PaymentMethodEndpoints");
}

/// <summary>Removes one of the caller's saved cards.</summary>
public class DeletePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapDelete("api/payment-methods/{paymentMethodId:guid}",
            [Authorize(AuthenticationSchemes = Jwt)] (Guid paymentMethodId, ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
                Run(async () =>
                {
                    await svc.DeletePaymentMethodAsync(BuyerId(user), paymentMethodId, ct);
                    return Results.NoContent();
                }))
            .WithTags("PaymentMethodEndpoints");
}
