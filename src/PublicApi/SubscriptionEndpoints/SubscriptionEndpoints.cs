using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class SubscribeRequest : BaseRequest
{
    public string? ProductHandle { get; init; }
}

public sealed record PlansResponse(IReadOnlyList<SubscriptionPlan> Plans);
public sealed record SubscriptionsResponse(IReadOnlyList<ShopperSubscription> Subscriptions);

public sealed class SubscriptionEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("api")
            .WithTags("SubscriptionEndpoints")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .AddEndpointFilter(HandleBillingErrorsAsync);

        group.MapGet("subscription-plans", ListPlansAsync)
            .Produces<PlansResponse>();
        group.MapPost("subscriptions", SubscribeAsync)
            .Produces<ShopperSubscription>(StatusCodes.Status201Created)
            .Produces<ShopperSubscription>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);
        group.MapGet("my-subscriptions", ListSubscriptionsAsync)
            .Produces<SubscriptionsResponse>();
    }

    private static async Task<IResult> ListPlansAsync(ISubscriptionService billing, CancellationToken ct)
    {
        return Results.Ok(new PlansResponse(await billing.ListPlansAsync(ct)));
    }

    private static async Task<IResult> SubscribeAsync(SubscribeRequest request, ClaimsPrincipal principal,
        UserManager<ApplicationUser> users, ISubscriptionService billing, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.ProductHandle))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["productHandle"] = ["Select a plan."] });

        var user = await FindUserAsync(principal, users);
        if (user == null)
            return Results.Unauthorized();
        if (string.IsNullOrWhiteSpace(user.Email))
            return Results.Problem(statusCode: 422, title: "An account email is required for billing.");

        var result = await billing.SubscribeAsync(user.Id, user.Email, request.ProductHandle, ct);
        if (result == null)
            return Results.Problem(statusCode: 404, title: "This subscription plan is unavailable.");

        return result.Created
            ? Results.Created("/api/my-subscriptions", result.Subscription)
            : Results.Ok(result.Subscription);
    }

    private static async Task<IResult> ListSubscriptionsAsync(ClaimsPrincipal principal,
        UserManager<ApplicationUser> users, ISubscriptionService billing, CancellationToken ct)
    {
        var user = await FindUserAsync(principal, users);
        if (user == null)
            return Results.Unauthorized();

        return Results.Ok(new SubscriptionsResponse(await billing.ListSubscriptionsAsync(user.Id, ct)));
    }

    private static Task<ApplicationUser?> FindUserAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> users)
    {
        // Older PublicApi tokens contain only the Identity username.
        if (principal.HasClaim(c => c.Type == ClaimTypes.NameIdentifier))
            return users.GetUserAsync(principal);

        return principal.Identity?.Name is string name ? users.FindByNameAsync(name) : Task.FromResult<ApplicationUser?>(null);
    }

    private static async ValueTask<object?> HandleBillingErrorsAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        try
        {
            return await next(context);
        }
        catch (MaxioException ex)
        {
            var logger = context.HttpContext.RequestServices.GetRequiredService<ILogger<SubscriptionEndpoints>>();
            logger.LogWarning("Billing request failed with {Failure}", ex.Failure);
            return ex.Failure switch
            {
                MaxioFailure.Rejected => Results.Problem(statusCode: 422, title: "Billing rejected this enrollment."),
                MaxioFailure.Conflict => Results.Problem(statusCode: 409, title: "An existing enrollment conflicts with this request."),
                MaxioFailure.Unavailable => Results.Problem(statusCode: 503, title: "Billing is temporarily unavailable."),
                MaxioFailure.Timeout => Results.Problem(statusCode: 504, title: "Billing did not respond in time."),
                _ => Results.Problem(statusCode: 502, title: "Unexpected billing service response.")
            };
        }
    }
}
