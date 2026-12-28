using System.Linq;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class SavePaymentMethodRequest : BaseRequest
{
    public string? Name { get; set; }
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public override string ToString() => "SavePaymentMethodRequest(***)";
}

/// <summary>Saves a card (vaulted at PayPal; only brand/last4/expiry are kept here).</summary>
public class SavePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods", [Authorize(AuthenticationSchemes = PaymentHttp.Scheme)] async
            (SavePaymentMethodRequest request, HttpRequest http, ClaimsPrincipal user, SavedCardService svc, ILogger<SavePaymentMethodEndpoint> log) =>
            await PaymentHttp.Run(log, async () =>
            {
                var card = CardParsing.Parse(request.Name, request.Number, request.Expiry, request.SecurityCode);
                var saved = await svc.SaveAsync(PaymentHttp.ShopperId(user), card, http.Headers["Idempotency-Key"].FirstOrDefault());
                return Results.Created($"api/payment-methods", new { paymentMethodId = saved.PaymentMethodId, brand = saved.Brand, last4 = saved.Last4, expiry = saved.Expiry });
            }))
            .WithTags("PaymentMethodEndpoints");
    }
}

public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods", [Authorize(AuthenticationSchemes = PaymentHttp.Scheme)] async
            (ClaimsPrincipal user, SavedCardService svc, ILogger<ListPaymentMethodsEndpoint> log) =>
            await PaymentHttp.Run(log, async () =>
            {
                var cards = await svc.ListAsync(PaymentHttp.ShopperId(user));
                return Results.Ok(new { paymentMethods = cards.Select(c => new { paymentMethodId = c.PaymentMethodId, brand = c.Brand, last4 = c.Last4, expiry = c.Expiry }) });
            }))
            .WithTags("PaymentMethodEndpoints");
    }
}

public class DeletePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}", [Authorize(AuthenticationSchemes = PaymentHttp.Scheme)] async
            (string paymentMethodId, ClaimsPrincipal user, SavedCardService svc, ILogger<DeletePaymentMethodEndpoint> log) =>
            await PaymentHttp.Run(log, async () =>
            {
                await svc.DeleteAsync(PaymentHttp.ShopperId(user), paymentMethodId);
                return Results.NoContent();
            }))
            .WithTags("PaymentMethodEndpoints");
    }
}
