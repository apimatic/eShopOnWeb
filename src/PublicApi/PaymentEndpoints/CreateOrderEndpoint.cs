using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class CreateOrderEndpoint : IEndpoint<IResult, CreateOrderRequest, OrderPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateOrderRequest request, ClaimsPrincipal user, OrderPaymentService service) =>
            {
                request.BuyerId = user.GetCallerId();
                return await HandleAsync(request, service);
            })
            .Produces<CreateOrderResponse>(201)
            .WithTags("OrderPayments");
    }

    public async Task<IResult> HandleAsync(CreateOrderRequest request, OrderPaymentService service)
    {
        var order = await service.CreateOrderAsync(request.BuyerId!, request.ResolveItems(), request.ResolveAddress());
        var orderDto = PaymentDtoMapper.ToOrderDto(order);
        var response = new CreateOrderResponse
        {
            OrderId = order.Id,
            Status = order.Status.ToString(),
            Total = orderDto.Total,
            Currency = orderDto.Currency,
            OrderDate = order.OrderDate,
            Items = orderDto.Items,
            Payment = orderDto.Payment,
            Order = orderDto
        };
        return Results.Created($"api/orders/{order.Id}", response);
    }
}
