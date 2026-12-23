using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated shopper to a subscription plan
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest?, Subscriber, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest? request, ClaimsPrincipal user, ICurrentSubscriberProvider subscribers, ISubscriptionService subscriptionService) =>
            {
                var subscriber = await subscribers.GetAsync(user);
                if (subscriber is null)
                {
                    return Results.Unauthorized();
                }

                return await HandleAsync(request, subscriber, subscriptionService);
            })
            .AddEndpointFilter<BillingExceptionFilter>()
            .Accepts<CreateSubscriptionRequest>("application/json")
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest? request, Subscriber subscriber, ISubscriptionService subscriptionService)
    {
        if (!TryReadPlan(request, out var plan, out var errors))
        {
            return Results.ValidationProblem(errors);
        }

        var response = new CreateSubscriptionResponse(request!.CorrelationId());

        // Deliberately not tied to the request's cancellation: an enrolment that has started is carried through
        // even if the caller disconnects (which is exactly what a double-click does to the first request). It is
        // bounded by its own deadline instead.
        var result = await BillingCall.WithDeadlineAsync(BillingCall.SubscribeDeadline, CancellationToken.None,
            deadline => subscriptionService.SubscribeAsync(subscriber, plan!, deadline));

        response.Subscription = SubscriptionDto.From(result.Subscription);
        response.Created = result.Created;

        // Repeating the request is safe and reports the same subscription: 201 the first time, 200 afterwards.
        return result.Created
            ? Results.Created("api/my-subscriptions", response)
            : Results.Ok(response);
    }

    private static bool TryReadPlan(CreateSubscriptionRequest? request, out PlanSelector? plan, out Dictionary<string, string[]> errors)
    {
        plan = null;
        errors = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        const string handleField = "planHandle";
        const string idField = "planId";

        var handle = FirstNonBlank(request?.PlanHandle, request?.ProductHandle);
        var id = request?.PlanId ?? request?.ProductId;

        if (HaveDifferentValues(request?.PlanHandle, request?.ProductHandle))
        {
            errors[handleField] = new[] { "planHandle and its alias productHandle were both supplied with different values." };
        }
        else if (request?.PlanId is not null && request.ProductId is not null && request.PlanId != request.ProductId)
        {
            errors[idField] = new[] { "planId and its alias productId were both supplied with different values." };
        }
        else if (handle is null && id is null)
        {
            errors[handleField] = new[] { "Specify the plan to subscribe to: planHandle (preferred) or planId, as listed by GET api/subscription-plans." };
        }
        else if (handle is not null && id is not null)
        {
            errors[handleField] = new[] { "Specify either planHandle or planId, not both." };
        }
        else if (id is <= 0)
        {
            errors[idField] = new[] { "planId must be a positive number." };
        }
        else if (handle is { Length: > 255 })
        {
            errors[handleField] = new[] { "planHandle is too long." };
        }

        if (errors.Count > 0)
        {
            return false;
        }

        plan = handle is not null ? PlanSelector.ByHandle(handle) : PlanSelector.ById(id!.Value);
        return true;
    }

    private static string? FirstNonBlank(string? first, string? second) =>
        !string.IsNullOrWhiteSpace(first) ? first.Trim()
        : !string.IsNullOrWhiteSpace(second) ? second.Trim()
        : null;

    private static bool HaveDifferentValues(string? first, string? second) =>
        !string.IsNullOrWhiteSpace(first)
        && !string.IsNullOrWhiteSpace(second)
        && !string.Equals(first.Trim(), second.Trim(), StringComparison.OrdinalIgnoreCase);
}
