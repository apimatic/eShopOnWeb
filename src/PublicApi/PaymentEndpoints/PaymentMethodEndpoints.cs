using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>POST /api/payment-methods - save a card (vault it at PayPal); only a safe description comes back.</summary>
public class SavePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SaveCardRequest request, ClaimsPrincipal user, PaymentService payments) =>
            {
                var saved = await payments.SaveCardAsync(Caller.Owner(user), request);
                return Results.Created($"api/payment-methods", saved);
            })
            .Produces<PaymentMethodInfo>(201)
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>GET /api/payment-methods - the caller's saved cards.</summary>
public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, PaymentService payments, CancellationToken ct) =>
                Results.Ok(await payments.ListCardsAsync(Caller.Owner(user), ct)))
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>DELETE /api/payment-methods/{paymentMethodId} - remove a saved card.</summary>
public class DeletePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string paymentMethodId, ClaimsPrincipal user, PaymentService payments) =>
            {
                await payments.DeleteCardAsync(Caller.Owner(user), paymentMethodId);
                return Results.NoContent();
            })
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>GET /api/reconciliation?from&amp;to - operator: PayPal's transactions lined up against eShop orders.</summary>
public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, PaymentService payments, CancellationToken ct) =>
            {
                // A '+' in an offset arrives as a space in a query string.
                static bool TryParse(string? s, out System.DateTimeOffset t) =>
                    System.DateTimeOffset.TryParse(s?.Trim().Replace(' ', '+'), System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AssumeUniversal, out t);
                if (!TryParse(from, out var f) || !TryParse(to, out var t))
                    throw new PaymentException(400, "INVALID_RANGE", "'from' and 'to' must be ISO-8601 date-times.");
                return Results.Ok(await payments.ReconcileAsync(f, t, ct));
            })
            .Produces<ReconciliationReport>()
            .WithTags("PaymentEndpoints");
    }
}
