using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionPlansEndpoint : IEndpoint<IResult, IMaxioSubscriptionService>
{
    private readonly ILogger<SubscriptionPlansEndpoint> _logger;

    public SubscriptionPlansEndpoint(ILogger<SubscriptionPlansEndpoint> logger) => _logger = logger;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                async (IMaxioSubscriptionService service, CancellationToken cancellationToken) =>
                    await HandleAsync(service, cancellationToken))
            .Produces<SubscriptionPlanResponse[]>()
            .WithTags("Subscriptions");
    }

    public Task<IResult> HandleAsync(IMaxioSubscriptionService service) =>
        HandleAsync(service, CancellationToken.None);

    public async Task<IResult> HandleAsync(IMaxioSubscriptionService service, CancellationToken cancellationToken = default)
    {
        try
        {
            return Results.Ok(await service.GetPlansAsync(cancellationToken));
        }
        catch (MaxioApiException exception)
        {
            _logger.LogError("Maxio plan request failed with HTTP {StatusCode}: {ErrorSummary}", (int)exception.StatusCode, exception.ErrorSummary);
            return Results.Problem("The billing service could not load subscription plans.", statusCode: StatusCodes.Status502BadGateway);
        }
        catch (MaxioCatalogException exception)
        {
            _logger.LogError("Maxio subscription catalog configuration is invalid: {Reason}", exception.Message);
            return Results.Problem("The subscription catalog is not available.", statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }
}
