using System.Linq;
using System.Security.Claims;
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

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public record CreateOrderRequest(string BuyerId, CreateOrderBody Body);

/// <summary>Places an order for the signed-in shopper from catalog item ids and quantities. The order awaits payment.</summary>
public class CreateOrderEndpoint : IEndpoint<IResult, CreateOrderRequest, PaymentOrderService>
{
    private readonly IPaymentGateway _gateway;
    public CreateOrderEndpoint(IPaymentGateway gateway) => _gateway = gateway;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateOrderBody body, ClaimsPrincipal user, PaymentOrderService service) =>
                await HandleAsync(new CreateOrderRequest(PaymentMapper.Buyer(user), body), service))
            .Produces<OrderDto>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateOrderRequest request, PaymentOrderService service)
    {
        var s = request.Body.ShipToAddress;
        Address? address = s == null ? null : new Address(s.Street ?? "n/a", s.City ?? "n/a", s.State ?? "n/a", s.Country ?? "n/a", s.ZipCode ?? "n/a");
        var lines = (request.Body.Items ?? new()).Select(i => new OrderLine(i.CatalogItemId, i.Quantity)).ToList();
        var order = await service.PlaceOrderAsync(request.BuyerId, lines, address, default);
        return Results.Ok(PaymentMapper.ToDto(order, _gateway.Currency));
    }
}
