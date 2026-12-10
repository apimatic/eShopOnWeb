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
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>What the shopper may see of a saved card: enough to recognise it, never card details.</summary>
public class PaymentMethodView
{
    public string PaymentMethodId { get; set; } = string.Empty;
    public string? Brand { get; set; }
    public string? Last4 { get; set; }
    public string? Expiry { get; set; }
    public string Description { get; set; } = string.Empty;

    public static PaymentMethodView From(SavedPaymentMethod m) => new()
    {
        PaymentMethodId = m.Id,
        Brand = m.Brand,
        Last4 = m.Last4,
        Expiry = m.Expiry,
        Description = $"{m.Brand ?? "Card"} ending in {m.Last4}" + (m.Expiry is null ? "" : $" (expires {m.Expiry})"),
    };
}

public class SavePaymentMethodRequest : CardInput
{
    /// <summary>Optional. Repeating a request with the same key returns the same saved card.</summary>
    public string? IdempotencyKey { get; set; }
}

public class SavePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                async (SavePaymentMethodRequest request, HttpRequest http, ClaimsPrincipal user, PaymentMethodService service, CancellationToken ct) =>
                {
                    var key = string.IsNullOrWhiteSpace(request.IdempotencyKey) ? http.Headers["Idempotency-Key"].FirstOrDefault() : request.IdempotencyKey;
                    var method = await service.SaveAsync(user.Identity?.Name, request, key, ct);
                    return Results.Created($"api/payment-methods", PaymentMethodView.From(method));
                })
            .Produces<PaymentMethodView>(StatusCodes.Status201Created)
            .WithTags("PaymentMethodEndpoints");
    }
}

public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                async (ClaimsPrincipal user, PaymentMethodService service, CancellationToken ct) =>
                    Results.Ok((await service.ListAsync(user.Identity?.Name, ct)).Select(PaymentMethodView.From).ToList()))
            .Produces<List<PaymentMethodView>>()
            .WithTags("PaymentMethodEndpoints");
    }
}

public class DeletePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                async (string paymentMethodId, ClaimsPrincipal user, PaymentMethodService service, CancellationToken ct) =>
                {
                    await service.DeleteAsync(user.Identity?.Name, paymentMethodId, ct);
                    return Results.NoContent();
                })
            .WithTags("PaymentMethodEndpoints");
    }
}
