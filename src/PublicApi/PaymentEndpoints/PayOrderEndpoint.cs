using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class PayOrderRequest
{
    /// <summary>One-off card payment.</summary>
    public CardInput? Card { get; set; }
    /// <summary>Or the id of one of the shopper's saved cards.</summary>
    public string? PaymentMethodId { get; set; }
}

/// <summary>Authorizes (holds) the order total with PayPal; nothing is captured yet.</summary>
public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PayOrderRequest request, ClaimsPrincipal user, OrderPaymentService service) =>
                Results.Ok(await service.PayAsync(Caller.BuyerId(user), orderId, request.Card, request.PaymentMethodId)))
            .Produces<OrderView>()
            .WithTags("PaymentEndpoints");
    }
}
