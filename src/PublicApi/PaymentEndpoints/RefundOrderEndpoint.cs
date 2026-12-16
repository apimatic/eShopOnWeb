using System.Linq;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Services;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class RefundOrderEndpoint : IEndpoint<IResult, RefundOrderEndpoint.RefundOrderRequest, PayPalPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/refunds",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundOrderRequest request, HttpContext httpContext, PayPalPaymentService service) =>
            {
                request.OrderId = orderId;
                if (string.IsNullOrWhiteSpace(request.IdempotencyKey))
                {
                    request.IdempotencyKey = request.IdempotencyKeySnake;
                }

                if (string.IsNullOrWhiteSpace(request.IdempotencyKey))
                {
                    request.IdempotencyKey = httpContext.Request.Headers["Idempotency-Key"].FirstOrDefault();
                }

                return await HandleAsync(request, service);
            })
            .Produces<RefundResponse>()
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(RefundOrderRequest request, PayPalPaymentService service)
    {
        var command = new RefundOrderCommand
        {
            Amount = request.Amount ?? request.RefundAmount,
            IdempotencyKey = request.IdempotencyKey,
            Note = request.Note
        };
        var refund = await service.RefundOrderAsync(request.OrderId, command, System.Threading.CancellationToken.None);
        var response = OrderResponseMapper.MapRefund(refund);
        return Results.Created($"api/orders/{request.OrderId}/refunds/{response.RefundId}", response);
    }

    public class RefundOrderRequest : BaseRequest
    {
        public int OrderId { get; set; }
        public decimal? Amount { get; set; }
        public decimal? RefundAmount { get; set; }
        public string? IdempotencyKey { get; set; }

        [JsonPropertyName("idempotency_key")]
        public string? IdempotencyKeySnake { get; set; }

        public string? Note { get; set; }
    }
}
