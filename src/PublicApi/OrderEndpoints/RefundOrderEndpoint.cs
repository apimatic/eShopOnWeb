using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// Refunds a captured payment in full or in part. Caller supplies an idempotency key.
/// </summary>
public class RefundOrderEndpoint : IEndpoint<IResult, RefundOrderRequest, PaymentWorkflowService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundOrderRequest request, ClaimsPrincipal user, HttpContext httpContext, PaymentWorkflowService workflow, CancellationToken cancellationToken) =>
            {
                request.BuyerId = EndpointHelpers.GetBuyerId(user);
                request.IsAdmin = EndpointHelpers.IsAdmin(user);
                request.HeaderIdempotencyKey = httpContext.Request.Headers["Idempotency-Key"].FirstOrDefault()
                    ?? httpContext.Request.Headers["X-Idempotency-Key"].FirstOrDefault();
                return await HandleAsync(orderId, request, workflow, cancellationToken);
            })
            .Produces<RefundResponse>()
            .WithTags("OrderEndpoints");
    }

    public Task<IResult> HandleAsync(RefundOrderRequest request, PaymentWorkflowService workflow)
    {
        return HandleAsync(0, request, workflow, CancellationToken.None);
    }

    private async Task<IResult> HandleAsync(int orderId, RefundOrderRequest request, PaymentWorkflowService workflow, CancellationToken cancellationToken)
    {
        var response = await workflow.RefundOrderAsync(request.BuyerId, request.IsAdmin, orderId, request, request.HeaderIdempotencyKey, cancellationToken);
        return Results.Ok(response);
    }
}
