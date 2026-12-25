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

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, MySubscriptionsRequest, IMaxioSubscriptionService>
{
    private readonly ILogger<MySubscriptionsEndpoint> _logger;

    public MySubscriptionsEndpoint(ILogger<MySubscriptionsEndpoint> logger) => _logger = logger;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                async (HttpContext context, IMaxioSubscriptionService service) =>
                {
                    var request = new MySubscriptionsRequest
                    {
                        Caller = context.User,
                        CancellationToken = context.RequestAborted
                    };
                    return await HandleAsync(request, service);
                })
            .Produces<SubscriptionResponse[]>()
            .WithTags("Subscriptions");
    }

    public async Task<IResult> HandleAsync(MySubscriptionsRequest request, IMaxioSubscriptionService service)
    {
        try
        {
            return Results.Ok(await service.GetMySubscriptionsAsync(
                request.Caller ?? new System.Security.Claims.ClaimsPrincipal(),
                request.CancellationToken));
        }
        catch (UnauthorizedAccessException)
        {
            return Results.Unauthorized();
        }
        catch (MaxioApiException exception)
        {
            _logger.LogError("Maxio account subscription request failed with HTTP {StatusCode}: {ErrorSummary}", (int)exception.StatusCode, exception.ErrorSummary);
            return Results.Problem("The billing service could not load your subscriptions.", statusCode: StatusCodes.Status502BadGateway);
        }
        catch (MaxioCatalogException exception)
        {
            _logger.LogError("Maxio subscription catalog configuration is invalid: {Reason}", exception.Message);
            return Results.Problem("The subscription catalog is not available.", statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }
}
