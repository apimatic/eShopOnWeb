using System.Net;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        var routes = app.MapGroup("api")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .WithTags("Subscriptions")
            .AddEndpointFilter(async (context, next) =>
            {
                context.HttpContext.Response.Headers.CacheControl = "no-store";
                try
                {
                    return await next(context);
                }
                catch (BillingRequestException ex)
                {
                    return Results.Problem(title: ex.Message, statusCode: ex.StatusCode);
                }
                catch (MaxioException ex)
                {
                    var log = context.HttpContext.RequestServices.GetRequiredService<ILogger<SubscriptionEndpoints>>();
                    log.LogWarning("Subscription billing: {Reason} Upstream status: {UpstreamStatus}.", ex.Message, ex.UpstreamStatus);
                    return ex.UpstreamStatus == HttpStatusCode.UnprocessableEntity
                        ? Results.Problem(title: "The billing provider could not accept the signup.", statusCode: 422)
                        : ex.Retryable
                            ? Results.Problem(title: "Subscription billing is currently unavailable.", statusCode: 503)
                            : Results.Problem(title: "Subscription billing could not complete the request.", statusCode: 502);
                }
            });
        routes.WithMetadata(new ProducesResponseTypeMetadata(401),
            new ProducesResponseTypeMetadata(502, typeof(Microsoft.AspNetCore.Mvc.ProblemDetails), new[] { "application/problem+json" }),
            new ProducesResponseTypeMetadata(503, typeof(Microsoft.AspNetCore.Mvc.ProblemDetails), new[] { "application/problem+json" }));

        routes.MapGet("subscription-plans", async (SubscriptionBilling billing, CancellationToken ct) =>
            Results.Ok(await billing.ListPlansAsync(ct)))
            .Produces<SubscriptionPlansResponse>();

        routes.MapPost("subscriptions", async (SubscribeRequest request, HttpContext context,
            UserManager<ApplicationUser> users, SubscriptionBilling billing, CancellationToken ct) =>
        {
            var user = await users.GetUserAsync(context.User);
            if (user is null) return Results.Unauthorized();

            var (subscription, created) = await billing.SubscribeAsync(user, request, ct);
            return created ? Results.Json(subscription, statusCode: 201) : Results.Ok(subscription);
        })
            .Produces<BillingSubscriptionDto>(201)
            .Produces<BillingSubscriptionDto>()
            .ProducesProblem(400)
            .ProducesProblem(404)
            .ProducesProblem(422);

        routes.MapGet("my-subscriptions", async (HttpContext context, UserManager<ApplicationUser> users,
            SubscriptionBilling billing, CancellationToken ct) =>
        {
            var user = await users.GetUserAsync(context.User);
            return user is null ? Results.Unauthorized() : Results.Ok(await billing.ListMySubscriptionsAsync(user, ct));
        })
            .Produces<MySubscriptionsResponse>();
    }
}
