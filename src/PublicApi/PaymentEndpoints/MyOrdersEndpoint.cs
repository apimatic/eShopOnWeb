using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Services;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class MyOrdersEndpoint : IEndpoint<IResult, MyOrdersEndpoint.MyOrdersRequest, PayPalPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PayPalPaymentService service) =>
            {
                return await HandleAsync(new MyOrdersRequest(), service);
            })
            .Produces<MyOrdersResponse>()
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(MyOrdersRequest request, PayPalPaymentService service)
    {
        var views = await service.GetMyOrdersAsync(System.Threading.CancellationToken.None);
        var response = new MyOrdersResponse
        {
            Orders = views.Select(v => OrderResponseMapper.Map(v, service.CurrencyCode)).ToList()
        };
        return Results.Ok(response);
    }

    public class MyOrdersRequest : BaseRequest
    {
    }

    public class MyOrdersResponse : BaseResponse
    {
        public List<OrderResponse> Orders { get; set; } = new();
    }
}
