using System;
using System.Net.Http;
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
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscriptionPlan(string Handle, string Name, string? Description, long PriceInCents, string Currency,
    int Interval, string IntervalUnit);

public sealed record SubscribeRequest(string? PlanHandle);

public sealed record AccountSubscription(long Id, string PlanHandle, string PlanName, long PriceInCents, string Currency,
    int Interval, string IntervalUnit, string State, DateTimeOffset? NextBillingAt);

public sealed class SubscriptionEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        var routes = app.MapGroup("/api")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .WithTags("SubscriptionEndpoints")
            .AddEndpointFilter<SubscriptionErrorFilter>();

        routes.MapGet("/subscription-plans", ListPlansAsync)
            .Produces<SubscriptionPlan[]>();
        routes.MapPost("/subscriptions", SubscribeAsync)
            .Produces<AccountSubscription>(StatusCodes.Status201Created)
            .Produces<AccountSubscription>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);
        routes.MapGet("/my-subscriptions", ListSubscriptionsAsync)
            .Produces<AccountSubscription[]>();
    }

    private static async Task<IResult> ListPlansAsync(SubscriptionBilling billing, CancellationToken cancellationToken) =>
        Results.Ok(await billing.ListPlansAsync(cancellationToken));

    private static async Task<IResult> SubscribeAsync(SubscribeRequest request, ClaimsPrincipal principal,
        UserManager<ApplicationUser> users, SubscriptionBilling billing, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "A plan handle is required.");
        }

        var user = await users.GetUserAsync(principal);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            return Results.Problem(statusCode: StatusCodes.Status422UnprocessableEntity,
                title: "Your account needs an email address to subscribe.");
        }

        var enrollment = await billing.SubscribeAsync(user, user.Email, request.PlanHandle.Trim(), cancellationToken);
        if (enrollment is not { } result)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "The subscription plan is unavailable.");
        }

        return result.Created
            ? Results.Json(result.Subscription, statusCode: StatusCodes.Status201Created)
            : Results.Ok(result.Subscription);
    }

    private static async Task<IResult> ListSubscriptionsAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> users,
        SubscriptionBilling billing, CancellationToken cancellationToken)
    {
        var user = await users.GetUserAsync(principal);
        return user is null
            ? Results.Unauthorized()
            : Results.Ok(await billing.ListSubscriptionsAsync(user, cancellationToken));
    }
}

internal sealed class SubscriptionErrorFilter(ILogger<SubscriptionErrorFilter> logger) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        try
        {
            return await next(context);
        }
        catch (MaxioException ex)
        {
            logger.LogWarning("Maxio billing operation {Operation} failed with provider status {ProviderStatus}.",
                ex.Operation, ex.ProviderStatus);
            var title = ex.Status == StatusCodes.Status422UnprocessableEntity
                ? "The billing provider declined the subscription request."
                : "The billing provider could not complete the request.";
            return Results.Problem(statusCode: ex.Status, title: title);
        }
    }
}

internal static class SubscriptionServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MaxioOptions>(configuration.GetSection("Maxio"));
        services.AddHttpClient<MaxioClient>(client =>
            {
                client.Timeout = TimeSpan.FromSeconds(15);
                client.MaxResponseContentBufferSize = 8 * 1024 * 1024;
            })
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            .RemoveAllLoggers();
        services.AddScoped<SubscriptionBilling>();
        return services;
    }
}
