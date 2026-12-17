using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Services;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, MaxioSubscriptionService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public SubscribeEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, MaxioSubscriptionService subscriptionService) =>
            {
                return await HandleAsync(request, subscriptionService);
            })
            .Produces<SubscribeResponse>(StatusCodes.Status201Created)
            .Produces<SubscribeResponse>(StatusCodes.Status200OK)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        SubscribeRequest request,
        MaxioSubscriptionService subscriptionService)
    {
        var httpContext = _httpContextAccessor.HttpContext;
        var principal = httpContext?.User;
        if (principal is null)
        {
            throw new MaxioUnauthorizedException("The authenticated user is unavailable.");
        }

        var cancellationToken = httpContext?.RequestAborted ?? CancellationToken.None;
        var confirmation = await subscriptionService.SubscribeAsync(
            principal,
            request.ResolvePlanHandle(),
            cancellationToken);

        var response = new SubscribeResponse(request.CorrelationId())
        {
            Subscription = confirmation.Subscription,
            IsExisting = confirmation.IsExisting,
            SubscriptionId = confirmation.Subscription.SubscriptionId,
            Reference = confirmation.Subscription.Reference,
            CustomerId = confirmation.Subscription.CustomerId,
            PlanHandle = confirmation.Subscription.PlanHandle,
            PlanName = confirmation.Subscription.PlanName,
            PriceInCents = confirmation.Subscription.PriceInCents,
            Price = confirmation.Subscription.Price,
            State = confirmation.Subscription.State,
            NextBillingDate = confirmation.Subscription.NextBillingDate,
            CurrentPeriodEndsAt = confirmation.Subscription.CurrentPeriodEndsAt
        };

        if (confirmation.IsExisting)
        {
            return Results.Ok(response);
        }

        var location = response.SubscriptionId.HasValue
            ? $"api/subscriptions/{response.SubscriptionId.Value}"
            : "api/subscriptions";
        return Results.Created(location, response);
    }
}
