using System.Threading;
using System.Threading.Tasks;
using AutoMapper;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribe the signed-in shopper to a plan. Repeating the request does not create a second subscription.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, SubscribeCommand, ISubscriptionBillingService, CancellationToken>
{
    private readonly IMapper _mapper;

    public CreateSubscriptionEndpoint(IMapper mapper)
    {
        _mapper = mapper;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest? request, HttpContext context, UserManager<ApplicationUser> userManager,
                ISubscriptionBillingService billing, CancellationToken cancellationToken) =>
            {
                var shopper = await context.User.ResolveShopperAsync(userManager);
                return shopper is null
                    ? Results.Unauthorized()
                    : await HandleAsync(new SubscribeCommand(shopper, request ?? new CreateSubscriptionRequest()),
                        billing, cancellationToken);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status202Accepted)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeCommand command, ISubscriptionBillingService billing,
        CancellationToken cancellationToken)
    {
        var (shopper, request) = command;
        var planHandle = request.PlanHandle?.Trim();
        if (string.IsNullOrEmpty(planHandle))
        {
            return Results.BadRequest(new BlazorShared.Models.ErrorDetails
            {
                StatusCode = StatusCodes.Status400BadRequest,
                Message = "planHandle is required. GET /api/subscription-plans lists the available plans."
            });
        }

        var result = await billing.SubscribeAsync(shopper, planHandle, cancellationToken);

        var response = new CreateSubscriptionResponse(request.CorrelationId())
        {
            Subscription = result.Subscription is null ? null : _mapper.Map<SubscriptionDto>(result.Subscription)
        };

        switch (result.Outcome)
        {
            case SubscribeOutcome.Created:
                response.Message = "You are now subscribed.";
                return Results.Created("api/my-subscriptions", response);

            case SubscribeOutcome.AlreadySubscribed:
                response.AlreadySubscribed = true;
                response.Message = "You are already subscribed to this plan.";
                return Results.Ok(response);

            default:
                response.Message = "We could not confirm the subscription yet. Check your subscriptions, or try again shortly.";
                return Results.Accepted("api/my-subscriptions", response);
        }
    }
}
