using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

/// <summary>
/// Places an order for the signed-in shopper from catalog items; it starts awaiting payment.
/// </summary>
public class CreateOrderEndpoint : IEndpoint
{
    private const string NotProvided = "(not provided)";
    private readonly IPaymentGateway _gateway;

    public CreateOrderEndpoint(IPaymentGateway gateway)
    {
        _gateway = gateway;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateOrderRequest request, ClaimsPrincipal user, OrderPaymentService service, CancellationToken ct) =>
            {
                return await HandleAsync(request, CallerIdentity.BuyerId(user), service, ct);
            })
            .Produces<CreateOrderResponse>(StatusCodes.Status201Created)
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateOrderRequest request, string buyerId, OrderPaymentService service, CancellationToken ct)
    {
        var response = new CreateOrderResponse(request.CorrelationId());
        var a = request.ShipToAddress;
        var address = new Address(
            Value(a?.Street), Value(a?.City), a?.State?.Trim() ?? string.Empty, Value(a?.Country), Value(a?.ZipCode));
        var lines = (request.Items ?? new()).Select(i => new OrderLine(i.CatalogItemId, i.Quantity)).ToList();

        var order = await service.PlaceOrderAsync(buyerId, lines, address, ct);

        response.OrderId = order.Id;
        response.Order = OrderMapping.ToDto(order, null, _gateway.Currency);
        return Results.Created($"api/orders/{order.Id}", response);
    }

    private static string Value(string? value) => string.IsNullOrWhiteSpace(value) ? NotProvided : value.Trim();
}
