using System.Linq;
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

public class MyOrdersEndpoint : IEndpoint<IResult, MyOrdersRequest, OrderPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, OrderPaymentService service) =>
            {
                return await HandleAsync(new MyOrdersRequest { BuyerId = user.GetCallerId() }, service);
            })
            .Produces<MyOrdersResponse>()
            .WithTags("OrderPayments");
    }

    public async Task<IResult> HandleAsync(MyOrdersRequest request, OrderPaymentService service)
    {
        var orders = await service.GetOrdersForBuyerAsync(request.BuyerId!);
        var response = new MyOrdersResponse
        {
            Orders = orders.Select(PaymentDtoMapper.ToOrderDto).ToList()
        };
        return Results.Ok(response);
    }
}
