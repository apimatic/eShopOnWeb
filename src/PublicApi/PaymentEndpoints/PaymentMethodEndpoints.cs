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

public record SavePaymentMethodRequest(string User, CardInput? Card, CancellationToken Ct);
public record ListPaymentMethodsRequest(string User, CancellationToken Ct);
public record DeletePaymentMethodRequest(string User, int PaymentMethodId, CancellationToken Ct);

/// <summary>Saves a card (vaults it at PayPal). The response never carries full card details.</summary>
public class SavePaymentMethodEndpoint : IEndpoint<IResult, SavePaymentMethodRequest, PaymentMethodService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, CardInput? card, PaymentMethodService svc, CancellationToken ct) =>
                await HandleAsync(new SavePaymentMethodRequest(EndpointSupport.UserName(user), card, ct), svc))
            .Produces<PaymentMethodView>().WithTags("PaymentMethodEndpoints");
    }

    public async Task<IResult> HandleAsync(SavePaymentMethodRequest r, PaymentMethodService svc)
    {
        var v = await svc.Save(r.User, r.Card, r.Ct);
        return Results.Created($"/api/payment-methods", new
        {
            paymentMethodId = v.PaymentMethodId, brand = v.Brand, last4 = v.Last4, expiry = v.Expiry, description = v.Description, createdAt = v.CreatedAt
        });
    }
}

/// <summary>The caller's saved cards.</summary>
public class ListPaymentMethodsEndpoint : IEndpoint<IResult, ListPaymentMethodsRequest, PaymentMethodService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, PaymentMethodService svc, CancellationToken ct) =>
                await HandleAsync(new ListPaymentMethodsRequest(EndpointSupport.UserName(user), ct), svc))
            .WithTags("PaymentMethodEndpoints");
    }

    public async Task<IResult> HandleAsync(ListPaymentMethodsRequest r, PaymentMethodService svc) =>
        Results.Ok(new { paymentMethods = await svc.List(r.User, r.Ct) });
}

/// <summary>Removes a saved card (also deleted at PayPal).</summary>
public class DeletePaymentMethodEndpoint : IEndpoint<IResult, DeletePaymentMethodRequest, PaymentMethodService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, int paymentMethodId, PaymentMethodService svc, CancellationToken ct) =>
                await HandleAsync(new DeletePaymentMethodRequest(EndpointSupport.UserName(user), paymentMethodId, ct), svc))
            .WithTags("PaymentMethodEndpoints");
    }

    public async Task<IResult> HandleAsync(DeletePaymentMethodRequest r, PaymentMethodService svc)
    {
        await svc.Delete(r.User, r.PaymentMethodId, r.Ct);
        return Results.NoContent();
    }
}
