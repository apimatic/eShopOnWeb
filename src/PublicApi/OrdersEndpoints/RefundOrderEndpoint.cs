using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;
using Microsoft.eShopWeb.PublicApi.Payments;

namespace Microsoft.eShopWeb.PublicApi.OrdersEndpoints;

public class RefundOrderEndpoint : IEndpoint<IResult, RefundOrderRequest, PaymentService>
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly IHttpContextAccessor _httpContextAccessor;

    public RefundOrderEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, HttpContext httpContext, PaymentService paymentService) =>
            {
                var request = await ReadRequestAsync(httpContext);
                request.OrderId = orderId;
                if (string.IsNullOrWhiteSpace(request.ResolveIdempotencyKey()))
                {
                    request.IdempotencyKey = httpContext.Request.Headers["Idempotency-Key"].FirstOrDefault()
                        ?? httpContext.Request.Headers["X-Idempotency-Key"].FirstOrDefault()
                        ?? httpContext.Request.Headers["PayPal-Request-Id"].FirstOrDefault();
                }

                return await HandleAsync(request, paymentService);
            })
            .Produces<RefundOrderResponse>()
            .WithTags("Orders");
    }

    public async Task<IResult> HandleAsync(RefundOrderRequest request, PaymentService paymentService)
    {
        var username = EndpointIdentity.GetUsername(_httpContextAccessor);
        if (string.IsNullOrWhiteSpace(username))
        {
            return Results.Unauthorized();
        }

        var cancellationToken = _httpContextAccessor.HttpContext?.RequestAborted ?? default;
        var response = await paymentService.RefundOrderAsync(username, request, cancellationToken);
        return Results.Ok(response);
    }

    private static async Task<RefundOrderRequest> ReadRequestAsync(HttpContext httpContext)
    {
        using var reader = new StreamReader(httpContext.Request.Body);
        var body = await reader.ReadToEndAsync(httpContext.RequestAborted);
        if (string.IsNullOrWhiteSpace(body))
        {
            return new RefundOrderRequest();
        }

        try
        {
            return JsonSerializer.Deserialize<RefundOrderRequest>(body, JsonOptions) ?? new RefundOrderRequest();
        }
        catch (JsonException)
        {
            throw new PaymentOperationException(400, "VALIDATION_ERROR", "The refund request body is not valid JSON.");
        }
    }
}

