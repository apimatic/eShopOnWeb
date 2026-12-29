using System.Linq;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;
using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

internal static class PaymentMethodDto
{
    public static object From(SavedPaymentMethod m) => new
    {
        paymentMethodId = m.PaymentMethodId,
        brand = m.Brand,
        lastDigits = m.LastDigits,
        expiry = m.Expiry,
        holderName = m.HolderName,
        description = $"{m.Brand ?? "Card"} ending {m.LastDigits}",
        createdAt = m.CreatedAt,
    };
}

public class SavePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (CardDetailsDto request, ClaimsPrincipal user, HttpContext http, SavedCardService cards) =>
                PaymentApi.RunAsync(http, true, async ct =>
                {
                    var m = await cards.SaveAsync(PaymentApi.BuyerId(user), request.ToInput(), ct);
                    return Results.Json(PaymentMethodDto.From(m), statusCode: 201);
                }))
            .WithTags("PaymentMethodEndpoints");
    }
}

public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (ClaimsPrincipal user, HttpContext http, SavedCardService cards) =>
                PaymentApi.RunAsync(http, false, async ct =>
                    Results.Ok(new { paymentMethods = (await cards.ListAsync(PaymentApi.BuyerId(user), ct)).Select(PaymentMethodDto.From) })))
            .WithTags("PaymentMethodEndpoints");
    }
}

public class DeletePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (string paymentMethodId, ClaimsPrincipal user, HttpContext http, SavedCardService cards) =>
                PaymentApi.RunAsync(http, true, async ct =>
                {
                    await cards.DeleteAsync(PaymentApi.BuyerId(user), paymentMethodId, ct);
                    return Results.Ok(new { paymentMethodId, deleted = true });
                }))
            .WithTags("PaymentMethodEndpoints");
    }
}
