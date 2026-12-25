using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscribeRequest(string? ProductHandle, bool AcknowledgeInvoiceBilling);

public static class SubscriptionEndpoints
{
    public static void MapSubscriptionEndpoints(this IEndpointRouteBuilder app)
    {
        var routes = app.MapGroup("/api")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .WithTags("Subscriptions");

        routes.MapGet("/subscription-plans", async (SubscriptionService service, HttpContext context, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return await service.GetPlansAsync(ct);
        });

        routes.MapPost("/subscriptions", async (SubscribeRequest request, SubscriptionService service, HttpContext context, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return await service.SubscribeAsync(context.User, request.ProductHandle, request.AcknowledgeInvoiceBilling, ct);
        });

        routes.MapGet("/my-subscriptions", async (SubscriptionService service, HttpContext context, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return await service.GetMineAsync(context.User, ct);
        });
    }
}
