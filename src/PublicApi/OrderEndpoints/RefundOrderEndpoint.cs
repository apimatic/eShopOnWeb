using System;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class RefundOrderEndpoint : IEndpoint
{
    private static readonly JsonSerializerOptions JsonOptions = new()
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
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, HttpContext httpContext, ClaimsPrincipal user, CancellationToken cancellationToken) =>
            {
                RefundOrderRequest? request = null;
                using (var reader = new StreamReader(httpContext.Request.Body))
                {
                    var body = await reader.ReadToEndAsync(cancellationToken);
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        try
                        {
                            request = JsonSerializer.Deserialize<RefundOrderRequest>(body, JsonOptions);
                        }
                        catch (JsonException)
                        {
                            throw new ValidationException("The refund request body is not valid JSON.");
                        }
                    }
                }
                request ??= new RefundOrderRequest();

                var key = !string.IsNullOrWhiteSpace(request.IdempotencyKey)
                    ? request.IdempotencyKey
                    : httpContext.Request.Headers["Idempotency-Key"].FirstOrDefault()
                        ?? httpContext.Request.Headers["X-Idempotency-Key"].FirstOrDefault();
                var note = !string.IsNullOrWhiteSpace(request.Note) ? request.Note : request.Reason;

                var actorId = PaymentRequestMapping.GetUserName(user);
                if (string.IsNullOrWhiteSpace(actorId))
                {
                    return Results.Unauthorized();
                }
                var isAdmin = user.IsInRole(BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS);

                var outcome = await _paymentService.RefundOrderAsync(actorId,
                    isAdmin,
                    orderId,
                    request.Amount,
                    key ?? string.Empty,
                    note,
                    cancellationToken);

                var response = new RefundResponse
                {
                    RefundId = outcome.Refund.PayPalRefundId,
                    OrderId = outcome.Refund.OrderId,
                    Status = outcome.Refund.Status,
                    Amount = outcome.Refund.Amount,
                    Currency = outcome.Refund.Currency,
                    TotalRefundedAmount = outcome.Order.RefundedAmount,
                    RemainingRefundableAmount = Math.Max(0m, (outcome.Order.CapturedAmount ?? 0m) - outcome.Order.RefundedAmount),
                    PaymentState = outcome.Order.PaymentStatus.ToString(),
                    CaptureId = outcome.Order.CaptureId,
                    IdempotencyKey = outcome.Refund.IdempotencyKey,
                    CreatedAt = outcome.Refund.CreatedAt,
                    Note = outcome.Refund.Note
                };
                return Results.Ok(response);
            })
            .Accepts<RefundOrderRequest>("application/json")
            .Produces<RefundResponse>()
            .WithTags("OrderEndpoints");
    }
}
