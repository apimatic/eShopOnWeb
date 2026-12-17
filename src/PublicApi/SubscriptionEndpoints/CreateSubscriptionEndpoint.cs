using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using BlazorShared.Models;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated shopper to a Maxio plan.
/// </summary>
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
            (CreateSubscriptionRequest request, ISubscriptionService subscriptionService) =>
            {
                return await HandleAsync(request, subscriptionService);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status404NotFound)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        CreateSubscriptionRequest request,
        ISubscriptionService subscriptionService)
    {
        var planHandle = request.RequestedPlanHandle;
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            return Results.BadRequest(new ErrorDetails
            {
                StatusCode = StatusCodes.Status400BadRequest,
                Message = "A planHandle is required."
            });
        }

        var user = await SubscriptionEndpointUser.ResolveAsync(_httpContextAccessor);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        var cancellationToken = _httpContextAccessor.HttpContext?.RequestAborted ?? System.Threading.CancellationToken.None;
        var result = await subscriptionService.SubscribeAsync(user, planHandle, cancellationToken);
        var subscription = result.Subscription;
        var response = new CreateSubscriptionResponse(request.CorrelationId())
        {
            Created = result.Created,
            CustomerId = result.Customer.Id,
            CustomerReference = result.Customer.Reference ?? string.Empty,
            SubscriptionId = subscription.Id,
            SubscriptionReference = subscription.Reference,
            PlanHandle = subscription.ProductHandle ?? string.Empty,
            PlanName = subscription.ProductName ?? string.Empty,
            PriceInCents = subscription.PriceInCents ?? 0,
            Price = (subscription.PriceInCents ?? 0) / 100m,
            Interval = subscription.Interval,
            IntervalUnit = subscription.IntervalUnit,
            State = subscription.State,
            NextBillingDate = subscription.NextBillingDate,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            PaymentCollectionMethod = subscription.PaymentCollectionMethod,
            Currency = subscription.Currency,
            SubscriptionCreatedAt = subscription.CreatedAt
        };

        return result.Created
            ? Results.Created("api/my-subscriptions", response)
            : Results.Ok(response);
    }
}
