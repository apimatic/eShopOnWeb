using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of a plan returned by GET /api/subscription-plans.</summary>
    public string? PlanHandle { get; set; }
}

public class CreateSubscriptionResponse : BaseResponse
{
    public CreateSubscriptionResponse(Guid correlationId) : base(correlationId)
    {
    }

    public CreateSubscriptionResponse()
    {
    }

    public SubscriptionDto Subscription { get; set; } = new();

    /// <summary>True when this request created the subscription; false when the caller already had it.</summary>
    public bool Created { get; set; }
}

/// <remarks>UserManager is request-scoped (it owns a DbContext), so it travels with the command rather than being
/// injected into the endpoint, which is constructed once outside any request scope.</remarks>
public record CreateSubscriptionCommand(
    CreateSubscriptionRequest Request, ClaimsPrincipal User, UserManager<ApplicationUser> Users, CancellationToken RequestAborted);

/// <summary>
/// Subscribes the authenticated shopper to a plan. Idempotent per (shopper, plan): repeats, double-clicks
/// and retries after a dropped connection return the same subscription (200) instead of creating another.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionCommand, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, ClaimsPrincipal user, UserManager<ApplicationUser> users,
             ISubscriptionBillingService billing, CancellationToken requestAborted) =>
            {
                return await HandleAsync(new CreateSubscriptionCommand(request, user, users, requestAborted), billing);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .Produces<ErrorDetails>(StatusCodes.Status400BadRequest)
            .Produces<ErrorDetails>(StatusCodes.Status422UnprocessableEntity)
            .Produces<ErrorDetails>(StatusCodes.Status502BadGateway)
            .Produces<ErrorDetails>(StatusCodes.Status503ServiceUnavailable)
            .Produces<ErrorDetails>(StatusCodes.Status504GatewayTimeout)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionCommand command, ISubscriptionBillingService billing)
    {
        var userName = command.User.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
            return Results.Unauthorized();

        if (string.IsNullOrWhiteSpace(command.Request?.PlanHandle))
            return BillingResults.Error(StatusCodes.Status400BadRequest,
                "planHandle is required. Use GET /api/subscription-plans to list the available plans.");

        var account = await command.Users.FindByNameAsync(userName);
        if (account is null)
            return Results.Unauthorized();

        var response = new CreateSubscriptionResponse(command.Request.CorrelationId());
        try
        {
            var result = await billing.SubscribeAsync(
                new BillingUser(userName, account.Email ?? userName), command.Request.PlanHandle, command.RequestAborted);

            response.Subscription = SubscriptionDto.From(result.Subscription);
            response.Created = result.Created;
            return result.Created
                ? Results.Created("api/my-subscriptions", response)
                : Results.Ok(response);
        }
        catch (BillingException ex)
        {
            return BillingResults.From(ex);
        }
    }
}
