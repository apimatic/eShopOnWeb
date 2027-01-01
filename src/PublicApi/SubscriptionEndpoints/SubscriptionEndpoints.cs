using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("api")
            .WithTags("SubscriptionEndpoints")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .AddEndpointFilter<BillingErrorFilter>();

        group.MapGet("subscription-plans", GetPlansAsync).Produces<PlansResponse>();
        group.MapPost("subscriptions", SubscribeAsync)
            .Produces<SubscribeResponse>(StatusCodes.Status201Created)
            .Produces<SubscribeResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);
        group.MapGet("my-subscriptions", GetSubscriptionsAsync).Produces<SubscriptionsResponse>();
    }

    private static async Task<IResult> GetPlansAsync(ISubscriptionBilling billing, CancellationToken token) =>
        Results.Ok(new PlansResponse { Plans = await billing.GetPlansAsync(token) });

    private static async Task<IResult> GetSubscriptionsAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> users,
        ISubscriptionBilling billing, CancellationToken token)
    {
        var user = await users.GetUserAsync(principal);
        if (user == null) return Results.Unauthorized();

        return Results.Ok(new SubscriptionsResponse { Subscriptions = await billing.GetSubscriptionsAsync(user.Id, token) });
    }

    private static async Task<IResult> SubscribeAsync(SubscribeRequest request, ClaimsPrincipal principal,
        UserManager<ApplicationUser> users, ISubscriptionBilling billing, CancellationToken token)
    {
        var user = await users.GetUserAsync(principal);
        if (user == null) return Results.Unauthorized();
        if (string.IsNullOrWhiteSpace(user.Email))
            return Results.Problem("Your account needs an email address.", statusCode: 422);
        if (string.IsNullOrWhiteSpace(request.ProductHandle))
            return Results.Problem("A product handle is required.", statusCode: 400);

        var result = await billing.SubscribeAsync(user.Id, user.Email, request.ProductHandle, token);
        if (result == null)
            return Results.Problem("This plan is unavailable.", statusCode: 400);

        var response = new SubscribeResponse(request.CorrelationId(), result.Subscription);
        return result.Created ? Results.Created("/api/my-subscriptions", response) : Results.Ok(response);
    }
}

public class SubscribeRequest : BaseRequest
{
    public string? ProductHandle { get; set; }
}

public class PlansResponse : BaseResponse
{
    public required IReadOnlyList<SubscriptionPlan> Plans { get; init; }
}

public class SubscribeResponse : BaseResponse
{
    public ShopperSubscription Subscription { get; }

    public SubscribeResponse(Guid correlationId, ShopperSubscription subscription) : base(correlationId)
    {
        Subscription = subscription;
    }
}

public class SubscriptionsResponse : BaseResponse
{
    public required IReadOnlyList<ShopperSubscription> Subscriptions { get; init; }
}

internal sealed class BillingErrorFilter : IEndpointFilter
{
    private readonly ILogger<BillingErrorFilter> _logger;

    public BillingErrorFilter(ILogger<BillingErrorFilter> logger)
    {
        _logger = logger;
    }

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        try
        {
            return await next(context);
        }
        catch (BillingException ex)
        {
            _logger.LogWarning("Subscription billing failed with {BillingError}", ex.Error);
            return ex.Error switch
            {
                BillingError.Rejected => Results.Problem("Billing rejected the enrollment.", statusCode: 422),
                BillingError.Conflict => Results.Problem("Enrollment is unconfirmed. Check your subscriptions before retrying.", statusCode: 409),
                BillingError.Configuration or BillingError.RateLimited or BillingError.Busy =>
                    Results.Problem("Billing is temporarily unavailable.", statusCode: 503),
                _ => Results.Problem("Could not confirm the billing result. Check your subscriptions before retrying.", statusCode: 502)
            };
        }
    }
}
