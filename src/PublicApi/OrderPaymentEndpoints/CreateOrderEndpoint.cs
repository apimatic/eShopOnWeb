using System;
using System.Collections.Generic;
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

public class CreateOrderEndpoint : IEndpoint<IResult, CreateOrderRequest, HttpContext>
{
    private readonly IPaymentService _paymentService;

    public CreateOrderEndpoint(IPaymentService paymentService)
    {
        _paymentService = paymentService;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (CreateOrderRequest request, HttpContext httpContext) =>
                await HandleAsync(request, httpContext))
            .Produces<CreateOrderResponse>(StatusCodes.Status201Created)
            .WithTags("OrderPaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateOrderRequest request, HttpContext httpContext)
    {
        var ownerId = EndpointIdentity.GetCallerId(httpContext);
        var itemRequests = request.Items ?? request.OrderItems ?? request.CatalogItems ?? new List<OrderItemRequest>();
        var items = itemRequests
            .Select(item => new OrderItemInput(item.CatalogItemId > 0 ? item.CatalogItemId : (item.Id ?? 0), item.Quantity))
            .ToList();
        var shippingAddress = OrderPaymentRequestMapper.ToShippingAddress(request.ShippingAddress ?? request.ShipToAddress);

        var order = await _paymentService.CreateOrderAsync(ownerId, items, shippingAddress, httpContext.RequestAborted);
        var response = new CreateOrderResponse(OrderPaymentMapper.ToOrderDetail(order));
        return Results.Created($"/api/orders/{response.OrderId}", response);
    }
}
