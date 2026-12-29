using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class SaveCardRequest : CallerRequest
{
    public CardDto? Card { get; set; }
}

/// <summary>POST /api/payment-methods — vault a card at PayPal for the signed-in shopper.</summary>
public class SavePaymentMethodEndpoint : IEndpoint<IResult, SaveCardRequest, PaymentService>
{
    private readonly ILogger<SavePaymentMethodEndpoint> _logger;
    public SavePaymentMethodEndpoint(ILogger<SavePaymentMethodEndpoint> logger) => _logger = logger;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        // The body is the card itself, flat: { number, expiry, securityCode, name, billingAddress }.
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CardDto card, ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
            {
                if (CallerRequest.NameOf(user) is not { } name) return PaymentApi.Unauthorized();
                return await HandleAsync(new SaveCardRequest { Buyer = name, Ct = ct, Card = card }, svc);
            })
            .Produces<SavedCardView>(StatusCodes.Status201Created)
            .WithTags("PaymentEndpoints");
    }

    public Task<IResult> HandleAsync(SaveCardRequest request, PaymentService svc) =>
        PaymentApi.Run(_logger, () => svc.SaveCardAsync(request.Buyer, request.Card, request.Ct), StatusCodes.Status201Created);
}

public class ListCardsRequest : CallerRequest { }

/// <summary>GET /api/payment-methods — the caller's saved cards.</summary>
public class ListPaymentMethodsEndpoint : IEndpoint<IResult, ListCardsRequest, PaymentService>
{
    private readonly ILogger<ListPaymentMethodsEndpoint> _logger;
    public ListPaymentMethodsEndpoint(ILogger<ListPaymentMethodsEndpoint> logger) => _logger = logger;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
            {
                if (CallerRequest.NameOf(user) is not { } name) return PaymentApi.Unauthorized();
                return await HandleAsync(new ListCardsRequest { Buyer = name, Ct = ct }, svc);
            })
            .Produces<IReadOnlyList<SavedCardView>>()
            .WithTags("PaymentEndpoints");
    }

    public Task<IResult> HandleAsync(ListCardsRequest request, PaymentService svc) =>
        PaymentApi.Run(_logger, () => svc.ListCardsAsync(request.Buyer, request.Ct));
}

public class DeleteCardRequest : CallerRequest
{
    public string PaymentMethodId { get; set; } = string.Empty;
}

/// <summary>DELETE /api/payment-methods/{paymentMethodId} — remove a saved card (also from the PayPal vault).</summary>
public class DeletePaymentMethodEndpoint : IEndpoint<IResult, DeleteCardRequest, PaymentService>
{
    private readonly ILogger<DeletePaymentMethodEndpoint> _logger;
    public DeletePaymentMethodEndpoint(ILogger<DeletePaymentMethodEndpoint> logger) => _logger = logger;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string paymentMethodId, ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
            {
                if (CallerRequest.NameOf(user) is not { } name) return PaymentApi.Unauthorized();
                return await HandleAsync(new DeleteCardRequest { Buyer = name, Ct = ct, PaymentMethodId = paymentMethodId }, svc);
            })
            .Produces(StatusCodes.Status204NoContent)
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(DeleteCardRequest request, PaymentService svc)
    {
        var id = PaymentApi.ParseId(request.PaymentMethodId);
        if (id is null) return Results.Json(new { error = "payment_method_not_found", message = "Saved card not found." }, statusCode: 404);
        var result = await PaymentApi.Run(_logger, async () => { await svc.DeleteCardAsync(request.Buyer, id.Value, request.Ct); return new { deleted = true, paymentMethodId = request.PaymentMethodId }; });
        return result;
    }
}
