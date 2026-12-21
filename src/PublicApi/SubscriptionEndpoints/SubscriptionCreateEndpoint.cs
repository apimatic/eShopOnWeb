using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated eShopOnWeb user to a Maxio plan. Idempotent by
/// user id + plan handle: repeated requests return the existing subscription.
/// </summary>
public class SubscriptionCreateEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, HttpContext>
{
    private readonly ISubscriptionBillingService _billingService;
    private readonly UserManager<ApplicationUser> _userManager;

    public SubscriptionCreateEndpoint(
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
            (CreateSubscriptionRequest request, HttpContext context) =>
            {
                return await HandleAsync(request, context);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .WithTags("SubscriptionEndpoints")
            .WithMetadata(new SwaggerOperationAttribute
            {
                Summary = "Subscribe to a plan",
                Description = "Creates or returns the subscription for the authenticated user and chosen plan.",
                OperationId = "subscriptions.create",
                Tags = new[] { "SubscriptionEndpoints" }
            });
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, HttpContext context)
    {
        var response = new CreateSubscriptionResponse(request.CorrelationId());

        try
        {
            if (string.IsNullOrWhiteSpace(request.PlanHandle))
            {
                return Results.BadRequest("PlanHandle is required.");
            }

            var userName = context.User.Identity?.Name;
            if (string.IsNullOrWhiteSpace(userName))
            {
                return Results.Unauthorized();
            }

            var user = await _userManager.FindByNameAsync(userName);
            if (user is null)
            {
                return Results.Unauthorized();
            }

            var result = await _billingService.SubscribeAsync(
                user.Id, user.UserName ?? userName, user.Email ?? userName,
                request.PlanHandle, context.RequestAborted);

            response.Subscription = SubscriptionDto.From(result.Subscription);
            response.Created = result.Created;

            return result.Created
                ? Results.Created("api/my-subscriptions", response)
                : Results.Ok(response);
        }
        catch (Exception ex)
        {
            return SubscriptionErrorResults.From(ex);
        }
    }
}
