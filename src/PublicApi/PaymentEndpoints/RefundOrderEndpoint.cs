using System.IO;
using System.Linq;
using System.Text.Json;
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

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>
/// Refunds a captured payment in full or in part, idempotently by caller-supplied key.
/// </summary>
public class RefundOrderEndpoint : IEndpoint
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, HttpContext httpContext, IPaymentService paymentService, CancellationToken cancellationToken) =>
            {
                var buyerId = httpContext.User.Identity?.Name ?? string.Empty;

                RefundRequest request;
                using (var reader = new StreamReader(httpContext.Request.Body))
                {
                    var body = await reader.ReadToEndAsync(cancellationToken);
                    if (string.IsNullOrWhiteSpace(body))
                    {
                        request = new RefundRequest();
                    }
                    else
                    {
                        try
                        {
                            request = JsonSerializer.Deserialize<RefundRequest>(body, JsonOptions) ?? new RefundRequest();
                        }
                        catch (JsonException)
                        {
                            throw new PaymentException(400, "The request body is not valid JSON.");
                        }
                    }
                }

                var headerKey = httpContext.Request.Headers["Idempotency-Key"].FirstOrDefault()
                    ?? httpContext.Request.Headers["X-Idempotency-Key"].FirstOrDefault();
                var idempotencyKey = request.ResolveIdempotencyKey(headerKey) ?? string.Empty;

                var result = await paymentService.RefundOrderAsync(
                    buyerId,
                    orderId,
                    request.ResolveAmount(),
                    idempotencyKey,
                    request.ResolveReason(),
                    cancellationToken);

                return Results.Ok(result);
            })
            .Produces<RefundResultDto>()
            .WithTags("PaymentEndpoints");
    }
}
