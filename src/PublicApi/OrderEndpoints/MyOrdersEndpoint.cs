using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class MyOrdersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext context, IPaymentService paymentService) =>
            {
                var shopperId = PaymentApiHelpers.GetCallerIdentity(context.User);
                var orders = await paymentService.GetMyOrdersAsync(shopperId, context.RequestAborted);
                var response = new Dictionary<string, object?>
                {
                    ["orders"] = orders.Select(PaymentApiHelpers.ToOrderResponse).ToList(),
                    ["myOrders"] = orders.Select(PaymentApiHelpers.ToOrderResponse).ToList()
                };
                return Results.Ok(response);
            })
            .WithTags("OrderEndpoints");
    }
}
