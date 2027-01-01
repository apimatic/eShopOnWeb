using System.Net;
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

public sealed class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest>
{
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly SubscriptionBillingService _subscriptions;
    private readonly ILogger<CreateSubscriptionEndpoint> _logger;

    public CreateSubscriptionEndpoint(
        IHttpContextAccessor httpContextAccessor,
        UserManager<ApplicationUser> userManager,
        SubscriptionBillingService subscriptions,
        ILogger<CreateSubscriptionEndpoint> logger)
    {
        _httpContextAccessor = httpContextAccessor;
        _userManager = userManager;
        _subscriptions = subscriptions;
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions", HandleAsync)
            .RequireAuthorization()
            .Produces<SubscriptionDto>()
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request)
    {
        var context = _httpContextAccessor.HttpContext;
        var cancellationToken = context?.RequestAborted ?? CancellationToken.None;
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.BadRequest(new { message = "planHandle is required." });
        }

        var principal = context?.User;
        var userName = principal?.Identity?.Name;
        var user = string.IsNullOrWhiteSpace(userName) ? null : await _userManager.FindByNameAsync(userName);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            return Results.BadRequest(new { message = "The account needs an email address before subscribing." });
        }

        try
        {
            var subscription = await _subscriptions.SubscribeAsync(user, request.PlanHandle.Trim(), cancellationToken);
            return subscription is null ? Results.NotFound(new { message = "The requested subscription plan was not found." }) : Results.Ok(subscription);
        }
        catch (MaxioApiException exception)
        {
            _logger.LogWarning("Maxio returned status {StatusCode} while creating a subscription.", (int)exception.StatusCode);
            if (exception.StatusCode == HttpStatusCode.Conflict)
            {
                return Results.Conflict(new { message = "The subscription is still being processed. Check your subscriptions and retry shortly if it is missing." });
            }

            return Results.Problem("The billing provider could not complete the subscription request.", statusCode: StatusCodes.Status502BadGateway);
        }
        catch (HttpRequestException)
        {
            _logger.LogWarning("The Maxio request failed while creating a subscription.");
            return Results.Problem("The billing provider is temporarily unavailable. Retry the same plan to safely resume the request.", statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("The Maxio request timed out while creating a subscription.");
            return Results.Problem("The billing provider is temporarily unavailable. Retry the same plan to safely resume the request.", statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }
}
