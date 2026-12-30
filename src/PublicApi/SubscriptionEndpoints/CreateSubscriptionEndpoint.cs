using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the calling shopper to a plan. Ensures the shopper's Maxio customer exists, then enrolls it.
/// Idempotent: repeating the request (double-click, client retry) returns the subscription already held
/// (200) instead of creating another one (201).
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, SubscriptionBillingService>
{
    private readonly ILogger<CreateSubscriptionEndpoint> _logger;

    public CreateSubscriptionEndpoint(ILogger<CreateSubscriptionEndpoint> logger)
    {
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, ClaimsPrincipal user, UserManager<ApplicationUser> userManager,
                SubscriptionBillingService billing, CancellationToken requestAborted) =>
            {
                request.Caller = SubscriptionCaller.From(user, requestAborted);
                if (request.Caller is not null)
                {
                    var account = await userManager.FindByNameAsync(request.Caller.UserName);
                    request.Email = string.IsNullOrWhiteSpace(account?.Email) ? request.Caller.UserName : account.Email;
                }

                return await HandleAsync(request, billing);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .Produces<BillingErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<BillingErrorResponse>(StatusCodes.Status422UnprocessableEntity)
            .Produces<BillingErrorResponse>(StatusCodes.Status502BadGateway)
            .Produces<BillingErrorResponse>(StatusCodes.Status504GatewayTimeout)
            .WithTags(SubscriptionEndpointSupport.Tag);
    }

    public Task<IResult> HandleAsync(CreateSubscriptionRequest request, SubscriptionBillingService billing) =>
        SubscriptionEndpointSupport.RunAsync(request, _logger, async caller =>
        {
            if (string.IsNullOrWhiteSpace(request.PlanHandle))
            {
                return SubscriptionEndpointSupport.Error(StatusCodes.Status400BadRequest,
                    "planHandle is required (see GET /api/subscription-plans).", request.CorrelationId());
            }

            var outcome = await billing.SubscribeAsync(caller.UserName, request.Email ?? caller.UserName,
                request.PlanHandle, caller.RequestAborted);

            var response = new CreateSubscriptionResponse(request.CorrelationId())
            {
                Subscription = outcome.Subscription,
                Created = outcome.Created,
            };

            return outcome.Created
                ? Results.Created("api/my-subscriptions", response)
                : Results.Ok(response);
        });
}
