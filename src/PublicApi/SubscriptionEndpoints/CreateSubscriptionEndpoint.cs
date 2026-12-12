using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribe the calling user to a plan. Idempotent per (user, plan): a repeat (double click, retry, a
/// dropped connection sent again) returns the existing subscription (200) instead of creating another (201).
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, SubscribeCommand, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, ClaimsPrincipal user, SubscriberResolver subscribers,
                ISubscriptionBillingService billing, CancellationToken requestAborted) =>
            {
                Subscriber? subscriber;
                try
                {
                    subscriber = await subscribers.ResolveAsync(user);
                }
                catch (BillingException ex)
                {
                    return BillingErrorResponse.From(ex);
                }

                if (subscriber is null)
                {
                    return BillingErrorResponse.Unauthorized();
                }

                return await HandleAsync(new SubscribeCommand(subscriber, request.PlanHandle, requestAborted), billing);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .Produces<BillingErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<BillingErrorResponse>(StatusCodes.Status422UnprocessableEntity)
            .Produces<BillingErrorResponse>(StatusCodes.Status502BadGateway)
            .Produces<BillingErrorResponse>(StatusCodes.Status503ServiceUnavailable)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeCommand command, ISubscriptionBillingService billing)
    {
        var response = new CreateSubscriptionResponse(command.CorrelationId());
        try
        {
            var result = await billing.SubscribeAsync(command.Subscriber, command.PlanHandle ?? string.Empty, command.RequestAborted);
            response.Subscription = result.Subscription.ToDto();
            response.Created = result.Created;

            return result.Created
                ? Results.Created("api/my-subscriptions", response)
                : Results.Ok(response);
        }
        catch (BillingException ex)
        {
            return BillingErrorResponse.From(ex);
        }
    }
}
