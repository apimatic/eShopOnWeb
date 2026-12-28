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

public class PayOrderRequest : BaseRequest
{
    internal int OrderId { get; set; }
    internal string Owner { get; set; } = string.Empty;
    public CardInput? Card { get; set; }
    public string? PaymentMethodId { get; set; }
}

/// <summary>Authorizes (holds) the order total on a one-off card or one of the caller's saved cards. Nothing is captured.</summary>
public class PayOrderEndpoint : IEndpoint<IResult, PayOrderRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PayOrderRequest request, ClaimsPrincipal user, PaymentService service) =>
            {
                request.OrderId = orderId;
                request.Owner = CallerIdentity.Owner(user);
                return await HandleAsync(request, service);
            })
            .Produces<OrderView>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(PayOrderRequest request, PaymentService service) =>
        Results.Ok(await service.PayAsync(request.OrderId, request.Owner, request.Card, request.PaymentMethodId));
}
