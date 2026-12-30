using System.Net;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionEndpoints : IEndpoint
{
    internal const string PolicyName = "SubscriptionShopper";

    public void AddRoute(IEndpointRouteBuilder app)
    {
        var routes = app.MapGroup("/api")
            .WithTags("Subscriptions")
            .RequireAuthorization(PolicyName)
            .AddEndpointFilter(HandleMaxioErrorsAsync);

        routes.MapGet("/subscription-plans", ListPlansAsync)
            .Produces<SubscriptionPlanDto[]>()
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        routes.MapPost("/subscriptions", SubscribeAsync)
            .Produces<SubscriptionDto>(StatusCodes.Status201Created)
            .Produces<SubscriptionDto>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        routes.MapGet("/my-subscriptions", ListMySubscriptionsAsync)
            .Produces<SubscriptionDto[]>()
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
    }

    private static async Task<IResult> ListPlansAsync(SubscriptionService subscriptions, CancellationToken cancellationToken)
        => Results.Ok(await subscriptions.ListPlansAsync(cancellationToken));

    private static async Task<IResult> ListMySubscriptionsAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> users,
        SubscriptionService subscriptions, CancellationToken cancellationToken)
    {
        var user = await users.GetUserAsync(principal);
        return user == null ? Results.Unauthorized() : Results.Ok(await subscriptions.ListSubscriptionsAsync(user, cancellationToken));
    }

    private static async Task<IResult> SubscribeAsync(SubscribeRequest request, ClaimsPrincipal principal,
        UserManager<ApplicationUser> users, SubscriptionService subscriptions, CancellationToken cancellationToken)
    {
        var handle = request.PlanHandle?.Trim();
        if (string.IsNullOrEmpty(handle))
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "A planHandle is required.");
        }

        var user = await users.GetUserAsync(principal);
        if (user == null)
        {
            return Results.Unauthorized();
        }

        var signup = await subscriptions.SubscribeAsync(user, handle, cancellationToken);
        return signup.Status switch
        {
            SignupStatus.Created => Results.Created("/api/my-subscriptions", signup.Subscription),
            SignupStatus.Existing => Results.Ok(signup.Subscription),
            SignupStatus.PlanUnavailable => Results.Problem(statusCode: StatusCodes.Status404NotFound,
                title: "This subscription plan is unavailable."),
            SignupStatus.EmailRequired => Results.Problem(statusCode: StatusCodes.Status422UnprocessableEntity,
                title: "Add an email address to your account before subscribing."),
            _ => Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Subscription signup is pending confirmation.",
                detail: "Check your subscriptions or repeat this request to check the billing status.")
        };
    }

    private static async ValueTask<object?> HandleMaxioErrorsAsync(EndpointFilterInvocationContext context,
        EndpointFilterDelegate next)
    {
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        try
        {
            return await next(context);
        }
        catch (MaxioException exception)
        {
            var logger = context.HttpContext.RequestServices.GetRequiredService<ILogger<SubscriptionEndpoints>>();
            logger.LogWarning("Maxio billing operation {Operation} failed with upstream status {UpstreamStatus}.",
                exception.Operation, (int?)exception.UpstreamStatus);
            if (exception.Rejected)
            {
                return Results.Problem(statusCode: StatusCodes.Status422UnprocessableEntity,
                    title: "The billing provider rejected the signup details.");
            }

            if (exception.Unavailable || exception.UpstreamStatus == HttpStatusCode.TooManyRequests
                || (int?)exception.UpstreamStatus >= 500)
            {
                return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                    title: "Subscription billing is temporarily unavailable.");
            }

            return Results.Problem(statusCode: StatusCodes.Status502BadGateway,
                title: "The billing provider could not complete the request.");
        }
    }
}
