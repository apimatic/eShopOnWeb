using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.PublicApi.Payments;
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
            (CreateOrderRequest request, [FromServices] IOrderPaymentService service) =>
            {
                return await HandleAsync(request, service);
            })
            .Produces<CreateOrderResponse>()
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateOrderRequest request, IOrderPaymentService service)
    {
        var httpContext = _httpContextAccessor.HttpContext;
        var buyerId = httpContext!.User.GetUserId();
        var items = request.ResolveItems()
            .Select(i => new CreateOrderItemCommand
            {
                CatalogItemId = i.ResolveCatalogItemId(),
                Quantity = i.Quantity
            })
            .ToList();

        var order = await service.CreateOrderAsync(new CreateOrderCommand
        {
            BuyerId = buyerId,
            Items = items,
            ShippingAddress = request.ShippingAddress?.ToCommand()
        }, httpContext.RequestAborted);

        var dto = PaymentDtoMapper.ToDto(order);
        var response = new CreateOrderResponse(request.CorrelationId())
        {
            OrderId = order.Id,
            PaymentStatus = dto.PaymentStatus,
            Status = dto.Status,
            Total = dto.Total,
            Currency = dto.Currency,
            Order = dto
        };
        return Results.Created($"api/orders/{order.Id}", response);
    }
}
