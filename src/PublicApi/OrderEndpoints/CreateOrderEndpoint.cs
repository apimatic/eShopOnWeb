using System.Collections.Generic;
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
using Microsoft.eShopWeb.ApplicationCore.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class CreateOrderRequest : BaseRequest
{
    public List<CreateOrderItem>? Items { get; set; }
    /// <summary>Optional shipping address.</summary>
    public ShipToAddressInput? ShipToAddress { get; set; }

    internal string BuyerId { get; set; } = string.Empty;
    internal CancellationToken CancellationToken { get; set; }
}

public class CreateOrderItem
{
    public int CatalogItemId { get; set; }
    public int Quantity { get; set; }
}

public class ShipToAddressInput
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
}

/// <summary>
/// Places an order for the caller from catalog items (prices come from the catalog). The order starts awaiting payment.
/// </summary>
public class CreateOrderEndpoint : IEndpoint<IResult, CreateOrderRequest, OrderPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateOrderRequest request, ClaimsPrincipal user, OrderPaymentService service, CancellationToken ct) =>
            {
                request.BuyerId = PaymentResults.BuyerId(user);
                request.CancellationToken = ct;
                return await HandleAsync(request, service);
            })
            .Produces<OrderResponse>(StatusCodes.Status201Created)
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateOrderRequest request, OrderPaymentService service)
    {
        var lines = (request.Items ?? new List<CreateOrderItem>())
            .Select(i => new OrderLine(i.CatalogItemId, i.Quantity))
            .ToList();
        var a = request.ShipToAddress;
        var address = a is null
            ? null
            : new Address(a.Street ?? string.Empty, a.City ?? string.Empty, a.State ?? string.Empty, a.Country ?? string.Empty, a.ZipCode ?? string.Empty);

        var order = await service.CreateOrderAsync(request.BuyerId, lines, address, request.CancellationToken);
        var response = OrderResponse.From(order, service.Currency, request.CorrelationId());
        return Results.Created($"api/orders/{order.Id}", response);
    }
}
