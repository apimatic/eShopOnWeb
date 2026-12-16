using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class CreateOrderEndpoint : IEndpoint<IResult, CreateOrderRequest, PaymentService>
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
            (CreateOrderRequest request, PaymentService service) => await HandleAsync(request, service))
            .Produces<CreateOrderResponse>()
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateOrderRequest request, PaymentService service)
    {
        var context = _httpContextAccessor.HttpContext!;
        try
        {
            var buyerId = PaymentHttpHelpers.GetBuyerId(context);
            var order = await service.CreateOrderAsync(buyerId ?? string.Empty, request, context.RequestAborted);
            var response = new CreateOrderResponse
            {
                OrderId = order.OrderId,
                PaymentStatus = order.PaymentStatus,
                Total = order.Total,
                Currency = order.Currency,
                Order = order
            };
            return Results.Created($"api/orders/{order.OrderId}", response);
        }
        catch (PaymentException ex)
        {
            return PaymentHttpHelpers.FromException(ex);
        }
    }
}
