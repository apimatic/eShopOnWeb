using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Subscription;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, HttpContext>
{
    private readonly IMaxioSubscriptionService _subscriptionService;

    public SubscribeEndpoint(IMaxioSubscriptionService subscriptionService)
    {
        _subscriptionService = subscriptionService;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            async (SubscribeRequest request, HttpContext context) => await HandleAsync(request, context))
            .RequireAuthorization()
            .Produces<SubscribeResponse>(StatusCodes.Status201Created)
            .Produces<SubscribeResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .WithTags("SubscriptionEndpoints")
            .WithName("CreateSubscription")
            .WithDisplayName("Subscribe to a plan");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, HttpContext context)
    {
        var userIdentifier = context.User.GetUserIdentifier();
        if (string.IsNullOrWhiteSpace(userIdentifier))
        {
            return Results.Unauthorized();
        }

        var planHandle = request?.ResolvePlanHandle();
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            return Results.BadRequest(new { error = "A plan handle is required. Send {\"planHandle\":\"<handle>\"}." });
        }

        try
        {
            var result = await _subscriptionService.SubscribeAsync(userIdentifier, planHandle, context.RequestAborted);
            var response = new SubscribeResponse
            {
                Subscription = SubscriptionDto.FromModel(result.Subscription),
                Created = result.Created
            };

            return result.Created
                ? Results.Created($"/api/subscriptions/{response.Subscription.Id}", response)
                : Results.Ok(response);
        }
        catch (System.Exception ex) when (SubscriptionEndpointHelpers.IsKnownSubscriptionException(ex))
        {
            return SubscriptionEndpointHelpers.FromException(ex);
        }
    }
}
