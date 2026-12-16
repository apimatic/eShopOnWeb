using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Services;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class CreateOrderEndpoint : IEndpoint<IResult, CreateOrderRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext, CreateOrderRequest request, PaymentService paymentService) =>
            {
                request.ShopperId = PaymentEndpointHelpers.GetShopperId(httpContext.User);
                return await HandleAsync(request, paymentService);
            })
            .Produces<OrderResponse>(StatusCodes.Status201Created)
            .WithTags("OrderPaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateOrderRequest request, PaymentService paymentService)
    {
        var inputs = request.Items ?? request.OrderItems;
        if (inputs == null || inputs.Count == 0)
        {
            throw new PaymentValidationException("At least one order item is required.");
        }

        var lines = inputs.Select(i => new OrderLineRequest(
            i.CatalogItemId > 0 ? i.CatalogItemId : (i.Id ?? i.ProductId ?? 0),
            i.Quantity > 0 ? i.Quantity : (i.Units ?? 0))).ToList();

        var shippingAddress = PaymentEndpointHelpers.ParseShippingAddress(request.ShippingAddress);
        var order = await paymentService.CreateOrderAsync(request.ShopperId, lines, shippingAddress);
        var response = PaymentResponseMapper.ToResponse(order);
        return Results.Created($"api/orders/{order.Id}", response);
    }
}
