using System;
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
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>Authorizes (holds, does not capture) the order total with a one-off card or a saved card.</summary>
public class PayOrderEndpoint : IEndpoint
{
    public record PayRequest(CardInput? Card, string? PaymentMethodId);

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PayRequest request, ClaimsPrincipal user, OrderPaymentService service, CancellationToken ct) =>
                Results.Ok(await service.PayAsync(orderId, EndpointUser.Buyer(user), new PayInput(request.Card, request.PaymentMethodId), ct)))
            .Produces<OrderView>()
            .WithTags("PaymentEndpoints");
    }
}
