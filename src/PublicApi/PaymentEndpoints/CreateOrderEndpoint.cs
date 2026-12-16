using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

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
            .Produces<CreateOrderResponse>()
            .WithTags("OrderPaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateOrderRequest request, IPaymentService paymentService)
    {
        var httpContext = _httpContextAccessor.HttpContext;
        var buyerId = httpContext?.User.GetBuyerId();
        var cancellationToken = httpContext?.RequestAborted ?? default;

        var itemRequests = new List<CreateOrderItemRequest>();
        if (request.Items != null)
        {
            itemRequests.AddRange(request.Items);
        }
        if (request.OrderItems != null)
        {
            itemRequests.AddRange(request.OrderItems);
        }
        if (itemRequests.Count == 0)
        {
            var singleId = request.CatalogItemId ?? request.ProductId;
            if (singleId.HasValue)
            {
                itemRequests.Add(new CreateOrderItemRequest
                {
                    CatalogItemId = singleId.Value,
                    Quantity = request.Quantity ?? request.Units ?? 1
                });
            }
        }

        var items = new List<CreateOrderItemCommand>();
        foreach (var item in itemRequests)
        {
            var catalogItemId = item.CatalogItemId != 0
                ? item.CatalogItemId
                : item.ProductId ?? item.Id ?? 0;
            var quantity = item.Quantity > 0 ? item.Quantity : item.Units ?? 0;
            items.Add(new CreateOrderItemCommand { CatalogItemId = catalogItemId, Quantity = quantity });
        }

        var command = new CreateOrderCommand
        {
            Items = items,
            ShippingAddress = PaymentRequestMapping.ToAddress(request.ShippingAddress ?? request.ShipToAddress)
        };

        var order = await paymentService.CreateOrderAsync(buyerId!, command, cancellationToken);
        var response = new CreateOrderResponse(request.CorrelationId());
        PaymentDtoMapper.PopulateOrderAction(response, order);
        return Results.Created($"api/orders/{order.Id}", response);
    }
}
