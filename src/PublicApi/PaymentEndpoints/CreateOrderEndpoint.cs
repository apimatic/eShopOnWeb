using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Services;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class CreateOrderEndpoint : IEndpoint<IResult, CreateOrderEndpoint.CreateOrderRequest, PayPalPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateOrderRequest request, PayPalPaymentService service) =>
            {
                return await HandleAsync(request, service);
            })
            .Produces<OrderResponse>()
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateOrderRequest request, PayPalPaymentService service)
    {
        var items = request.Items?.ToList() ?? new List<OrderLineInput>();
        if (items.Count == 0)
        {
            var singleId = request.CatalogItemId ?? request.ProductId;
            if (singleId.HasValue && singleId.Value > 0)
            {
                items.Add(new OrderLineInput
                {
                    CatalogItemId = singleId.Value,
                    Quantity = request.Quantity ?? 1
                });
            }
        }

        var command = new CreateOrderCommand
        {
            Items = items,
            ShippingAddress = request.ShippingAddress
        };
        var view = await service.CreateOrderAsync(command, System.Threading.CancellationToken.None);
        var response = OrderResponseMapper.Map(view, service.CurrencyCode);
        return Results.Created($"api/orders/{response.OrderId}", response);
    }

    public class CreateOrderRequest : BaseRequest
    {
        public List<OrderLineInput> Items { get; set; } = new();
        public PaymentAddressInput? ShippingAddress { get; set; }
        public int? CatalogItemId { get; set; }
        public int? ProductId { get; set; }
        public int? Quantity { get; set; }
    }
}
