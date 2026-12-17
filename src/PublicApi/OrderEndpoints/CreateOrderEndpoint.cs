using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Payments;
using Microsoft.eShopWeb.PublicApi.PaymentEndpoints;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class CreateOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateOrderRequest request, HttpContext httpContext, OrderPaymentService service, CancellationToken cancellationToken) =>
            {
                var shopperId = UserIdentity.RequireShopper(httpContext.User);
                var requestedItems = request.Items?
                    .Select(i => new CreateOrderItemInput
                    {
                        CatalogItemId = i.CatalogItemId,
                        Quantity = i.Quantity
                    }).ToList() ?? new List<CreateOrderItemInput>();

                if (requestedItems.Count == 0)
                {
                    var singleItemId = request.CatalogItemId ?? request.ItemId;
                    if (singleItemId.HasValue)
                    {
                        requestedItems.Add(new CreateOrderItemInput
                        {
                            CatalogItemId = singleItemId.Value,
                            Quantity = request.Quantity ?? 1
                        });
                    }
                }

                var input = new CreateOrderInput
                {
                    Items = requestedItems,
                    ShippingAddress = request.ShippingAddress == null ? null : new ShippingAddressInput
                    {
                        Street = request.ShippingAddress.Street,
                        City = request.ShippingAddress.City,
                        State = request.ShippingAddress.State,
                        Country = request.ShippingAddress.Country,
                        ZipCode = string.IsNullOrWhiteSpace(request.ShippingAddress.ZipCode) ? request.ShippingAddress.Zip : request.ShippingAddress.ZipCode
                    }
                };

                var order = await service.CreateOrderAsync(shopperId, input, cancellationToken);
                return Results.Created($"api/orders/{order.OrderId}", order);
            })
            .Produces<OrderDto>(StatusCodes.Status201Created)
            .WithTags("OrderEndpoints");
    }
}


