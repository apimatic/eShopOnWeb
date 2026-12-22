using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated caller to a plan. Ensures a Maxio customer exists for the
/// caller (idempotently), enrolls them on the plan, and confirms plan, price, state and
/// next-billing date back. Subscribing twice never creates two customers or two subscriptions.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, MaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (CreateSubscriptionRequest request, MaxioSubscriptionService service) =>
            {
                return await HandleAsync(request, service);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, MaxioSubscriptionService service)
    {
        var response = new CreateSubscriptionResponse(request.CorrelationId());

        var result = await service.SubscribeAsync(request.PlanHandle);
        response.Subscription = result.Subscription;
        response.AlreadySubscribed = result.AlreadyExisted;

        return result.AlreadyExisted
            ? Results.Ok(response)
            : Results.Created($"api/subscriptions/{result.Subscription.Id}", response);
    }
}