using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class CreateOrderEndpoint : IEndpoint<IResult, CreateOrderRequest, IOrderPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateOrderRequest request, HttpContext httpContext, IOrderPaymentService service) =>
            {
                request.BuyerId = PaymentEndpointHelpers.GetBuyerId(httpContext);
                return await HandleAsync(request, service);
            })
            .Produces<OrderResult>(201)
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateOrderRequest request, IOrderPaymentService service)
    {
        var rawItems = request.Items ?? request.OrderItems;
        if (rawItems is null || rawItems.Count == 0)
        {
            throw new PaymentValidationException("At least one catalog item is required to create an order.");
        }

        var items = rawItems.Select(i => new CreateOrderItemInput
        {
            CatalogItemId = i.CatalogItemId,
            Quantity = i.Quantity
        }).ToList();

        var shipping = request.ShippingAddress is null
            ? null
            : new ShippingAddressInput
            {
                Street = request.ShippingAddress.Street,
                City = request.ShippingAddress.City,
                State = request.ShippingAddress.State,
                Country = request.ShippingAddress.Country,
                ZipCode = request.ShippingAddress.ZipCode
            };

        var result = await service.CreateOrderAsync(request.BuyerId, items, shipping, CancellationToken.None);
        return Results.Created($"api/orders/{result.OrderId}", result);
    }
}
