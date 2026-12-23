using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionRoutes : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("api")
            .WithTags("Subscriptions")
            .RequireAuthorization(SubscriptionBillingRegistration.Policy);
        group.WithRequestTimeout(TimeSpan.FromSeconds(25));
        group.AddEndpointFilter<RouteGroupBuilder, BillingEndpointFilter>();

        group.MapGet("subscription-plans", ListPlansAsync)
            .WithName("ListSubscriptionPlans")
            .Produces<IReadOnlyList<SubscriptionPlanDto>>();

        group.MapPost("subscriptions", SubscribeAsync)
            .WithName("CreateSubscription")
            .Produces<SubscriptionDto>(StatusCodes.Status201Created)
            .Produces<SubscriptionDto>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        group.MapGet("my-subscriptions", ListMineAsync)
            .WithName("ListMySubscriptions")
            .Produces<IReadOnlyList<SubscriptionDto>>();
    }

    private static async Task<IResult> ListPlansAsync(HttpContext context, CancellationToken cancellationToken) =>
        Results.Ok(await GetBilling(context).ListPlansAsync(cancellationToken));

    private static async Task<IResult> SubscribeAsync(
        SubscribeRequest request, HttpContext context, UserManager<ApplicationUser> users,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.Problem("A plan handle is required.", statusCode: StatusCodes.Status400BadRequest);
        }

        var user = await users.GetUserAsync(context.User);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        var result = await GetBilling(context).SubscribeAsync(user, request.PlanHandle, cancellationToken);
        return Results.Json(result.Subscription, statusCode: result.Created
            ? StatusCodes.Status201Created : StatusCodes.Status200OK);
    }

    private static async Task<IResult> ListMineAsync(
        HttpContext context, UserManager<ApplicationUser> users, CancellationToken cancellationToken)
    {
        var user = await users.GetUserAsync(context.User);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        return Results.Ok(await GetBilling(context).ListMineAsync(user.Id, cancellationToken));
    }

    private static SubscriptionBillingService GetBilling(HttpContext context) =>
        context.RequestServices.GetService<SubscriptionBillingService>() ??
        throw new BillingFailure(StatusCodes.Status503ServiceUnavailable, "Subscription billing is unavailable.");
}

internal sealed class BillingEndpointFilter(ILogger<BillingEndpointFilter> logger) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        try
        {
            return await next(context);
        }
        catch (BillingFailure failure)
        {
            if (failure.Status == StatusCodes.Status502BadGateway)
            {
                logger.LogWarning("Maxio could not supply required data for {Route}.", context.HttpContext.Request.Path);
            }

            return Results.Problem(failure.Message, statusCode: failure.Status);
        }
        catch (SdkException exception)
        {
            var status = (exception as ApiException)?.StatusCode;
            logger.LogWarning("Maxio request failed for {Route}. Failure {Failure}. Status {Status}. Provider request {ProviderRequestId}.",
                context.HttpContext.Request.Path, exception.GetType().Name, status,
                SubscriptionBillingService.ProviderRequestId(exception));
            return exception switch
            {
                SdkTimeoutException => Results.Problem("The billing service timed out.", statusCode: StatusCodes.Status504GatewayTimeout),
                ApiException { StatusCode: HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable } =>
                    Results.Problem("The billing service is temporarily unavailable.", statusCode: StatusCodes.Status503ServiceUnavailable),
                ApiException { StatusCode: HttpStatusCode.UnprocessableEntity } =>
                    Results.Problem("The billing service could not accept the enrollment.", statusCode: StatusCodes.Status422UnprocessableEntity),
                _ => Results.Problem("The billing service could not complete the request.", statusCode: StatusCodes.Status502BadGateway)
            };
        }
        catch (Exception exception) when (exception is DbUpdateException or SqlException)
        {
            logger.LogError("The billing claim store is unavailable for {Route}. Failure {Failure}.",
                context.HttpContext.Request.Path, exception.GetType().Name);
            return Results.Problem("Subscription billing is temporarily unavailable.", statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }
}
