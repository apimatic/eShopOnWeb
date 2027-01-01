using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionPlanListEndpoint : IEndpoint<IResult, SubscriptionEnrollmentService>
{
    private readonly SubscriptionEnrollmentService _subscriptions;
    private readonly ILogger<SubscriptionPlanListEndpoint> _logger;

    public SubscriptionPlanListEndpoint(
        SubscriptionEnrollmentService subscriptions,
        ILogger<SubscriptionPlanListEndpoint> logger)
    {
        _subscriptions = subscriptions;
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (CancellationToken cancellationToken) => await HandleAsync(_subscriptions, cancellationToken))
            .Produces<SubscriptionPlanDto[]>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscriptionEnrollmentService subscriptions)
        => HandleAsync(subscriptions, CancellationToken.None);

    private async Task<IResult> HandleAsync(SubscriptionEnrollmentService subscriptions, CancellationToken cancellationToken)
    {
        try
        {
            return Results.Ok(await subscriptions.GetPlansAsync(cancellationToken));
        }
        catch (MaxioApiException exception)
        {
            _logger.LogWarning("Maxio plan lookup failed with HTTP {StatusCode}.", (int)exception.StatusCode);
            return Results.Problem("The billing service is unavailable.", statusCode: StatusCodes.Status502BadGateway);
        }
    }
}
