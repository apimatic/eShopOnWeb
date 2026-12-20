using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Shows the authenticated shopper's subscriptions, as recorded in Maxio.</summary>
public class MySubscriptionListEndpoint : IEndpoint<IResult, SubscriptionEndpointContext>
{
    private readonly ILogger<MySubscriptionListEndpoint> _logger;

    public MySubscriptionListEndpoint(ILogger<MySubscriptionListEndpoint> logger) => _logger = logger;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscriptionEndpointContext context) => await HandleAsync(context))
            .Produces<MySubscriptionListResponse>()
            .Produces(StatusCodes.Status401Unauthorized)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionEndpointContext context)
    {
        var user = await SubscriptionUserResolver.ResolveAsync(context.Http, context.UserManager);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        var response = new MySubscriptionListResponse(Guid.NewGuid());
        try
        {
            response.Subscriptions = await context.Service.GetSubscriptionsAsync(user, context.RequestAborted);
        }
        catch (MaxioApiException exception)
        {
            return SubscriptionEndpointErrors.FromMaxio(exception, _logger);
        }
        catch (OptionsValidationException exception)
        {
            return SubscriptionEndpointErrors.FromOptions(exception, _logger);
        }

        return Results.Ok(response);
    }
}
