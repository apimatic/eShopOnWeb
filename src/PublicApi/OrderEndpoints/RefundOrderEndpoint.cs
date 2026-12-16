using System.Linq;
using System.Threading;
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

public class RefundOrderEndpoint : IEndpoint<IResult, RefundOrderRequest, IOrderPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/refunds",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundOrderRequest request, HttpContext httpContext, IOrderPaymentService service) =>
            {
                request.OrderId = orderId;
                if (string.IsNullOrWhiteSpace(request.ResolveIdempotencyKey()))
                {
                    var headerKey = httpContext.Request.Headers["Idempotency-Key"].FirstOrDefault()
                        ?? httpContext.Request.Headers["X-Idempotency-Key"].FirstOrDefault();
                    if (!string.IsNullOrWhiteSpace(headerKey))
                    {
                        request.IdempotencyKey = headerKey;
                    }
                }
                return await HandleAsync(request, service);
            })
            .Produces<RefundResult>(201)
            .Produces<RefundResult>(200)
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(RefundOrderRequest request, IOrderPaymentService service)
    {
        var result = await service.RefundOrderAsync(
            request.OrderId,
            request.Amount,
            request.ResolveIdempotencyKey(),
            request.ResolveNote(),
            CancellationToken.None);

        return result.WasExisting
            ? Results.Ok(result)
            : Results.Created($"api/orders/{request.OrderId}/refunds/{result.RefundId}", result);
    }
}
