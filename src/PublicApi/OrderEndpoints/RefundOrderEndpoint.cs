using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BlazorShared.Authorization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class RefundOrderEndpoint : IEndpoint
{
    private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly IPaymentService _paymentService;

    public RefundOrderEndpoint(IPaymentService paymentService)
    {
        _paymentService = paymentService;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(Roles = Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, HttpContext httpContext) =>
            {
                var request = new RefundOrderRequest();
                using (var reader = new StreamReader(httpContext.Request.Body))
                {
                    var body = await reader.ReadToEndAsync();
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        try
                        {
                            request = JsonSerializer.Deserialize<RefundOrderRequest>(body, JsonOptions) ?? new RefundOrderRequest();
                        }
                        catch (JsonException)
                        {
                            throw new PaymentValidationException("The refund request body is not valid JSON.");
                        }
                    }
                }

                var headerKey = httpContext.Request.Headers["Idempotency-Key"].FirstOrDefault()
                    ?? httpContext.Request.Headers["X-Idempotency-Key"].FirstOrDefault()
                    ?? httpContext.Request.Headers["PayPal-Request-Id"].FirstOrDefault();
                var idempotencyKey = PaymentRequestParser.ParseIdempotencyKey(request, headerKey);
                if (string.IsNullOrWhiteSpace(idempotencyKey))
                {
                    throw new PaymentValidationException("An idempotency key is required (body idempotencyKey or Idempotency-Key header).");
                }

                var amount = PaymentRequestParser.ParseRefundAmount(request);
                var result = await _paymentService.RefundOrderAsync(orderId, amount, idempotencyKey);

                var response = new RefundOrderResponse
                {
                    OrderId = result.OrderId,
                    RefundId = result.Refund.RefundId,
                    IdempotencyKey = result.Refund.IdempotencyKey,
                    Amount = result.Refund.Amount,
                    Currency = result.Refund.Currency,
                    Status = result.Refund.Status,
                    CreatedAt = result.Refund.CreatedAt,
                    PaymentStatus = result.PaymentStatus,
                    CapturedAmount = result.CapturedAmount,
                    TotalRefundedAmount = result.TotalRefundedAmount,
                    RemainingRefundableAmount = result.RemainingRefundableAmount
                };

                return Results.Created($"api/orders/{orderId}/refunds/{response.RefundId}", response);
            })
            .Produces<RefundOrderResponse>(StatusCodes.Status201Created)
            .WithTags("OrderEndpoints");
    }
}
