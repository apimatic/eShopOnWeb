using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class CreateOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateOrderRequest request, IPaymentService paymentService, HttpContext httpContext, CancellationToken cancellationToken) =>
            {
                var userId = PaymentEndpointHelpers.GetUserId(httpContext);
                var items = PaymentEndpointHelpers.ResolveItems(request);
                var address = PaymentEndpointHelpers.ResolveAddress(request.ShippingAddress);
                var order = await paymentService.CreateOrderAsync(userId, items, address, cancellationToken);

                var response = new CreateOrderResponse
                {
                    OrderId = order.Id,
                    Status = order.Status.ToString(),
                    Total = order.Total(),
                    Currency = order.Currency,
                    OrderDate = order.OrderDate,
                    Items = order.OrderItems.Select(i => new OrderItemDto
                    {
                        CatalogItemId = i.ItemOrdered.CatalogItemId,
                        ProductName = i.ItemOrdered.ProductName,
                        UnitPrice = i.UnitPrice,
                        Quantity = i.Units
                    }).ToList()
                };
                return Results.Created($"/api/orders/{order.Id}", response);
            })
            .Produces<CreateOrderResponse>()
            .WithTags("PaymentEndpoints");
    }
}
