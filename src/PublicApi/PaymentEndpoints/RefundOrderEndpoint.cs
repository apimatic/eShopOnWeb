using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class RefundOrderEndpoint : IEndpoint<IResult, RefundOrderRequest>
{
    private readonly PaymentService _payments;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public RefundOrderEndpoint(PaymentService payments, IHttpContextAccessor httpContextAccessor)
    {
        _payments = payments;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int orderId, RefundOrderRequest request) =>
            {
                request.OrderId = orderId;
                return await HandleAsync(request);
            })
            .Produces<RefundResponse>()
            .WithTags("Orders");
    }

    public async Task<IResult> HandleAsync(RefundOrderRequest request)
    {
        var buyerId = EndpointIdentity.RequireBuyerId(_httpContextAccessor);
        var isAdmin = EndpointIdentity.IsAdministrator(_httpContextAccessor);
        var idempotencyKey = request.IdempotencyKey;
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            var headers = _httpContextAccessor.HttpContext?.Request.Headers;
            idempotencyKey = headers?["Idempotency-Key"].FirstOrDefault()
                ?? headers?["X-Idempotency-Key"].FirstOrDefault();
        }

        var (order, refund) = await _payments.RefundOrderAsync(
            buyerId,
            isAdmin,
            request.OrderId,
            request.Amount,
            idempotencyKey,
            request.NoteToPayer,
            _httpContextAccessor.HttpContext?.RequestAborted ?? default);

        return Results.Ok(PaymentApiMapping.ToRefundResponse(order, refund));
    }
}
