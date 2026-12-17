using System.Linq;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class RefundOrderEndpoint : IEndpoint<IResult, RefundOrderRequest, PaymentService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public RefundOrderEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundOrderRequest request, PaymentService paymentService) =>
            {
                request.OrderId = orderId;
                return await HandleAsync(request, paymentService);
            })
            .Produces<RefundResult>(StatusCodes.Status200OK)
            .Produces<RefundResult>(StatusCodes.Status201Created)
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(RefundOrderRequest request, PaymentService paymentService)
    {
        try
        {
            var httpContext = _httpContextAccessor.HttpContext;
            var callerId = EndpointHelpers.GetCallerId(httpContext);
            var isAdmin = EndpointHelpers.IsAdmin(httpContext?.User);
            var headerKey = httpContext?.Request.Headers["Idempotency-Key"].FirstOrDefault()
                ?? httpContext?.Request.Headers["IdempotencyKey"].FirstOrDefault()
                ?? httpContext?.Request.Headers["X-Idempotency-Key"].FirstOrDefault()
                ?? httpContext?.Request.Headers["PayPal-Request-Id"].FirstOrDefault();
            var idempotencyKey = !string.IsNullOrWhiteSpace(request.IdempotencyKey)
                ? request.IdempotencyKey!
                : !string.IsNullOrWhiteSpace(request.idempotency_key)
                    ? request.idempotency_key!
                    : !string.IsNullOrWhiteSpace(request.Key)
                        ? request.Key!
                        : headerKey ?? string.Empty;

            var input = new RefundInput
            {
                Amount = request.Amount,
                IdempotencyKey = idempotencyKey,
                NoteToPayer = request.NoteToPayer ?? request.note_to_payer ?? request.Reason
            };

            var result = await paymentService.RefundOrderAsync(callerId, isAdmin, request.OrderId, input);
            return Results.Ok(result);
        }
        catch (PaymentOperationException ex)
        {
            return EndpointHelpers.Error(ex);
        }
    }
}

public class RefundOrderRequest : BaseRequest
{
    [JsonIgnore]
    public int OrderId { get; set; }

    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public decimal? Amount { get; set; }

    public string? IdempotencyKey { get; set; }
    public string? Key { get; set; }
    public string? idempotency_key { get; set; }
    public string? NoteToPayer { get; set; }
    public string? note_to_payer { get; set; }
    public string? Reason { get; set; }
}
