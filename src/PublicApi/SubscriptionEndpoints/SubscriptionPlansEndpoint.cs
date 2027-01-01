using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionPlansEndpoint : IEndpoint<IResult>
{
    private readonly SubscriptionBillingService _subscriptions;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly ILogger<SubscriptionPlansEndpoint> _logger;

    public SubscriptionPlansEndpoint(
        SubscriptionBillingService subscriptions,
        IHttpContextAccessor httpContextAccessor,
        ILogger<SubscriptionPlansEndpoint> logger)
    {
        _subscriptions = subscriptions;
        _httpContextAccessor = httpContextAccessor;
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans", HandleAsync)
            .RequireAuthorization()
            .Produces<SubscriptionPlanDto[]>()
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync()
    {
        var cancellationToken = _httpContextAccessor.HttpContext?.RequestAborted ?? CancellationToken.None;
        try
        {
            var plans = await _subscriptions.GetPlansAsync(cancellationToken);
            return Results.Ok(plans);
        }
        catch (MaxioApiException exception)
        {
            _logger.LogWarning("Maxio returned status {StatusCode} while listing subscription plans.", (int)exception.StatusCode);
            return Results.Problem("The billing provider could not return subscription plans.", statusCode: StatusCodes.Status502BadGateway);
        }
        catch (HttpRequestException)
        {
            _logger.LogWarning("The Maxio request failed while listing subscription plans.");
            return Results.Problem("The billing provider is temporarily unavailable.", statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("The Maxio request timed out while listing subscription plans.");
            return Results.Problem("The billing provider is temporarily unavailable.", statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }
}
