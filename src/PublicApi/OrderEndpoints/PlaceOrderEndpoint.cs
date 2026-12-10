using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Threading;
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

public class PlaceOrderRequest : BaseRequest
{
    public List<PlaceOrderItem> Items { get; set; } = new();

    /// <summary>Optional shipping address.</summary>
    public ShippingAddressDto? ShippingAddress { get; set; }

    [JsonIgnore] internal string BuyerId { get; set; } = "";
    [JsonIgnore] internal CancellationToken CancellationToken { get; set; }
}

public class PlaceOrderItem
{
    public int CatalogItemId { get; set; }
    public int Quantity { get; set; }
}

public class PlaceOrderResponse : BaseResponse
{
    public PlaceOrderResponse(System.Guid correlationId) : base(correlationId) { }
    public int OrderId { get; set; }
    public OrderDto Order { get; set; } = new();
}

/// <summary>
/// Places an order for the signed-in shopper from catalog item ids and quantities, using the existing Order /
/// OrderItem model. Prices come from the catalog; the order starts awaiting payment.
/// </summary>
public class PlaceOrderEndpoint : IEndpoint<IResult, PlaceOrderRequest, OrderPaymentService>
{
    private readonly IPaymentGateway _gateway;

    public PlaceOrderEndpoint(IPaymentGateway gateway)
    {
        _gateway = gateway;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PlaceOrderRequest request, ClaimsPrincipal user, OrderPaymentService service, CancellationToken cancellationToken) =>
            {
                request.BuyerId = user.BuyerId();
                request.CancellationToken = cancellationToken;
                return await HandleAsync(request, service);
            })
            .Produces<PlaceOrderResponse>(StatusCodes.Status201Created)
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(PlaceOrderRequest request, OrderPaymentService service)
    {
        var lines = (request.Items ?? new()).Select(i => new OrderLineRequest(i.CatalogItemId, i.Quantity)).ToList();
        var a = request.ShippingAddress;
        var address = new Address(a?.Street?.Trim() ?? "", a?.City?.Trim() ?? "", a?.State?.Trim() ?? "",
            a?.Country?.Trim() ?? "", a?.ZipCode?.Trim() ?? "");

        var order = await service.PlaceOrderAsync(request.BuyerId, lines, address, request.CancellationToken);

        var response = new PlaceOrderResponse(request.CorrelationId())
        {
            OrderId = order.Id,
            Order = order.ToDto(_gateway.Currency),
        };
        return Results.Created($"api/orders/{order.Id}", response);
    }
}
