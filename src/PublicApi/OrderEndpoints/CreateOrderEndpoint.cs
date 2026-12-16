using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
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
            .Produces<OrderResponse>()
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateOrderRequest request, IPaymentService paymentService)
    {
        var buyerId = _httpContextAccessor.HttpContext?.User.GetRequiredCallerIdentity()
            ?? throw new PaymentOperationException(401, "UNAUTHENTICATED", "A signed-in shopper is required.");

        var lines = new List<OrderLineInput>();
        if (request.Items is not null)
        {
            foreach (var item in request.Items)
            {
                var catalogItemId = item.CatalogItemId != 0
                    ? item.CatalogItemId
                    : item.ProductId != 0 ? item.ProductId : item.Id;
                var quantity = item.Quantity != 0 ? item.Quantity : item.Qty;
                lines.Add(new OrderLineInput
                {
                    CatalogItemId = catalogItemId,
                    Quantity = quantity
                });
            }
        }

        if (lines.Count == 0 && request.CatalogItemId.HasValue)
        {
            lines.Add(new OrderLineInput
            {
                CatalogItemId = request.CatalogItemId.Value,
                Quantity = request.Quantity ?? 1
            });
        }

        var addressRequest = request.ShippingAddress ?? request.Address;
        ShippingAddressInput? address = null;
        if (addressRequest is not null)
        {
            address = new ShippingAddressInput
            {
                Street = BillingAddressRequestDto.FirstNonEmpty(addressRequest.Street, addressRequest.AddressLine1),
                City = addressRequest.City,
                State = addressRequest.State,
                Country = addressRequest.Country,
                ZipCode = BillingAddressRequestDto.FirstNonEmpty(addressRequest.ZipCode, addressRequest.Zip)
            };
        }

        var order = await paymentService.CreateOrderAsync(buyerId, lines, address);
        var response = OrderResponseMapper.Map(new OrderWithRefunds(order, Array.Empty<PaymentRefund>()));
        return Results.Created($"api/orders/{order.Id}", response);
    }
}
