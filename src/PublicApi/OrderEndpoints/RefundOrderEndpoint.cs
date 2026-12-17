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
using Microsoft.eShopWeb.Infrastructure.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class RefundOrderEndpoint : IEndpoint
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, HttpContext httpContext, OrderPaymentService service, CancellationToken cancellationToken) =>
            {
                var shopperId = UserIdentity.RequireShopper(httpContext.User);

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
                            throw new PaymentOperationException(400, "Invalid JSON request body.");
                        }
                    }
                }

                request ??= new RefundOrderRequest();
                var idempotencyKey = request.IdempotencyKey ?? request.Key;
                if (string.IsNullOrWhiteSpace(idempotencyKey))
                {
                    idempotencyKey = httpContext.Request.Headers["Idempotency-Key"].FirstOrDefault()
                        ?? httpContext.Request.Headers["X-Idempotency-Key"].FirstOrDefault();
                }

                var input = new RefundInput
                {
                    Amount = request.Amount,
                    IdempotencyKey = idempotencyKey,
                    Reason = request.Reason ?? request.NoteToPayer
                };

                var result = await service.RefundOrderAsync(shopperId, orderId, input, cancellationToken);
                return result.Created
                    ? Results.Created($"api/orders/{orderId}/refunds/{result.Refund.RefundId}", result.Refund)
                    : Results.Ok(result.Refund);
            })
            .Produces<RefundDto>(StatusCodes.Status201Created)
            .Produces<RefundDto>(StatusCodes.Status200OK)
            .WithTags("OrderEndpoints");
    }
}


