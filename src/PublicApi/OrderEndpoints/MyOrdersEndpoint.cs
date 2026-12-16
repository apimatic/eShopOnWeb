using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class MyOrdersRequest : BaseRequest
{
}

public class MyOrdersEndpoint : IEndpoint<IResult, MyOrdersRequest, IPaymentService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public MyOrdersEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (IPaymentService paymentService) =>
            {
                return await HandleAsync(new MyOrdersRequest(), paymentService);
            })
            .Produces(StatusCodes.Status200OK)
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(MyOrdersRequest request, IPaymentService paymentService)
    {
        var shopperId = PaymentApiMapper.GetShopperId(_httpContextAccessor.HttpContext);
        var orders = await paymentService.GetOrdersAsync(shopperId);
        var responseOrders = new System.Collections.Generic.List<object>();
        foreach (var order in orders)
        {
            var refunds = await paymentService.GetRefundsAsync(order.Id);
            responseOrders.Add(PaymentApiMapper.ToOrder(order, refunds));
        }

        return Results.Ok(new
        {
            orders = responseOrders,
            count = responseOrders.Count
        });
    }
}
