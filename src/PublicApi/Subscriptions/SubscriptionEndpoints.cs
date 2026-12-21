using System;
using System.Collections.Generic;
using System.Net;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>Response for GET /api/subscription-plans.</summary>
public sealed class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId) { }
    public ListSubscriptionPlansResponse() { }

    public IReadOnlyList<SubscriptionPlanDto> Plans { get; set; } = Array.Empty<SubscriptionPlanDto>();
}

/// <summary>Request for POST /api/subscriptions. The subscriber identity comes from the JWT.</summary>
public sealed class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Preferred plan selector; omit to subscribe to the default plan in the family.</summary>
    public string? PlanHandle { get; set; }

    /// <summary>Alias for planHandle, for clients that think in Maxio product terms.</summary>
    public string? ProductHandle { get; set; }

    /// <summary>Alternate selector by Maxio product id.</summary>
    public long? PlanId { get; set; }
}

/// <summary>Response for POST /api/subscriptions.</summary>
public sealed class CreateSubscriptionResponse : BaseResponse
{
    public CreateSubscriptionResponse(Guid correlationId) : base(correlationId) { }
    public CreateSubscriptionResponse() { }

    public SubscriptionDto Subscription { get; set; } = new();
}

/// <summary>Response for GET /api/my-subscriptions.</summary>
public sealed class ListMySubscriptionsResponse : BaseResponse
{
    public ListMySubscriptionsResponse(Guid correlationId) : base(correlationId) { }
    public ListMySubscriptionsResponse() { }

    public IReadOnlyList<SubscriptionDto> Subscriptions { get; set; } = Array.Empty<SubscriptionDto>();
}

/// <summary>Lists the plans available in the configured Maxio product family.</summary>
public class SubscriptionPlansListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext context, IMaxioSubscriptionService subscriptionService, CancellationToken ct) =>
            {
                try
                {
                    var plans = await subscriptionService.ListPlansAsync(ct);
                    return Results.Ok(new ListSubscriptionPlansResponse(Guid.NewGuid()) { Plans = plans });
                }
                catch (Exception ex)
                {
                    return SubscriptionEndpointErrors.ToResult(ex);
                }
            })
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Enrolls the authenticated shopper in a plan. Safe to retry.</summary>
public class CreateSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, HttpContext context,
             IMaxioSubscriptionService subscriptionService, CancellationToken ct) =>
            {
                var userName = SubscriptionIdentity.UserNameFrom(context);
                if (userName is null)
                {
                    return Results.Unauthorized();
                }

                try
                {
                    var subscription = await subscriptionService.SubscribeAsync(userName,
                        request.PlanHandle ?? request.ProductHandle, request.PlanId, ct);
                    var response = new CreateSubscriptionResponse(request.CorrelationId())
                    {
                        Subscription = subscription
                    };
                    return Results.Ok(response);
                }
                catch (Exception ex)
                {
                    return SubscriptionEndpointErrors.ToResult(ex);
                }
            })
            .Produces<CreateSubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Lists the authenticated shopper's subscriptions, as recorded in Maxio.</summary>
public class MySubscriptionsListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext context, IMaxioSubscriptionService subscriptionService, CancellationToken ct) =>
            {
                var userName = SubscriptionIdentity.UserNameFrom(context);
                if (userName is null)
                {
                    return Results.Unauthorized();
                }

                try
                {
                    var subscriptions = await subscriptionService.ListMySubscriptionsAsync(userName, ct);
                    return Results.Ok(new ListMySubscriptionsResponse(Guid.NewGuid())
                    {
                        Subscriptions = subscriptions
                    });
                }
                catch (Exception ex)
                {
                    return SubscriptionEndpointErrors.ToResult(ex);
                }
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

internal static class SubscriptionIdentity
{
    public static string? UserNameFrom(HttpContext context) =>
        context.User.FindFirst(ClaimTypes.Name)?.Value ?? context.User.Identity?.Name;
}

internal static class SubscriptionEndpointErrors
{
    public static IResult ToResult(Exception ex) => ex switch
    {
        SubscriptionPlanNotFoundException notFound => Results.Json(
            new { error = notFound.Message }, statusCode: StatusCodes.Status404NotFound),
        MaxioConfigurationException config => Results.Json(
            new { error = config.Message }, statusCode: StatusCodes.Status503ServiceUnavailable),
        MaxioApiException api => Results.Json(
            new { error = SafeMessage(api) },
            statusCode: api.StatusCode >= HttpStatusCode.InternalServerError
                ? StatusCodes.Status502BadGateway
                : StatusCodes.Status400BadRequest),
        _ => Results.Json(new { error = "The subscription request could not be completed." },
            statusCode: StatusCodes.Status500InternalServerError)
    };

    private static string SafeMessage(MaxioApiException api) =>
        api.StatusCode >= HttpStatusCode.InternalServerError
            ? "Maxio is temporarily unavailable. Please try again later."
            : $"Maxio rejected the subscription request: {string.Join("; ", api.Errors)}";
}
