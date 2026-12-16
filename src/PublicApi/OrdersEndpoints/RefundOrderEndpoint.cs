using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrdersEndpoints;

public class RefundOrderRequest : RefundOrderInput
{
    [JsonIgnore]
    public string Caller { get; set; } = string.Empty;

    [JsonIgnore]
    public bool IsAdmin { get; set; }
}

/// <summary>
/// Refunds a captured payment, in full or in part, idempotently by caller-supplied key.
/// </summary>
public class RefundOrderEndpoint : IEndpoint<IResult, RefundOrderRequest, IPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, HttpContext httpContext, IPaymentService paymentService) =>
            {
                var request = new RefundOrderRequest();
                if (httpContext.Request.ContentLength is > 0 ||
                    httpContext.Request.Headers.ContainsKey("Transfer-Encoding"))
                {
                    try
                    {
                        var parsed = await JsonSerializer.DeserializeAsync<RefundOrderRequest>(
                            httpContext.Request.Body,
                            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                        if (parsed is not null)
                        {
                            request = parsed;
                        }
                    }
                    catch (JsonException)
                    {
                        return Results.BadRequest(new { error = "The request body is not valid JSON." });
                    }
                }

                request.Caller = httpContext.User.Identity?.Name ?? string.Empty;
                request.IsAdmin = httpContext.User.IsInRole(BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS);
                if (string.IsNullOrWhiteSpace(request.IdempotencyKey))
                {
                    request.IdempotencyKey = httpContext.Request.Headers["Idempotency-Key"].FirstOrDefault();
                }

                return await HandleAsync(orderId, request, paymentService);
            })
            .Produces<RefundDto>()
            .WithTags("OrdersEndpoints");
    }

    public async Task<IResult> HandleAsync(RefundOrderRequest request, IPaymentService paymentService)
    {
        return await HandleAsync(0, request, paymentService);
    }

    private static async Task<IResult> HandleAsync(int orderId, RefundOrderRequest request,
        IPaymentService paymentService)
    {
        var refund = await paymentService.RefundOrderAsync(request.Caller, request.IsAdmin, orderId, request);
        return Results.Ok(refund);
    }
}
