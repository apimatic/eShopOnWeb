using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class MyOrdersRequest : BaseRequest
{
    public string Shopper { get; init; } = string.Empty;
}

/// <summary>The caller's orders with their payment state.</summary>
public class MyOrdersEndpoint : IEndpoint<IResult, MyOrdersRequest, IOrderPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, IOrderPaymentService service) =>
            {
                return await HandleAsync(new MyOrdersRequest { Shopper = PaymentResults.Shopper(user) }, service);
            })
            .Produces<System.Collections.Generic.List<OrderView>>()
            .WithTags("PaymentEndpoints");
    }

    public Task<IResult> HandleAsync(MyOrdersRequest request, IOrderPaymentService service) =>
        PaymentResults.RunAsync(async () =>
        {
            return Results.Ok(new { orders = await service.MyOrdersAsync(request.Shopper) });
        });
}
