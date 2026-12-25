using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class CreateSubscriptionEndpoint : IEndpoint<IResult, SubscribeToPlanRequest, IMaxioSubscriptionService>
{
    private readonly ILogger<CreateSubscriptionEndpoint> _logger;

    public CreateSubscriptionEndpoint(ILogger<CreateSubscriptionEndpoint> logger) => _logger = logger;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                async (SubscribeToPlanRequest request, HttpContext context, IMaxioSubscriptionService service) =>
                {
                    request.Caller = context.User;
                    request.CancellationToken = context.RequestAborted;
                    return await HandleAsync(request, service);
                })
            .Produces<SubscriptionResponse>()
            .WithTags("Subscriptions");
    }

    public async Task<IResult> HandleAsync(SubscribeToPlanRequest request, IMaxioSubscriptionService service)
    {
        try
        {
            return Results.Ok(await service.SubscribeAsync(
                request.Caller ?? new System.Security.Claims.ClaimsPrincipal(),
                request.ProductHandle,
                request.CancellationToken));
        }
        catch (ArgumentException exception)
        {
            return Results.BadRequest(new { error = exception.Message });
        }
        catch (KeyNotFoundException)
        {
            return Results.NotFound(new { error = "The requested subscription plan was not found." });
        }
        catch (UnauthorizedAccessException)
        {
            return Results.Unauthorized();
        }
        catch (InvalidOperationException exception)
        {
            return Results.BadRequest(new { error = exception.Message });
        }
        catch (MaxioApiException exception)
        {
            _logger.LogError("Maxio subscription request failed with HTTP {StatusCode}: {ErrorSummary}", (int)exception.StatusCode, exception.ErrorSummary);
            return Results.Problem("The billing service could not complete the subscription request.", statusCode: StatusCodes.Status502BadGateway);
        }
        catch (MaxioCatalogException exception)
        {
            _logger.LogError("Maxio subscription catalog configuration is invalid: {Reason}", exception.Message);
            return Results.Problem("The subscription catalog is not available.", statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }
}
