using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;
using static Microsoft.eShopWeb.PublicApi.PaymentEndpoints.EndpointHelpers;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>Shopper-scoped order and payment endpoints: place, pay (authorize), refund, list.</summary>
public class OrderEndpoints : IEndpoint
{
    private const string Jwt = JwtBearerDefaults.AuthenticationScheme;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders", [Authorize(AuthenticationSchemes = Jwt)] async (PlaceOrderInput input, ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
        {
            try
            {
                var order = await svc.PlaceOrderAsync(UserName(user), input, ct);
                return Results.Created($"api/my-orders", order);
            }
            catch (PaymentException ex) { return Problem(ex); }
        }).WithTags("OrderEndpoints");

        app.MapPost("api/orders/{orderId:int}/pay", [Authorize(AuthenticationSchemes = Jwt)] async (int orderId, PayInput input, ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
        {
            try { return Results.Ok(await svc.PayAsync(UserName(user), orderId, input, ct)); }
            catch (PaymentException ex) { return Problem(ex); }
        }).WithTags("OrderEndpoints");

        app.MapPost("api/orders/{orderId:int}/refunds", [Authorize(AuthenticationSchemes = Jwt)] async (int orderId, RefundInput input, HttpRequest request, ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
        {
            try
            {
                var (refund, payment) = await svc.RefundAsync(UserName(user), orderId, input, request.Headers["Idempotency-Key"].ToString(), ct);
                return Results.Ok(new { refundId = refund.RefundId, status = refund.Status, amount = refund.Amount, idempotencyKey = refund.IdempotencyKey, payment });
            }
            catch (PaymentException ex) { return Problem(ex); }
        }).WithTags("OrderEndpoints");

        app.MapGet("api/my-orders", [Authorize(AuthenticationSchemes = Jwt)] async (ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
        {
            try { return Results.Ok(await svc.MyOrdersAsync(UserName(user), ct)); }
            catch (PaymentException ex) { return Problem(ex); }
        }).WithTags("OrderEndpoints");
    }
}
