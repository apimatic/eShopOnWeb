using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class SubscriptionEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        var routes = app.MapGroup("/api")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .WithTags("SubscriptionEndpoints")
            .AddEndpointFilter<SubscriptionEndpointFilter>();

        routes.MapGet("/subscription-plans", ListPlansAsync)
            .Produces<SubscriptionPlansResponse>();
        routes.MapPost("/subscriptions", SubscribeAsync)
            .Produces<SubscriptionDto>(StatusCodes.Status201Created)
            .Produces<SubscriptionDto>(StatusCodes.Status202Accepted)
            .Produces<SubscriptionDto>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);
        routes.MapGet("/my-subscriptions", ListSubscriptionsAsync)
            .Produces<MySubscriptionsResponse>();
    }

    private static async Task<IResult> ListPlansAsync(SubscriptionService service, CancellationToken cancellationToken)
        => Results.Ok(await service.ListPlansAsync(cancellationToken));

    private static async Task<IResult> SubscribeAsync(SubscribeRequest request, ClaimsPrincipal principal,
        UserManager<ApplicationUser> users, SubscriptionService service, CancellationToken cancellationToken)
    {
        var planHandle = request.PlanHandle?.Trim();
        if (string.IsNullOrEmpty(planHandle))
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "A planHandle is required.");
        }

        var user = await FindUserAsync(principal, users);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict,
                title: "Add an email address to your account before subscribing.");
        }

        var (subscription, created) = await service.SubscribeAsync(user, planHandle, cancellationToken);
        if (subscription is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Subscription plan unavailable.");
        }

        if (subscription.State == "pending")
        {
            return Results.Accepted("/api/my-subscriptions", subscription);
        }

        return created ? Results.Created((string?)null, subscription) : Results.Ok(subscription);
    }

    private static async Task<IResult> ListSubscriptionsAsync(ClaimsPrincipal principal,
        UserManager<ApplicationUser> users, SubscriptionService service, CancellationToken cancellationToken)
    {
        var user = await FindUserAsync(principal, users);
        return user is null ? Results.Unauthorized() : Results.Ok(await service.ListSubscriptionsAsync(user, cancellationToken));
    }

    private static Task<ApplicationUser?> FindUserAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> users)
        => principal.Identity?.Name is { Length: > 0 } username
            ? users.FindByNameAsync(username)
            : Task.FromResult<ApplicationUser?>(null);
}

internal sealed class SubscriptionEndpointFilter(ILogger<SubscriptionEndpointFilter> logger) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        try
        {
            return await next(context);
        }
        catch (MaxioException exception)
        {
            logger.LogWarning("Billing request failed. {Reason} Upstream status: {UpstreamStatus}",
                exception.Message, exception.UpstreamStatus);
            return Results.Problem(statusCode: exception.StatusCode, title: exception.StatusCode == StatusCodes.Status422UnprocessableEntity
                ? "Maxio could not complete the signup."
                : "Subscription billing is temporarily unavailable.");
        }
    }
}
