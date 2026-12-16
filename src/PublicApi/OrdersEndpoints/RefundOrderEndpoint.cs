using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text;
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
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrdersEndpoints;

/// <summary>
/// Refunds a captured payment in full or in part. The caller supplies an idempotency key
/// in the body (idempotencyKey) or in an Idempotency-Key header.
/// </summary>
public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, HttpContext httpContext, ClaimsPrincipal user, IPaymentService paymentService) =>
            {
                return await HandleAsync(orderId, httpContext, user, paymentService);
            })
            .Produces<RefundOrderResponse>()
            .WithTags("OrdersEndpoints");
    }

    private static async Task<IResult> HandleAsync(int orderId, HttpContext httpContext, ClaimsPrincipal user,
        IPaymentService paymentService)
    {
        string? body = null;
        using (var reader = new StreamReader(httpContext.Request.Body, Encoding.UTF8))
        {
            body = await reader.ReadToEndAsync();
        }

        decimal? amount = null;
        string? idempotencyKey = null;
        string? note = null;

        if (!string.IsNullOrWhiteSpace(body))
        {
            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(body);
            }
            catch (JsonException)
            {
                throw new PaymentOperationException(400, "Request body must be valid JSON.");
            }

            using (document)
            {
                var root = document.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    if (TryGetProperty(root, "idempotencyKey", out var keyElement)
                        || TryGetProperty(root, "idempotency_key", out keyElement)
                        || TryGetProperty(root, "requestId", out keyElement))
                    {
                        idempotencyKey = keyElement.ValueKind == JsonValueKind.String
                            ? keyElement.GetString()
                            : keyElement.ToString();
                    }

                    if (TryGetProperty(root, "note", out var noteElement)
                        || TryGetProperty(root, "noteToPayer", out noteElement)
                        || TryGetProperty(root, "reason", out noteElement))
                    {
                        note = noteElement.ValueKind == JsonValueKind.String
                            ? noteElement.GetString()
                            : noteElement.ToString();
                    }

                    var fullRefund = false;
                    if (TryGetProperty(root, "fullRefund", out var fullElement))
                    {
                        fullRefund = fullElement.ValueKind == JsonValueKind.True
                            || (fullElement.ValueKind == JsonValueKind.String
                                && bool.TryParse(fullElement.GetString(), out var parsedFull) && parsedFull);
                    }

                    if (!fullRefund && (TryGetProperty(root, "amount", out var amountElement)
                        || TryGetProperty(root, "refundAmount", out amountElement)))
                    {
                        amount = ParseAmount(amountElement);
                    }
                }
            }
        }

        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            idempotencyKey = httpContext.Request.Headers["Idempotency-Key"].FirstOrDefault()
                ?? httpContext.Request.Headers["X-Idempotency-Key"].FirstOrDefault()
                ?? httpContext.Request.Headers["PayPal-Request-Id"].FirstOrDefault();
        }
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new PaymentOperationException(400,
                "An idempotency key is required (idempotencyKey in the body or an Idempotency-Key header).");
        }

        var result = await paymentService.RefundOrderAsync(user.GetBuyerId(), orderId, amount,
            idempotencyKey!, note, CancellationToken.None);
        var response = new RefundOrderResponse
        {
            RefundId = result.Refund.RefundId,
            Refund = result.Refund,
            Order = result.Order
        };
        return Results.Ok(response);
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.TryGetProperty(name, out value))
        {
            return true;
        }
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static decimal? ParseAmount(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Null || element.ValueKind == JsonValueKind.Undefined)
        {
            return null;
        }
        if (element.ValueKind == JsonValueKind.Number)
        {
            if (element.TryGetDecimal(out var number))
            {
                return number;
            }
            throw new PaymentOperationException(400, "Refund amount is invalid.");
        }
        if (element.ValueKind == JsonValueKind.String)
        {
            var raw = element.GetString();
            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }
            if (decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
            {
                return parsed;
            }
            throw new PaymentOperationException(400, "Refund amount is invalid.");
        }
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (TryGetProperty(element, "value", out var valueElement))
            {
                return ParseAmount(valueElement);
            }
            if (TryGetProperty(element, "amount", out var amountElement))
            {
                return ParseAmount(amountElement);
            }
        }
        throw new PaymentOperationException(400, "Refund amount is invalid.");
    }
}
