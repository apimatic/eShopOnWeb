using System;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Services;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class RefundOrderEndpoint : IEndpoint<IResult, RefundOrderRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext, int orderId, PaymentService paymentService) =>
            {
                var request = new RefundOrderRequest();
                if (httpContext.Request.ContentLength is > 0 || httpContext.Request.Headers.ContainsKey("Transfer-Encoding"))
                {
                    try
                    {
                        using var doc = await JsonDocument.ParseAsync(httpContext.Request.Body, cancellationToken: httpContext.RequestAborted);
                        if (doc.RootElement.ValueKind == JsonValueKind.Object)
                        {
                            var root = doc.RootElement;
                            request.Amount = ReadAmount(root);
                            request.IdempotencyKey = ReadString(root, "idempotencyKey") ?? ReadString(root, "idempotency_key");
                            request.Key = ReadString(root, "key");
                            request.NoteToPayer = ReadString(root, "noteToPayer") ?? ReadString(root, "note_to_payer");
                        }
                    }
                    catch (JsonException)
                    {
                        throw new PaymentValidationException("Request body must be valid JSON.");
                    }
                }

                request.OrderId = orderId;
                request.ShopperId = PaymentEndpointHelpers.GetShopperId(httpContext.User);
                request.HeaderIdempotencyKey =
                    httpContext.Request.Headers["Idempotency-Key"].FirstOrDefault()
                    ?? httpContext.Request.Headers["X-Idempotency-Key"].FirstOrDefault()
                    ?? httpContext.Request.Headers["PayPal-Request-Id"].FirstOrDefault();
                return await HandleAsync(request, paymentService);
            })
            .Produces<RefundOrderResponse>()
            .WithTags("OrderPaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(RefundOrderRequest request, PaymentService paymentService)
    {
        var idempotencyKey = !string.IsNullOrWhiteSpace(request.IdempotencyKey)
            ? request.IdempotencyKey!
            : !string.IsNullOrWhiteSpace(request.Key)
                ? request.Key!
                : request.HeaderIdempotencyKey;
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new PaymentValidationException("An idempotency key is required (body idempotencyKey or Idempotency-Key header).");
        }

        var refund = await paymentService.RefundOrderAsync(request.ShopperId, request.OrderId, request.Amount, idempotencyKey);
        var orders = await paymentService.GetMyOrdersAsync(request.ShopperId);
        var matchingOrder = orders.FirstOrDefault(o => o.Id == request.OrderId);

        var response = new RefundOrderResponse
        {
            RefundId = refund.PayPalRefundId,
            OrderId = refund.OrderId,
            Amount = refund.Amount,
            Currency = refund.Currency,
            Status = refund.Status,
            PaymentStatus = matchingOrder?.PaymentStatus.ToString() ?? string.Empty,
            PaymentState = matchingOrder?.PaymentStatus.ToString() ?? string.Empty,
            RefundedAmount = matchingOrder?.RefundedAmount ?? refund.Amount,
            CapturedAmount = matchingOrder?.CapturedAmount,
            CreatedAt = refund.CreatedAt,
            IdempotencyKey = refund.IdempotencyKey
        };
        return Results.Ok(response);
    }

    private static string? ReadString(JsonElement root, string propertyName)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                return property.Value.ValueKind switch
                {
                    JsonValueKind.String => property.Value.GetString(),
                    JsonValueKind.Number => property.Value.GetRawText(),
                    _ => null
                };
            }
        }
        return null;
    }

    private static decimal? ReadAmount(JsonElement root)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (!string.Equals(property.Name, "amount", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var value = property.Value;
            if (value.ValueKind == JsonValueKind.Null)
            {
                return null;
            }
            if (value.ValueKind == JsonValueKind.Number)
            {
                return value.GetDecimal();
            }
            if (value.ValueKind == JsonValueKind.String)
            {
                if (decimal.TryParse(value.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
                {
                    return parsed;
                }
                throw new PaymentValidationException("Refund amount must be a valid number.");
            }
            if (value.ValueKind == JsonValueKind.Object)
            {
                var raw = ReadString(value, "value");
                if (decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
                {
                    return parsed;
                }
                throw new PaymentValidationException("Refund amount must include a numeric value.");
            }
            throw new PaymentValidationException("Refund amount must be a valid number.");
        }
        return null;
    }
}
