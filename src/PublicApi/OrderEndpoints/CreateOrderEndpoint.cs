using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models;
using Microsoft.eShopWeb.PublicApi.PaymentEndpoints;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class CreateOrderEndpoint : IEndpoint<IResult, CreateOrderRequest, IPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateOrderRequest request, HttpContext httpContext, IPaymentService paymentService) =>
            {
                request.CallerId = httpContext.User.Identity?.Name ?? string.Empty;
                return await HandleAsync(request, paymentService);
            })
            .Produces<CreateOrderResponse>(StatusCodes.Status201Created)
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateOrderRequest request, IPaymentService paymentService)
    {
        if (string.IsNullOrWhiteSpace(request.CallerId))
        {
            return Results.Unauthorized();
        }

        var sa = request.ShippingAddress;
        var shippingAddress = new Address(
            string.IsNullOrWhiteSpace(sa?.Street) ? "Not provided" : sa!.Street!,
            string.IsNullOrWhiteSpace(sa?.City) ? "Not provided" : sa!.City!,
            string.IsNullOrWhiteSpace(sa?.State) ? string.Empty : sa!.State!,
            string.IsNullOrWhiteSpace(sa?.Country) ? "US" : sa!.Country!,
            string.IsNullOrWhiteSpace(sa?.ZipCode) ? "00000" : sa!.ZipCode!);

        var items = request.Items
            .Select(i => new OrderItemInput
            {
                CatalogItemId = i.CatalogItemId,
                Quantity = i.ResolvedQuantity()
            })
            .ToList();

        var order = await paymentService.CreateOrderAsync(request.CallerId, items, shippingAddress);
        var response = OrderResponseMapper.ToCreatedResponse(order);
        return Results.Created($"api/orders/{order.Id}", response);
    }
}
