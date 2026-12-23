using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionPlansEndpoint(
    ILogger<SubscriptionPlansEndpoint> logger) : IEndpoint<IResult, MaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans", async (MaxioSubscriptionService service, CancellationToken cancellationToken) =>
                await HandleRequestAsync(service, cancellationToken))
            .RequireAuthorization()
            .Produces<SubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(MaxioSubscriptionService service) =>
        HandleRequestAsync(service, CancellationToken.None);

    private async Task<IResult> HandleRequestAsync(MaxioSubscriptionService service, CancellationToken cancellationToken)
    {
        try
        {
            var plans = await service.GetPlansAsync(cancellationToken);
            return Results.Ok(new SubscriptionPlansResponse(plans));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Results.Problem("The billing service did not respond in time.", statusCode: StatusCodes.Status504GatewayTimeout);
        }
        catch (ApiException exception)
        {
            logger.LogWarning("Maxio catalog request failed with provider status {StatusCode}.", (int)exception.StatusCode);
            return BillingEndpointErrors.ProviderUnavailable();
        }
        catch (SdkException exception)
        {
            logger.LogWarning("Maxio catalog request failed with {ExceptionType}.", exception.GetType().Name);
            return BillingEndpointErrors.ProviderUnavailable();
        }
        catch (TimeoutException)
        {
            return BillingEndpointErrors.ProviderUnavailable();
        }
    }
}

public sealed class CreateSubscriptionEndpoint(
    ILogger<CreateSubscriptionEndpoint> logger) : IEndpoint<IResult, SubscribeRequest, MaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions", async (
                ClaimsPrincipal principal,
                SubscribeRequest request,
                MaxioSubscriptionService service,
                CancellationToken cancellationToken) =>
                await HandleRequestAsync(principal, request, service, cancellationToken))
            .RequireAuthorization()
            .Produces<SubscribeResponse>(StatusCodes.Status200OK)
            .Produces<SubscribeResponse>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscribeRequest request, MaxioSubscriptionService service) =>
        HandleRequestAsync(null, request, service, CancellationToken.None);

    private async Task<IResult> HandleRequestAsync(
        ClaimsPrincipal? principal,
        SubscribeRequest request,
        MaxioSubscriptionService service,
        CancellationToken cancellationToken)
    {
        var userId = principal?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Results.Unauthorized();
        }

        if (request.PlanHandle is { Length: > 255 })
        {
            return Results.Problem("The plan handle is invalid.", statusCode: StatusCodes.Status400BadRequest);
        }

        try
        {
            var response = await service.SubscribeAsync(userId, request.PlanHandle, cancellationToken);
            return response.Created
                ? Results.Created("/api/my-subscriptions", response)
                : Results.Ok(response);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Results.Problem("The billing service did not respond in time.", statusCode: StatusCodes.Status504GatewayTimeout);
        }
        catch (SubscriptionPlanUnavailableException)
        {
            return Results.Problem("The requested plan is not available.", statusCode: StatusCodes.Status400BadRequest);
        }
        catch (SubscriptionAccountIncompleteException)
        {
            return Results.Problem("The account needs an email address before billing can be enabled.", statusCode: StatusCodes.Status422UnprocessableEntity);
        }
        catch (SubscriptionOutcomePendingException)
        {
            return Results.Problem("A previous billing write is still being reconciled. Retry shortly.", statusCode: StatusCodes.Status409Conflict);
        }
        catch (MaxioBillingContractException exception)
        {
            logger.LogWarning("Maxio returned an incomplete billing response ({ExceptionType}).", exception.GetType().Name);
            return BillingEndpointErrors.ProviderUnavailable();
        }
        catch (ApiException exception)
        {
            logger.LogWarning("Maxio subscription request failed with provider status {StatusCode}.", (int)exception.StatusCode);
            return BillingEndpointErrors.ProviderUnavailable();
        }
        catch (SdkException exception)
        {
            logger.LogWarning("Maxio subscription request failed with {ExceptionType}.", exception.GetType().Name);
            return BillingEndpointErrors.ProviderUnavailable();
        }
        catch (TimeoutException)
        {
            return BillingEndpointErrors.ProviderUnavailable();
        }
    }
}

public sealed class MySubscriptionsEndpoint(
    ILogger<MySubscriptionsEndpoint> logger) : IEndpoint<IResult, MaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions", async (
                ClaimsPrincipal principal,
                MaxioSubscriptionService service,
                CancellationToken cancellationToken) =>
                await HandleRequestAsync(principal, service, cancellationToken))
            .RequireAuthorization()
            .Produces<SubscriptionDto[]>()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(MaxioSubscriptionService service) =>
        HandleRequestAsync(null, service, CancellationToken.None);

    private async Task<IResult> HandleRequestAsync(
        ClaimsPrincipal? principal,
        MaxioSubscriptionService service,
        CancellationToken cancellationToken)
    {
        var userId = principal?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Results.Unauthorized();
        }

        try
        {
            var subscriptions = await service.GetMySubscriptionsAsync(userId, cancellationToken);
            return Results.Ok(subscriptions);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Results.Problem("The billing service did not respond in time.", statusCode: StatusCodes.Status504GatewayTimeout);
        }
        catch (ApiException exception)
        {
            logger.LogWarning("Maxio account request failed with provider status {StatusCode}.", (int)exception.StatusCode);
            return BillingEndpointErrors.ProviderUnavailable();
        }
        catch (SdkException exception)
        {
            logger.LogWarning("Maxio account request failed with {ExceptionType}.", exception.GetType().Name);
            return BillingEndpointErrors.ProviderUnavailable();
        }
        catch (MaxioBillingContractException exception)
        {
            logger.LogWarning("Maxio returned an incomplete billing response ({ExceptionType}).", exception.GetType().Name);
            return BillingEndpointErrors.ProviderUnavailable();
        }
        catch (TimeoutException)
        {
            return BillingEndpointErrors.ProviderUnavailable();
        }
    }
}

internal static class BillingEndpointErrors
{
    public static IResult ProviderUnavailable() =>
        Results.Problem("Subscription billing is temporarily unavailable.", statusCode: StatusCodes.Status502BadGateway);
}
