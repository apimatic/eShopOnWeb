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
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("api")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .WithTags("SubscriptionEndpoints");

        group.MapGet("subscription-plans", ListPlansAsync).Produces<PlansResponse>();
        group.MapPost("subscriptions", SubscribeAsync)
            .Produces<SubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<SubscriptionResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound);
        group.MapGet("my-subscriptions", ListMineAsync).Produces<SubscriptionsResponse>();
    }

    private static async Task<IResult> ListPlansAsync(ISubscriptionBilling billing, CancellationToken cancellationToken)
    {
        var plans = await billing.ListPlansAsync(cancellationToken);
        return Results.Ok(new PlansResponse { Plans = plans });
    }

    private static async Task<IResult> SubscribeAsync(SubscribeRequest request, ClaimsPrincipal principal,
        UserManager<ApplicationUser> users, ISubscriptionBilling billing, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.ProductHandle) || request.ProductHandle.Length > 255)
            return Results.Problem("Select a productHandle from subscription-plans.", statusCode: 400);

        var user = await users.GetUserAsync(principal);
        if (user == null) return Results.Unauthorized();
        if (string.IsNullOrWhiteSpace(user.Email))
            return Results.Problem("An account email is required for billing.", statusCode: 422);

        // The reference app's Identity profiles have no given/family names.
        var subscriber = new Subscriber(user.Id, user.Email,
            principal.FindFirstValue(ClaimTypes.GivenName) ?? "eShop",
            principal.FindFirstValue(ClaimTypes.Surname) ?? "Shopper");
        var enrollment = await billing.SubscribeAsync(subscriber, request.ProductHandle, cancellationToken);
        var response = new SubscriptionResponse(request.CorrelationId()) { Subscription = enrollment.Subscription };
        return enrollment.Created ? Results.Created("/api/my-subscriptions", response) : Results.Ok(response);
    }

    private static async Task<IResult> ListMineAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> users,
        ISubscriptionBilling billing, CancellationToken cancellationToken)
    {
        var user = await users.GetUserAsync(principal);
        if (user == null) return Results.Unauthorized();

        var subscriptions = await billing.ListSubscriptionsAsync(user.Id, cancellationToken);
        return Results.Ok(new SubscriptionsResponse { Subscriptions = subscriptions });
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class SubscribeRequest : BaseRequest
{
    public string? ProductHandle { get; init; }
}

public sealed class PlansResponse : BaseResponse
{
    public required IReadOnlyList<SubscriptionPlan> Plans { get; init; }
}

public sealed class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse() { }
    public SubscriptionResponse(Guid correlationId) : base(correlationId) { }

    public required Subscription Subscription { get; init; }
}

public sealed class SubscriptionsResponse : BaseResponse
{
    public required IReadOnlyList<Subscription> Subscriptions { get; init; }
}
