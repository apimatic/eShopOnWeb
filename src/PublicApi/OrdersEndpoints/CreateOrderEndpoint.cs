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
using Microsoft.eShopWeb.ApplicationCore.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrdersEndpoints;

/// <summary>
/// Places an order from catalog items; the order starts awaiting payment.
/// </summary>
public class CreateOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateOrderRequest request, ClaimsPrincipal user, IPaymentService paymentService) =>
            {
                return await HandleAsync(request, user, paymentService);
            })
            .Produces<CreateOrderResponse>()
            .WithTags("OrdersEndpoints");
    }

    private async Task<IResult> HandleAsync(CreateOrderRequest request, ClaimsPrincipal user,
        IPaymentService paymentService)
    {
        var buyerId = user.GetBuyerId();
        Address? address = null;
        if (request.ShippingAddress is not null)
        {
            address = new Address(
                request.ShippingAddress.Street ?? string.Empty,
                request.ShippingAddress.City ?? string.Empty,
                request.ShippingAddress.State ?? string.Empty,
                request.ShippingAddress.Country ?? request.ShippingAddress.CountryCode ?? string.Empty,
                request.ShippingAddress.ZipCode ?? request.ShippingAddress.PostalCode ?? string.Empty);
        }

        var order = await paymentService.CreateOrderAsync(buyerId, request.ToItemInputs(), address,
            CancellationToken.None);

        var response = new CreateOrderResponse(request.CorrelationId())
        {
            OrderId = order.Id,
            Order = new OrderPaymentView
            {
                OrderId = order.Id,
                OrderDate = order.OrderDate,
                Total = order.Total(),
                Currency = order.Currency ?? string.Empty,
                PaymentStatus = order.PaymentStatus.ToString(),
                FulfilmentStatus = order.FulfilmentStatus.ToString(),
                Items = System.Linq.Enumerable.ToList(System.Linq.Enumerable.Select(order.OrderItems, item =>
                    new OrderItemView
                    {
                        CatalogItemId = item.ItemOrdered.CatalogItemId,
                        ProductName = item.ItemOrdered.ProductName,
                        UnitPrice = item.UnitPrice,
                        Units = item.Units
                    }))
            }
        };
        return Results.Created($"api/orders/{order.Id}", response);
    }
}
