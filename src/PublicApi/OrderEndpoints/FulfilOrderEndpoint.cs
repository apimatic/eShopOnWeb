using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class FulfilOrderEndpoint : IEndpoint<IResult, PaymentService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public FulfilOrderEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/fulfil",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PaymentService service) =>
            {
                var context = _httpContextAccessor.HttpContext!;
                context.Items["RouteOrderId"] = orderId;
                return await HandleAsync(service);
            })
            .Produces<OrderDto>()
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(PaymentService service)
    {
        var context = _httpContextAccessor.HttpContext!;
        if (!context.Items.TryGetValue("RouteOrderId", out var raw) || raw is not int orderId)
        {
            return Results.BadRequest(new { message = "Invalid order id." });
        }

        try
        {
            var order = await service.FulfilOrderAsync(orderId, context.RequestAborted);
            return Results.Ok(order);
        }
        catch (PaymentException ex)
        {
            return PaymentHttpHelpers.FromException(ex);
        }
    }
}
