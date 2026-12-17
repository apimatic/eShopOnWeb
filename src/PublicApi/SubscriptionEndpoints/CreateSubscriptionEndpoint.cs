using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribe the authenticated shopper to a plan
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, SubscribeCommand, IMaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (CreateSubscriptionRequest request, HttpContext httpContext, IMaxioBillingService billingService, CancellationToken cancellationToken) =>
            {
                var subscriber = SubscriberIdentity.FromClaimsPrincipal(httpContext.User);
                if (subscriber is null)
                {
                    return Results.Unauthorized();
                }

                var planHandle = request.ResolvePlanHandle().Trim();
                if (string.IsNullOrWhiteSpace(planHandle))
                {
                    return Results.BadRequest(new
                    {
                        statusCode = StatusCodes.Status400BadRequest,
                        message = "A subscription plan handle is required."
                    });
                }

                return await HandleAsync(new SubscribeCommand(subscriber, planHandle), billingService, cancellationToken);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscribeCommand command, IMaxioBillingService billingService)
    {
        return HandleAsync(command, billingService, CancellationToken.None);
    }

    public async Task<IResult> HandleAsync(
        SubscribeCommand command,
        IMaxioBillingService billingService,
        CancellationToken cancellationToken)
    {
        var result = await billingService.SubscribeAsync(command.Subscriber, command.PlanHandle, cancellationToken);
        var response = new CreateSubscriptionResponse
        {
            Subscription = SubscriptionDto.FromModel(result.Subscription),
            Created = result.Created
        };

        return result.Created
            ? Results.Created($"api/subscriptions/{result.Subscription.Id}", response)
            : Results.Ok(response);
    }
}
