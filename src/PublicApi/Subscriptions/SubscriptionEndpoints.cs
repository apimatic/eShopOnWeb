using System;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionPlansEndpoint : IEndpoint<IResult, SubscriptionEndpointRequest, SubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans", async (HttpContext context, SubscriptionService service) =>
            await HandleAsync(new SubscriptionEndpointRequest(context.User, context.RequestAborted), service))
            .RequireAuthorization()
            .Produces<SubscriptionPlan[]>()
            .WithTags("Subscriptions");
    }

    public async Task<IResult> HandleAsync(SubscriptionEndpointRequest request, SubscriptionService service)
    {
        try
        {
            return Results.Ok(await service.ListPlansAsync(request.CancellationToken));
        }
        catch (MaxioApiException)
        {
            return BillingProviderUnavailable();
        }
        catch (HttpRequestException)
        {
            return BillingProviderUnavailable();
        }
        catch (OperationCanceledException) when (!request.CancellationToken.IsCancellationRequested)
        {
            return BillingProviderUnavailable();
        }
    }

    internal static IResult BillingProviderUnavailable() =>
        Results.Problem("Subscription billing is temporarily unavailable.", statusCode: (int)HttpStatusCode.BadGateway,
            title: "Billing provider unavailable");
}

public sealed class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, SubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions", async (CreateSubscriptionRequest request, HttpContext context, SubscriptionService service) =>
        {
            request.Caller = context.User;
            request.CancellationToken = context.RequestAborted;
            return await HandleAsync(request, service);
        })
            .RequireAuthorization()
            .Produces<MySubscription>(StatusCodes.Status201Created)
            .Produces<MySubscription>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .WithTags("Subscriptions");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, SubscriptionService service)
    {
        try
        {
            var result = await service.SubscribeAsync(request.Caller ?? new ClaimsPrincipal(), request.PlanHandle,
                request.CancellationToken);
            if (result is null) return Results.Unauthorized();
            return result.Created
                ? Results.Created("/api/my-subscriptions", result.Subscription)
                : Results.Ok(result.Subscription);
        }
        catch (ArgumentException)
        {
            return Results.Problem("A valid planHandle is required.", statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid subscription request");
        }
        catch (SubscriptionPlanNotFoundException ex)
        {
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status404NotFound, title: "Plan not found");
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            var detail = ex.Errors.Count == 0 ? "Maxio could not create this subscription." : string.Join(" ", ex.Errors);
            return Results.Problem(detail, statusCode: StatusCodes.Status422UnprocessableEntity,
                title: "Subscription could not be created");
        }
        catch (MaxioApiException)
        {
            return SubscriptionPlansEndpoint.BillingProviderUnavailable();
        }
        catch (HttpRequestException)
        {
            return SubscriptionPlansEndpoint.BillingProviderUnavailable();
        }
        catch (OperationCanceledException) when (!request.CancellationToken.IsCancellationRequested)
        {
            return SubscriptionPlansEndpoint.BillingProviderUnavailable();
        }
    }
}

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, SubscriptionEndpointRequest, SubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions", async (HttpContext context, SubscriptionService service) =>
            await HandleAsync(new SubscriptionEndpointRequest(context.User, context.RequestAborted), service))
            .RequireAuthorization()
            .Produces<MySubscription[]>()
            .WithTags("Subscriptions");
    }

    public async Task<IResult> HandleAsync(SubscriptionEndpointRequest request, SubscriptionService service)
    {
        try
        {
            var subscriptions = await service.ListMySubscriptionsAsync(request.Caller, request.CancellationToken);
            return subscriptions is null ? Results.Unauthorized() : Results.Ok(subscriptions);
        }
        catch (MaxioApiException)
        {
            return SubscriptionPlansEndpoint.BillingProviderUnavailable();
        }
        catch (HttpRequestException)
        {
            return SubscriptionPlansEndpoint.BillingProviderUnavailable();
        }
        catch (OperationCanceledException) when (!request.CancellationToken.IsCancellationRequested)
        {
            return SubscriptionPlansEndpoint.BillingProviderUnavailable();
        }
    }
}

public sealed class SubscriptionEndpointRequest
{
    public SubscriptionEndpointRequest(ClaimsPrincipal caller, CancellationToken cancellationToken)
    {
        Caller = caller;
        CancellationToken = cancellationToken;
    }

    public ClaimsPrincipal Caller { get; }
    public CancellationToken CancellationToken { get; }
}

public sealed class CreateSubscriptionRequest
{
    [JsonPropertyName("planHandle")]
    public string? PlanHandle { get; set; }

    [JsonIgnore]
    public ClaimsPrincipal? Caller { get; set; }

    [JsonIgnore]
    public CancellationToken CancellationToken { get; set; }
}
