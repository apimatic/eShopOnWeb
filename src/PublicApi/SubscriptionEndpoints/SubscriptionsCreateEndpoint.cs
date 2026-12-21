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
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the JWT-authenticated shopper to a plan. Idempotent: repeating the request
/// returns the same Maxio subscription instead of creating a second one.
/// </summary>
public class SubscriptionsCreateEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ClaimsPrincipal>
{
    private readonly ISubscriptionBillingService _billingService;
    private readonly UserManager<ApplicationUser> _userManager;

    public SubscriptionsCreateEndpoint(
        ISubscriptionBillingService billingService,
        UserManager<ApplicationUser> userManager)
    {
        _billingService = billingService;
        _userManager = userManager;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, ClaimsPrincipal user) =>
                await HandleAsync(request, user))
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, ClaimsPrincipal user)
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.BadRequest(new { error = "PlanHandle is required." });
        }

        var userIdentifier = EndpointIdentity.GetIdentifier(user);
        if (userIdentifier is null)
        {
            return Results.Unauthorized();
        }

        var email = await GetEmailAsync(userIdentifier);

        try
        {
            var subscription = await _billingService.SubscribeAsync(
                userIdentifier,
                email,
                request.PlanHandle);

            var response = new CreateSubscriptionResponse(request.CorrelationId())
            {
                Subscription = SubscriptionDetailsDto.From(subscription)
            };
            return Results.Created("/api/my-subscriptions", response);
        }
        catch (SubscriptionPlanNotFoundException ex)
        {
            return Results.NotFound(new { error = ex.Message, correlationId = request.CorrelationId() });
        }
        catch (BillingServiceException ex)
        {
            return Results.Problem(
                detail: ex.Message,
                statusCode: StatusCodes.Status502BadGateway,
                title: "The subscription could not be created.",
                extensions: new Dictionary<string, object?> { ["correlationId"] = request.CorrelationId() });
        }
    }

    private async Task<string> GetEmailAsync(string userIdentifier)
    {
        var user = await _userManager.FindByNameAsync(userIdentifier);
        if (!string.IsNullOrWhiteSpace(user?.Email))
        {
            return user.Email;
        }

        return userIdentifier.Contains('@') ? userIdentifier : string.Empty;
    }
}
