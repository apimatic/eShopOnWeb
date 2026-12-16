using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class CreateOrderEndpoint : IEndpoint<IResult, CreateOrderRequest, IOrderPaymentService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public CreateOrderEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateOrderRequest request, IOrderPaymentService orderPaymentService) =>
            {
                return await HandleAsync(request, orderPaymentService);
            })
            .Produces<CreateOrderResponse>()
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateOrderRequest request, IOrderPaymentService orderPaymentService)
    {
        var buyerId = UserIdentity.GetUserName(_httpContextAccessor.HttpContext);
        var items = (request.Items ?? new())
            .Select(i => new CreateOrderItem { CatalogItemId = i.CatalogItemId, Quantity = i.Quantity })
            .ToList();
        var shippingAddress = request.ShippingAddress is null
            ? null
            : new Address(
                request.ShippingAddress.Street ?? "Not provided",
                request.ShippingAddress.City ?? "Not provided",
                request.ShippingAddress.State ?? "Not provided",
                request.ShippingAddress.Country ?? "US",
                request.ShippingAddress.ZipCode ?? "00000");

        var order = await orderPaymentService.CreateOrderAsync(buyerId, items, shippingAddress, default);
        var response = new CreateOrderResponse(request.CorrelationId())
        {
            OrderId = order.Id,
            OrderDate = order.OrderDate,
            Total = order.Total(),
            Currency = order.PaymentCurrency ?? string.Empty,
            PaymentStatus = order.PaymentStatus.ToString(),
            FulfilmentStatus = order.FulfilmentStatus.ToString(),
            Items = order.OrderItems.Select(oi => new OrderItemDto
            {
                CatalogItemId = oi.ItemOrdered.CatalogItemId,
                ProductName = oi.ItemOrdered.ProductName,
                UnitPrice = oi.UnitPrice,
                Units = oi.Units,
                LineTotal = oi.UnitPrice * oi.Units
            }).ToList()
        };

        return Results.Created($"api/orders/{order.Id}", response);
    }
}
