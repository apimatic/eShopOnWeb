using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class RefundOrderEndpoint : IEndpoint<IResult, RefundOrderRequest, PaymentService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public RefundOrderEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundOrderRequest request, PaymentService service) =>
            {
                var context = _httpContextAccessor.HttpContext!;
                context.Items["RouteOrderId"] = orderId;
                return await HandleAsync(request, service);
            })
            .Produces<RefundOrderResponse>()
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(RefundOrderRequest request, PaymentService service)
    {
        var context = _httpContextAccessor.HttpContext!;
        if (!context.Items.TryGetValue("RouteOrderId", out var raw) || raw is not int orderId)
        {
            return Results.BadRequest(new { message = "Invalid order id." });
        }

        try
        {
            var buyerId = PaymentHttpHelpers.GetBuyerId(context);
            var isAdmin = PaymentHttpHelpers.IsAdministrator(context);
            var headerKey = context.Request.Headers["Idempotency-Key"].FirstOrDefault();
            var response = await service.RefundOrderAsync(
                orderId,
                request,
                headerKey,
                buyerId ?? string.Empty,
                isAdmin,
                context.RequestAborted);
            return Results.Ok(response);
        }
        catch (PaymentException ex)
        {
            return PaymentHttpHelpers.FromException(ex);
        }
    }
}
