using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class RefundOrderRequest : BaseRequest
{
    internal int OrderId { get; set; }
    internal string Owner { get; set; } = string.Empty;
    /// <summary>Omit to refund everything still refundable.</summary>
    public decimal? Amount { get; set; }
    /// <summary>Caller-supplied key: repeating a request under the same key never refunds twice. The Idempotency-Key header is accepted too.</summary>
    public string? IdempotencyKey { get; set; }
}

/// <summary>Refunds a fulfilled (captured) order, in full or in part, never beyond what was captured.</summary>
public class RefundOrderEndpoint : IEndpoint<IResult, RefundOrderRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundOrderRequest request, ClaimsPrincipal user, [FromHeader(Name = "Idempotency-Key")] string? headerKey, PaymentService service) =>
            {
                request.OrderId = orderId;
                request.Owner = CallerIdentity.Owner(user);
                request.IdempotencyKey ??= headerKey;
                return await HandleAsync(request, service);
            })
            .Produces<RefundView>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(RefundOrderRequest request, PaymentService service) =>
        Results.Ok(await service.RefundAsync(request.OrderId, request.Owner, request.Amount, request.IdempotencyKey));
}
