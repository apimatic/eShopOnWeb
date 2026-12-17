using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated user to a Maxio subscription plan
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request,
                HttpContext httpContext,
                ISubscriptionBillingService subscriptionBillingService,
                CancellationToken cancellationToken) =>
            {
                request.UserName = httpContext.User.Identity?.Name;
                request.IdempotencyKey = GetIdempotencyKey(httpContext);
                return await HandleAsync(request, subscriptionBillingService, cancellationToken);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(
        CreateSubscriptionRequest request,
        ISubscriptionBillingService subscriptionBillingService)
    {
        return HandleAsync(request, subscriptionBillingService, CancellationToken.None);
    }

    public async Task<IResult> HandleAsync(
        CreateSubscriptionRequest request,
        ISubscriptionBillingService subscriptionBillingService,
        CancellationToken cancellationToken)
    {
        var planHandle = request.ResolvePlanHandle();
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new SubscriptionBillingException(
                SubscriptionBillingErrorKind.Validation,
                "A plan handle is required.");
        }

        var result = await subscriptionBillingService.SubscribeAsync(
            request.UserName ?? string.Empty,
            planHandle,
            request.IdempotencyKey,
            cancellationToken);

        var response = new CreateSubscriptionResponse(request.CorrelationId())
        {
            Subscription = SubscriptionDtoMapper.MapSubscription(result.Subscription),
            Created = result.Created
        };

        return result.Created
            ? Results.Created($"api/subscriptions/{result.Subscription.Id}", response)
            : Results.Ok(response);
    }

    private static string? GetIdempotencyKey(HttpContext httpContext)
    {
        var headerValue = httpContext.Request.Headers["Idempotency-Key"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(headerValue))
        {
            headerValue = httpContext.Request.Headers["X-Idempotency-Key"].FirstOrDefault();
        }

        return string.IsNullOrWhiteSpace(headerValue) ? null : headerValue.Trim();
    }
}
