using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class RefundOrderEndpoint : IEndpoint<IResult, RefundOrderRequest, HttpContext>
{
    private readonly IPaymentService _paymentService;

    public RefundOrderEndpoint(IPaymentService paymentService)
    {
        _paymentService = paymentService;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundOrderRequest request, HttpContext httpContext) =>
            {
                request.OrderId = orderId;
                return await HandleAsync(request, httpContext);
            })
            .Produces<RefundResultView>()
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(RefundOrderRequest request, HttpContext httpContext)
    {
        var callerId = httpContext.User.Identity?.Name;
        if (string.IsNullOrWhiteSpace(callerId))
        {
            throw new PaymentOperationException(401, "AUTHENTICATION_REQUIRED", "The caller identity is required.");
        }

        var idempotencyKey = request.IdempotencyKey;
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            idempotencyKey = httpContext.Request.Headers["Idempotency-Key"].FirstOrDefault() ??
                             httpContext.Request.Headers["X-Idempotency-Key"].FirstOrDefault();
        }

        var isAdministrator = httpContext.User.IsInRole(
            BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS);

        var result = await _paymentService.RefundOrderAsync(
            request.OrderId,
            callerId!,
            isAdministrator,
            new RefundOrderCommand
            {
                Amount = request.Amount,
                IdempotencyKey = idempotencyKey,
                Reason = request.Reason
            },
            httpContext.RequestAborted);

        if (result.IsIdempotentReplay)
        {
            return Results.Ok(result);
        }

        return Results.Created($"api/orders/{request.OrderId}/refunds", result);
    }
}
