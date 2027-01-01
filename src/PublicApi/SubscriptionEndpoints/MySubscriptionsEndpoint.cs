using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult>
{
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly SubscriptionBillingService _subscriptions;
    private readonly ILogger<MySubscriptionsEndpoint> _logger;

    public MySubscriptionsEndpoint(
        IHttpContextAccessor httpContextAccessor,
        UserManager<ApplicationUser> userManager,
        SubscriptionBillingService subscriptions,
        ILogger<MySubscriptionsEndpoint> logger)
    {
        _httpContextAccessor = httpContextAccessor;
        _userManager = userManager;
        _subscriptions = subscriptions;
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions", HandleAsync)
            .RequireAuthorization()
            .Produces<SubscriptionDto[]>()
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync()
    {
        var context = _httpContextAccessor.HttpContext;
        var cancellationToken = context?.RequestAborted ?? CancellationToken.None;
        var userName = context?.User.Identity?.Name;
        var user = string.IsNullOrWhiteSpace(userName) ? null : await _userManager.FindByNameAsync(userName);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        try
        {
            var items = await _subscriptions.GetMySubscriptionsAsync(user, cancellationToken);
            return Results.Ok(items);
        }
        catch (MaxioApiException exception)
        {
            _logger.LogWarning("Maxio returned status {StatusCode} while listing the caller's subscriptions.", (int)exception.StatusCode);
            return Results.Problem("The billing provider could not return subscriptions.", statusCode: StatusCodes.Status502BadGateway);
        }
        catch (HttpRequestException)
        {
            _logger.LogWarning("The Maxio request failed while listing the caller's subscriptions.");
            return Results.Problem("The billing provider is temporarily unavailable.", statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("The Maxio request timed out while listing the caller's subscriptions.");
            return Results.Problem("The billing provider is temporarily unavailable.", statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }
}
