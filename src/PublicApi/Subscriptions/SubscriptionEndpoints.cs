using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionPlansRequest
{
    public CancellationToken CancellationToken { get; init; }
}

public sealed class SubscribeToPlanRequest
{
    public string ProductHandle { get; set; } = string.Empty;
    internal ClaimsPrincipal? Principal { get; set; }
    internal CancellationToken CancellationToken { get; set; }
}

public sealed class MySubscriptionsRequest
{
    public ClaimsPrincipal? Principal { get; init; }
    public CancellationToken CancellationToken { get; init; }
}

public sealed class SubscriptionPlansEndpoint : IEndpoint<IResult, SubscriptionPlansRequest, SubscriptionBillingService>
{
    private readonly ILogger<SubscriptionPlansEndpoint> _logger;

    public SubscriptionPlansEndpoint(ILogger<SubscriptionPlansEndpoint> logger)
    {
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans", async (
                SubscriptionBillingService billingService,
                CancellationToken cancellationToken) => await HandleAsync(
                new SubscriptionPlansRequest { CancellationToken = cancellationToken },
                billingService).ConfigureAwait(false))
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .Produces<SubscriptionPlan[]>()
            .WithTags("Subscriptions");
    }

    public async Task<IResult> HandleAsync(SubscriptionPlansRequest request, SubscriptionBillingService billingService)
    {
        try
        {
            var plans = await billingService.GetPlansAsync(request.CancellationToken).ConfigureAwait(false);
            return Results.Ok(plans);
        }
        catch (Exception exception) when (SubscriptionEndpointErrors.IsBillingFailure(exception, request.CancellationToken))
        {
            return SubscriptionEndpointErrors.ToResult(exception, _logger);
        }
    }
}

public sealed class CreateSubscriptionEndpoint : IEndpoint<IResult, SubscribeToPlanRequest, SubscriptionBillingService>
{
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ILogger<CreateSubscriptionEndpoint> _logger;

    public CreateSubscriptionEndpoint(UserManager<ApplicationUser> userManager, ILogger<CreateSubscriptionEndpoint> logger)
    {
        _userManager = userManager;
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions", async (
                [FromBody] SubscribeToPlanRequest request,
                ClaimsPrincipal principal,
                SubscriptionBillingService billingService,
                CancellationToken cancellationToken) =>
            {
                request.Principal = principal;
                request.CancellationToken = cancellationToken;
                return await HandleAsync(request, billingService).ConfigureAwait(false);
            })
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .Produces<SubscriptionDetails>()
            .WithTags("Subscriptions");
    }

    public async Task<IResult> HandleAsync(SubscribeToPlanRequest request, SubscriptionBillingService billingService)
    {
        if (string.IsNullOrWhiteSpace(request.ProductHandle) || request.ProductHandle.Length > 256)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["productHandle"] = new[] { "A valid product handle is required." }
            });
        }

        var user = await SubscriptionEndpointErrors.ResolveCurrentUserAsync(request.Principal!, _userManager).ConfigureAwait(false);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        try
        {
            var subscription = await billingService.SubscribeAsync(user, request.ProductHandle, request.CancellationToken)
                .ConfigureAwait(false);
            return Results.Ok(subscription);
        }
        catch (SubscriptionPlanNotFoundException)
        {
            return Results.NotFound(new { error = "The selected subscription plan is not available." });
        }
        catch (EnrollmentInProgressException)
        {
            return Results.Conflict(new { error = "Subscription enrollment is being reconciled. Retry shortly." });
        }
        catch (SubscriptionConflictException exception)
        {
            return Results.Conflict(new { error = exception.Message });
        }
        catch (Exception exception) when (SubscriptionEndpointErrors.IsBillingFailure(exception, request.CancellationToken))
        {
            return SubscriptionEndpointErrors.ToResult(exception, _logger);
        }
    }
}

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, MySubscriptionsRequest, SubscriptionBillingService>
{
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ILogger<MySubscriptionsEndpoint> _logger;

    public MySubscriptionsEndpoint(UserManager<ApplicationUser> userManager, ILogger<MySubscriptionsEndpoint> logger)
    {
        _userManager = userManager;
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions", async (
                ClaimsPrincipal principal,
                SubscriptionBillingService billingService,
                CancellationToken cancellationToken) => await HandleAsync(
                new MySubscriptionsRequest { Principal = principal, CancellationToken = cancellationToken },
                billingService).ConfigureAwait(false))
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .Produces<SubscriptionDetails[]>()
            .WithTags("Subscriptions");
    }

    public async Task<IResult> HandleAsync(MySubscriptionsRequest request, SubscriptionBillingService billingService)
    {
        var user = await SubscriptionEndpointErrors.ResolveCurrentUserAsync(request.Principal!, _userManager).ConfigureAwait(false);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        try
        {
            var subscriptions = await billingService.GetMySubscriptionsAsync(user, request.CancellationToken).ConfigureAwait(false);
            return Results.Ok(subscriptions);
        }
        catch (Exception exception) when (SubscriptionEndpointErrors.IsBillingFailure(exception, request.CancellationToken))
        {
            return SubscriptionEndpointErrors.ToResult(exception, _logger);
        }
    }
}

internal static class SubscriptionEndpointErrors
{
    public static async Task<ApplicationUser?> ResolveCurrentUserAsync(
        ClaimsPrincipal principal,
        UserManager<ApplicationUser> userManager)
    {
        if (principal.Identity?.IsAuthenticated != true || string.IsNullOrWhiteSpace(principal.Identity.Name))
        {
            return null;
        }

        return await userManager.FindByNameAsync(principal.Identity.Name).ConfigureAwait(false);
    }

    public static bool IsBillingFailure(Exception exception, CancellationToken cancellationToken)
    {
        return exception is MaxioApiException or HttpRequestException or JsonException ||
               (exception is TaskCanceledException && !cancellationToken.IsCancellationRequested);
    }

    public static IResult ToResult(Exception exception, ILogger logger)
    {
        if (exception is MaxioApiException maxioException)
        {
            logger.LogWarning(
                "Maxio operation {Operation} failed with HTTP status {StatusCode}.",
                maxioException.Operation,
                maxioException.StatusCode);
            return Results.Problem(
                statusCode: StatusCodes.Status502BadGateway,
                title: "Subscription billing is temporarily unavailable.");
        }

        logger.LogWarning(exception, "The Maxio billing service could not be reached or returned an invalid response.");
        return Results.Problem(
            statusCode: StatusCodes.Status503ServiceUnavailable,
            title: "Subscription billing is temporarily unavailable.");
    }
}
