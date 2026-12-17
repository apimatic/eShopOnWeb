using System.Linq;
using System.Security.Claims;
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
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class CreateOrderEndpoint : IEndpoint
{
    private readonly IPaymentService _paymentService;

    public CreateOrderEndpoint(IPaymentService paymentService)
    {
        _paymentService = paymentService;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateOrderRequest request, ClaimsPrincipal user, CancellationToken cancellationToken) =>
            {
                var buyerId = PaymentRequestMapping.GetUserName(user);
                if (string.IsNullOrWhiteSpace(buyerId))
                {
                    return Results.Unauthorized();
                }

                if (request.Items is null || request.Items.Count == 0)
                {
                    throw new ValidationException("At least one catalog item is required.");
                }

                var items = request.Items.Select(item => new CreateOrderItem(
                    item.CatalogItemId != 0 ? item.CatalogItemId : (item.Id ?? 0),
                    item.Quantity > 0 ? item.Quantity : (item.Units ?? 0))).ToList();
                var address = PaymentRequestMapping.ToAddress(request.ShippingAddress);
                var order = await _paymentService.CreateOrderAsync(buyerId, items, address, cancellationToken);
                return Results.Created($"api/orders/{order.Id}", OrderResponse.FromOrder(order));
            })
            .Accepts<CreateOrderRequest>("application/json")
            .Produces<OrderResponse>(StatusCodes.Status201Created)
            .WithTags("OrderEndpoints");
    }
}
