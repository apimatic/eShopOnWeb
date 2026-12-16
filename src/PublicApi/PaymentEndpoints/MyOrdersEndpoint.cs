using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class MyOrdersEndpoint : IEndpoint<IResult, MyOrdersRequest, HttpContext>
{
    private readonly PaymentService _paymentService;

    public MyOrdersEndpoint(PaymentService paymentService)
    {
        _paymentService = paymentService;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext) =>
            {
                return await HandleAsync(new MyOrdersRequest(), httpContext);
            })
            .Produces<object>()
            .WithTags("OrderEndpoints");
    }

    public Task<IResult> HandleAsync(MyOrdersRequest request, HttpContext httpContext)
    {
        return PaymentEndpointResults.RunAsync(async () =>
        {
            var buyerId = PaymentRequestMapper.GetBuyerId(httpContext);
            var orders = await _paymentService.GetMyOrdersAsync(buyerId, httpContext.RequestAborted);
            return Results.Ok(new { orders, count = orders.Count });
        });
    }
}
