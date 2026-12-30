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
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        var subscriptions = app.MapGroup("api")
            .WithTags("SubscriptionEndpoints")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme });

        subscriptions.MapGet("subscription-plans", ListPlansAsync)
            .Produces<ListPlansResponse>();
        subscriptions.MapPost("subscriptions", SubscribeAsync)
            .Produces<SubscribeResponse>(StatusCodes.Status201Created)
            .Produces<SubscribeResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);
        subscriptions.MapGet("my-subscriptions", ListMineAsync)
            .Produces<ListSubscriptionsResponse>();
    }

    private static async Task<IResult> ListPlansAsync(ISubscriptionService billing, CancellationToken token)
    {
        return Results.Ok(new ListPlansResponse { Plans = await billing.ListPlansAsync(token) });
    }

    private static async Task<IResult> SubscribeAsync(SubscribeRequest request, ClaimsPrincipal principal,
        UserManager<ApplicationUser> users, ISubscriptionService billing, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.Problem(statusCode: 400, title: "A plan handle is required.");
        }

        var user = await CurrentUserAsync(principal, users);
        if (user == null) return Results.Unauthorized();
        if (string.IsNullOrWhiteSpace(user.Email))
        {
            return Results.Problem(statusCode: 422, title: "A billing email is required on your account.");
        }

        var enrollment = await billing.SubscribeAsync(user.Id, user.Email, request.PlanHandle.Trim(), token);
        var response = new SubscribeResponse(request) { Subscription = enrollment.Subscription };
        return enrollment.Created ? Results.Created("/api/my-subscriptions", response) : Results.Ok(response);
    }

    private static async Task<IResult> ListMineAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> users,
        ISubscriptionService billing, CancellationToken token)
    {
        var user = await CurrentUserAsync(principal, users);
        if (user == null) return Results.Unauthorized();

        return Results.Ok(new ListSubscriptionsResponse
        {
            Subscriptions = await billing.ListSubscriptionsAsync(user.Id, token)
        });
    }

    private static Task<ApplicationUser?> CurrentUserAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> users)
    {
        // Previously issued PublicApi tokens contain only the account name.
        if (users.GetUserId(principal) == null && principal.Identity?.Name is string name)
        {
            return users.FindByNameAsync(name);
        }

        return users.GetUserAsync(principal);
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class SubscribeRequest : BaseRequest
{
    public required string PlanHandle { get; init; }
}

public sealed class SubscribeResponse : BaseResponse
{
    public SubscribeResponse() { }
    public SubscribeResponse(SubscribeRequest request) : base(request.CorrelationId()) { }
    public required Subscription Subscription { get; init; }
}

public sealed class ListPlansResponse : BaseResponse
{
    public required IReadOnlyList<SubscriptionPlan> Plans { get; init; }
}

public sealed class ListSubscriptionsResponse : BaseResponse
{
    public required IReadOnlyList<Subscription> Subscriptions { get; init; }
}
