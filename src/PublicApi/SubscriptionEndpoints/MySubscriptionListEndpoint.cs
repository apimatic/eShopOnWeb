using System.Linq;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints.Services;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Shows the token's user the subscriptions Maxio holds for their customer record.
/// </summary>
public class MySubscriptionListEndpoint : IEndpoint<IResult, MySubscriptionListRequest, ISubscriptionBillingService>
{
    private readonly ILogger<MySubscriptionListEndpoint> _logger;

    public MySubscriptionListEndpoint(ILogger<MySubscriptionListEndpoint> logger)
    {
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext context, ISubscriptionBillingService billing) =>
            {
                var request = new MySubscriptionListRequest
                {
                    CallerName = context.User.Identity?.Name,
                    HttpRequestAborted = context.RequestAborted
                };
                return await HandleAsync(request, billing);
            })
            .Produces<MySubscriptionListResponse>()
            .Produces<ErrorDetails>(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        MySubscriptionListRequest request, ISubscriptionBillingService billing)
    {
        try
        {
            var subscriptions = await billing.GetMySubscriptionsAsync(
                request.CallerName ?? string.Empty, request.HttpRequestAborted);
            var response = new MySubscriptionListResponse(request.CorrelationId())
            {
                Subscriptions = subscriptions
                    .Select(subscription => new SubscriptionDto(
                        subscription.Id,
                        subscription.Reference,
                        subscription.PlanHandle,
                        subscription.PlanName,
                        subscription.PriceInCents,
                        subscription.State,
                        subscription.NextBillingAtUtc))
                    .ToList()
            };

            return Results.Ok(response);
        }
        catch (MaxioBillingException ex)
        {
            _logger.LogWarning(
                "My-subscriptions lookup failed for {Caller} (correlation {CorrelationId}, status {Status}).",
                request.CallerName,
                request.CorrelationId(),
                ex.StatusCode);
            return Results.Json(
                new ErrorDetails { StatusCode = ex.StatusCode, Message = ex.Message },
                statusCode: ex.StatusCode);
        }
    }
}
