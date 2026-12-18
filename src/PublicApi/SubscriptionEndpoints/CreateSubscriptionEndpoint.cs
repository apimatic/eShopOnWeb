using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ISubscriptionService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public CreateSubscriptionEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, ISubscriptionService subscriptionService, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(request, subscriptionService, cancellationToken);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(CreateSubscriptionRequest request, ISubscriptionService subscriptionService)
    {
        return HandleAsync(request, subscriptionService, CancellationToken.None);
    }

    public async Task<IResult> HandleAsync(
        CreateSubscriptionRequest request,
        ISubscriptionService subscriptionService,
        CancellationToken cancellationToken)
    {
        if (!SubscriptionUserIdentity.TryFromPrincipal(_httpContextAccessor.HttpContext?.User, out var user))
        {
            return Results.Unauthorized();
        }

        var requestedHandles = new[] { request.PlanHandle, request.ProductHandle, request.Handle }
            .Where(h => !string.IsNullOrWhiteSpace(h))
            .Select(h => h!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (requestedHandles.Count == 0)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "A subscription plan handle is required.",
                detail: "Provide planHandle in the request body.");
        }

        if (requestedHandles.Count > 1)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Ambiguous subscription plan handle.",
                detail: "Provide only one of planHandle, productHandle, or handle.");
        }

        try
        {
            var result = await subscriptionService.SubscribeAsync(user, requestedHandles[0], cancellationToken);
            var response = new CreateSubscriptionResponse(request.CorrelationId())
            {
                Subscription = result.Subscription,
                AlreadyExisted = result.AlreadyExisted
            };

            return result.AlreadyExisted
                ? Results.Ok(response)
                : Results.Created($"/api/my-subscriptions/{result.Subscription.Id}", response);
        }
        catch (Exception ex) when (SubscriptionApiResults.CanHandle(ex))
        {
            return SubscriptionApiResults.FromException(ex);
        }
    }
}
