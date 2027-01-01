using System.Collections.Generic;
using System.Net;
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
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("api")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .WithTags("SubscriptionEndpoints")
            .AddEndpointFilter<BillingErrorFilter>();

        group.MapGet("subscription-plans", ListPlansAsync)
            .Produces<ListPlansResponse>();
        group.MapPost("subscriptions", SubscribeAsync)
            .Produces<SubscribeResponse>(StatusCodes.Status201Created)
            .Produces<SubscribeResponse>()
            .ProducesValidationProblem();
        group.MapGet("my-subscriptions", ListMineAsync)
            .Produces<ListSubscriptionsResponse>();
    }

    private static async Task<IResult> ListPlansAsync(ISubscriptionBilling billing, CancellationToken ct) =>
        Results.Ok(new ListPlansResponse(await billing.GetPlansAsync(ct)));

    private static async Task<IResult> SubscribeAsync(SubscribeRequest request, ClaimsPrincipal principal,
        UserManager<ApplicationUser> users, ISubscriptionBilling billing, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.ProductHandle))
            return InvalidPlan();

        var user = await FindShopperAsync(principal, users);
        if (user is null) return Results.Unauthorized();
        if (string.IsNullOrWhiteSpace(user.Email))
            return Results.Problem(statusCode: 422, title: "An account email is required to subscribe.");

        var enrollment = await billing.SubscribeAsync(user.Id, user.Email, request.ProductHandle, ct);
        if (enrollment is null) return InvalidPlan();

        var response = new SubscribeResponse(enrollment.Subscription, request);
        return enrollment.Created ? Results.Created("/api/my-subscriptions", response) : Results.Ok(response);
    }

    private static IResult InvalidPlan() => Results.ValidationProblem(new Dictionary<string, string[]>
    {
        ["productHandle"] = ["Select an available product handle from /api/subscription-plans."]
    });

    private static async Task<IResult> ListMineAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> users,
        ISubscriptionBilling billing, CancellationToken ct)
    {
        var user = await FindShopperAsync(principal, users);
        if (user is null) return Results.Unauthorized();

        return Results.Ok(new ListSubscriptionsResponse(await billing.GetSubscriptionsAsync(user.Id, ct)));
    }

    private static Task<ApplicationUser?> FindShopperAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> users) =>
        principal.Identity?.Name is { } name ? users.FindByNameAsync(name) : Task.FromResult<ApplicationUser?>(null);
}

public sealed class SubscribeRequest : BaseRequest
{
    public string? ProductHandle { get; init; }
}

public sealed class SubscribeResponse(SubscriptionDetails subscription, SubscribeRequest request)
    : BaseResponse(request.CorrelationId())
{
    public SubscriptionDetails Subscription { get; } = subscription;
}

public sealed class ListPlansResponse(IReadOnlyList<SubscriptionPlan> plans) : BaseResponse
{
    public IReadOnlyList<SubscriptionPlan> Plans { get; } = plans;
}

public sealed class ListSubscriptionsResponse(IReadOnlyList<SubscriptionDetails> subscriptions) : BaseResponse
{
    public IReadOnlyList<SubscriptionDetails> Subscriptions { get; } = subscriptions;
}

internal sealed class BillingErrorFilter(ILogger<BillingErrorFilter> logger) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        try
        {
            return await next(context);
        }
        catch (MaxioException ex)
        {
            logger.LogWarning("Billing operation failed with status {Status}", (int)ex.Status);
            return ex.Status switch
            {
                HttpStatusCode.Conflict => Results.Problem(statusCode: 409, title: "Enrollment is pending confirmation. Check your subscriptions."),
                HttpStatusCode.UnprocessableEntity => Results.Problem(statusCode: 422, title: "Billing could not accept this enrollment."),
                HttpStatusCode.ServiceUnavailable or HttpStatusCode.TooManyRequests =>
                    Results.Problem(statusCode: 503, title: "Billing is temporarily unavailable."),
                HttpStatusCode.GatewayTimeout or HttpStatusCode.RequestTimeout =>
                    Results.Problem(statusCode: 504, title: "Billing timed out. Check your subscriptions before retrying."),
                _ => Results.Problem(statusCode: 502, title: "Billing could not confirm the request.")
            };
        }
    }
}
