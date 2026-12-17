using System;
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

namespace Microsoft.eShopWeb.PublicApi.OrdersEndpoints;

public class PayOrderEndpoint : IEndpoint<IResult, PayOrderRequest, OrderPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PayOrderRequest request, ClaimsPrincipal user, OrderPaymentService service, CancellationToken cancellationToken) =>
            {
                var result = await service.PayAsync(user.GetBuyerId(), orderId, request, cancellationToken);
                return Results.Ok(result);
            })
            .Produces<OrderResponse>()
            .WithTags("Orders");
    }

    public Task<IResult> HandleAsync(PayOrderRequest request, OrderPaymentService service)
    {
        throw new NotSupportedException("Use the HTTP route.");
    }
}
