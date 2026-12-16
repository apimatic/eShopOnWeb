using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderPaymentEndpoints;

public class MyOrdersEndpoint : IEndpoint<IResult, HttpContext>
{
    private readonly IPaymentService _paymentService;

    public MyOrdersEndpoint(IPaymentService paymentService)
    {
        _paymentService = paymentService;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (HttpContext httpContext, System.Threading.CancellationToken cancellationToken) =>
                await HandleAsync(httpContext))
            .Produces<MyOrdersResponse>()
            .WithTags("OrderPaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(HttpContext httpContext)
    {
        var ownerId = EndpointIdentity.GetCallerId(httpContext);
        var orders = await _paymentService.GetOrdersAsync(ownerId, httpContext.RequestAborted);
        var response = new MyOrdersResponse
        {
            Orders = orders.Select(OrderPaymentMapper.ToOrderDetail).ToList()
        };
        return Results.Ok(response);
    }
}
