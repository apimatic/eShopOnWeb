using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

/// <summary>
/// Places an order for the caller from catalog item ids and quantities (prices come from the catalog).
/// The order starts awaiting payment.
/// </summary>
public class CreateOrderEndpoint : IEndpoint<IResult, CreateOrderRequest, OrderPaymentService>
{
    private readonly IPaymentGateway _gateway;

    public CreateOrderEndpoint(IPaymentGateway gateway)
    {
        _gateway = gateway;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateOrderBody body, ClaimsPrincipal user, OrderPaymentService orders, HttpContext context) =>
            {
                return await HandleAsync(new CreateOrderRequest(user.GetBuyerId(), body, context.RequestAborted), orders);
            })
            .Produces<OrderResponse>(StatusCodes.Status201Created)
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateOrderRequest request, OrderPaymentService orders)
    {
        var lines = (request.Body.Items ?? new())
            .Select(i => new OrderLine(i.CatalogItemId, i.Quantity))
            .ToList();
        var address = request.Body.ShipToAddress;
        // A ship-to address is optional for API orders (e.g. digital goods); stored empty when omitted.
        var shipTo = new Address(
            address?.Street ?? string.Empty,
            address?.City ?? string.Empty,
            address?.State ?? string.Empty,
            address?.Country ?? string.Empty,
            address?.ZipCode ?? string.Empty);

        var order = await orders.PlaceOrderAsync(request.BuyerId, lines, shipTo, request.CancellationToken);
        var response = new OrderResponse(request.CorrelationId(), OrderDto.From(order, _gateway.Currency));
        return Results.Created($"api/orders/{order.Id}", response);
    }
}
