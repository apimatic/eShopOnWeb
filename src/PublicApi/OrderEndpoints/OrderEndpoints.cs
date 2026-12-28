using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public record PlaceOrderBody(List<OrderLineInput>? Items, ShipToInput? ShipToAddress);
public record PayBody(CardInput? Card, string? PaymentMethodId);
public record RefundBody(string? IdempotencyKey, decimal? Amount);

public class PlaceOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (PlaceOrderBody body, ClaimsPrincipal user, PaymentService svc) =>
                ApiResults.Run(async () =>
                {
                    var view = await svc.PlaceOrderAsync(ApiResults.UserName(user)!, body.Items ?? new(), body.ShipToAddress, default);
                    return view;
                }))
            .WithTags("OrderEndpoints");
    }
}

public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (int orderId, PayBody body, ClaimsPrincipal user, PaymentService svc) =>
                ApiResults.Run(async () => await svc.PayAsync(ApiResults.UserName(user)!, orderId, new PayInput(body.Card, body.PaymentMethodId), default)))
            .WithTags("OrderEndpoints");
    }
}

public class FulfilOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/fulfil",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (int orderId, PaymentService svc) =>
                ApiResults.Run(async () => await svc.FulfilAsync(orderId, default)))
            .WithTags("OrderEndpoints");
    }
}

public class CancelOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/cancel",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (int orderId, PaymentService svc) =>
                ApiResults.Run(async () => await svc.CancelAsync(orderId, default)))
            .WithTags("OrderEndpoints");
    }
}

public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (int orderId, RefundBody body, HttpRequest http, ClaimsPrincipal user, PaymentService svc) =>
                ApiResults.Run(async () =>
                {
                    var key = body.IdempotencyKey ?? http.Headers["Idempotency-Key"].FirstOrDefault();
                    return await svc.RefundAsync(ApiResults.UserName(user)!, orderId, key ?? string.Empty, body.Amount, default);
                }))
            .WithTags("OrderEndpoints");
    }
}

public class MyOrdersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (ClaimsPrincipal user, PaymentService svc) =>
                ApiResults.Run(async () => new { orders = await svc.MyOrdersAsync(ApiResults.UserName(user)!, default) }))
            .WithTags("OrderEndpoints");
    }
}
