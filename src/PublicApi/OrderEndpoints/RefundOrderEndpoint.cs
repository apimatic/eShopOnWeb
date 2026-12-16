using System.Linq;
using System.Text.Json;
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

public class RefundOrderEndpoint : IEndpoint<IResult, RefundOrderRequest, IPaymentService>
{
    private static readonly JsonSerializerOptions RefundJsonOptions = new()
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
            (int orderId, HttpContext httpContext, IPaymentService paymentService) =>
            {
                RefundOrderRequest request;
                if (httpContext.Request.ContentLength is > 0 || httpContext.Request.HasJsonContentType())
                {
                    try
                    {
                        request = await httpContext.Request.ReadFromJsonAsync<RefundOrderRequest>(RefundJsonOptions) ?? new RefundOrderRequest();
                    }
                    catch (JsonException)
                    {
                        throw new BusinessRuleException("The refund request body is not valid JSON.");
                    }
                }
                else
                {
                    request = new RefundOrderRequest();
                }

                request.OrderId = orderId;
                return await HandleAsync(request, paymentService);
            })
            .Produces(StatusCodes.Status201Created)
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(RefundOrderRequest request, IPaymentService paymentService)
    {
        var orderId = request.OrderId;
        var httpContext = _httpContextAccessor.HttpContext;
        var isAdministrator = httpContext?.User?.IsInRole(BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS) == true;
        if (!isAdministrator)
        {
            var shopperId = PaymentApiMapper.GetShopperId(httpContext);
            var shopperOrders = await paymentService.GetOrdersAsync(shopperId);
            if (!shopperOrders.Any(o => o.Id == orderId))
            {
                throw new EntityNotFoundException($"Order {orderId} was not found.");
            }
        }

        var idempotencyKey = ResolveIdempotencyKey(request);
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new BusinessRuleException("A caller-supplied idempotency key is required. Provide idempotencyKey in the body or an Idempotency-Key header.");
        }

        var amount = request.ResolveAmount();
        var note = request.ResolveNote();

        var alreadyExisted = (await paymentService.GetRefundsAsync(orderId))
            .Any(r => string.Equals(r.IdempotencyKey, idempotencyKey, System.StringComparison.Ordinal));

        var refund = await paymentService.RefundOrderAsync(orderId, amount, idempotencyKey, note);
        var response = PaymentApiMapper.ToRefund(refund);

        return alreadyExisted
            ? Results.Ok(response)
            : Results.Created($"api/orders/{orderId}/refunds/{refund.Id}", response);
    }

    private string? ResolveIdempotencyKey(RefundOrderRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.IdempotencyKey))
        {
            return request.IdempotencyKey.Trim();
        }

        if (!string.IsNullOrWhiteSpace(request.IdempotencyKeySnake))
        {
            return request.IdempotencyKeySnake.Trim();
        }

        var headers = _httpContextAccessor.HttpContext?.Request.Headers;
        if (headers == null)
        {
            return null;
        }

        foreach (var name in new[] { "Idempotency-Key", "X-Idempotency-Key", "PayPal-Request-Id" })
        {
            if (headers.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value))
            {
                return value.ToString().Trim();
            }
        }

        return null;
    }
}
