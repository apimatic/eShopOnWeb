using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class CreateOrderEndpoint : IEndpoint<IResult, CreateOrderRequest, IPaymentService>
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
            (CreateOrderRequest request, IPaymentService paymentService) =>
            {
                return await HandleAsync(request, paymentService);
            })
            .Produces<OrderResponse>(StatusCodes.Status201Created)
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateOrderRequest request, IPaymentService paymentService)
    {
        var buyerId = PaymentEndpointHelpers.GetBuyerId(_httpContextAccessor.HttpContext?.User);
        var sourceItems = request.Items ?? request.Cart ?? new List<CreateOrderItemRequest>();
        var lines = new List<CreateOrderLine>();

        foreach (var item in sourceItems)
        {
            lines.Add(new CreateOrderLine
            {
                CatalogItemId = item.ResolveCatalogItemId(),
                Quantity = item.ResolveQuantity()
            });
        }

        if (lines.Count == 0 && request.CatalogItemId.HasValue)
        {
            lines.Add(new CreateOrderLine
            {
                CatalogItemId = request.CatalogItemId.Value,
                Quantity = request.Quantity ?? 1
            });
        }

        var shippingAddress = request.ShippingAddress ?? request.Address;
        var details = await paymentService.CreateOrderAsync(buyerId, lines, shippingAddress);
        var response = PaymentEndpointHelpers.ToOrderResponse(details);
        return Results.Created($"api/orders/{response.OrderId}", response);
    }
}
