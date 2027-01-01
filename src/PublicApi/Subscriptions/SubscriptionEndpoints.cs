using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionPlansEndpoint : IEndpoint<IResult, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans", async (ISubscriptionBillingService subscriptions, CancellationToken cancellationToken) =>
            await HandleAsync(subscriptions, cancellationToken))
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .Produces<SubscriptionPlanListResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(ISubscriptionBillingService subscriptions) =>
        HandleAsync(subscriptions, CancellationToken.None);

    private async Task<IResult> HandleAsync(ISubscriptionBillingService subscriptions, CancellationToken cancellationToken)
    {
        try
        {
            return Results.Ok(await subscriptions.GetPlansAsync(cancellationToken));
        }
        catch (MaxioApiException)
        {
            return BillingUnavailable();
        }
    }

    private static IResult BillingUnavailable() => Results.Problem(
        title: "The billing service could not complete the request.",
        statusCode: StatusCodes.Status502BadGateway);
}

public sealed class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, ISubscriptionBillingService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public SubscribeEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions", async (
            SubscribeRequest? request,
            ISubscriptionBillingService subscriptions,
            CancellationToken cancellationToken) =>
                await HandleAsync(request ?? new SubscribeRequest(), subscriptions, cancellationToken))
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .Produces<SubscriptionDetailsResponse>(StatusCodes.Status201Created)
            .Produces<SubscriptionDetailsResponse>(StatusCodes.Status200OK)
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscribeRequest request, ISubscriptionBillingService subscriptions) =>
        HandleAsync(request, subscriptions, CancellationToken.None);

    private async Task<IResult> HandleAsync(
        SubscribeRequest request,
        ISubscriptionBillingService subscriptions,
        CancellationToken cancellationToken)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Results.Unauthorized();
        }

        try
        {
            var result = await subscriptions.SubscribeAsync(userId, request.ProductHandle, cancellationToken);
            return result.IsNew
                ? Results.Created("/api/my-subscriptions", result.Subscription)
                : Results.Ok(result.Subscription);
        }
        catch (InvalidSubscriptionPlanException)
        {
            return Results.BadRequest(new { error = "Choose a plan from the available subscription plans." });
        }
        catch (SubscriptionAccountException)
        {
            return Results.BadRequest(new { error = "The signed-in account needs an email address to subscribe." });
        }
        catch (SubscriptionEnrollmentInProgressException)
        {
            return Results.Conflict(new { error = "This subscription is already being created. Retry shortly." });
        }
        catch (MaxioApiException)
        {
            return Results.Problem(
                title: "The billing service could not complete the request.",
                statusCode: StatusCodes.Status502BadGateway);
        }
        catch (UnauthorizedAccessException)
        {
            return Results.Unauthorized();
        }
    }

    private string? GetUserId() => _httpContextAccessor.HttpContext?.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
}

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, ISubscriptionBillingService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public MySubscriptionsEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions", async (
            ISubscriptionBillingService subscriptions,
            CancellationToken cancellationToken) =>
                await HandleAsync(subscriptions, cancellationToken))
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .Produces<SubscriptionDetailsResponse[]>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(ISubscriptionBillingService subscriptions) =>
        HandleAsync(subscriptions, CancellationToken.None);

    private async Task<IResult> HandleAsync(ISubscriptionBillingService subscriptions, CancellationToken cancellationToken)
    {
        var userId = _httpContextAccessor.HttpContext?.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Results.Unauthorized();
        }

        try
        {
            return Results.Ok(await subscriptions.GetMySubscriptionsAsync(userId, cancellationToken));
        }
        catch (MaxioApiException)
        {
            return Results.Problem(
                title: "The billing service could not complete the request.",
                statusCode: StatusCodes.Status502BadGateway);
        }
    }
}

public sealed class SubscribeRequest
{
    public string? ProductHandle { get; init; }
}
