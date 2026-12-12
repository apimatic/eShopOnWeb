using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the calling shopper's subscriptions, newest first, as Maxio records them.
/// </summary>
public class MySubscriptionListEndpoint : IEndpoint<IResult, ClaimsPrincipal, CancellationToken>
{
    private readonly ISubscriptionBillingService _billing;
    private readonly ILogger<MySubscriptionListEndpoint> _logger;

    public MySubscriptionListEndpoint(ISubscriptionBillingService billing, ILogger<MySubscriptionListEndpoint> logger)
    {
        _billing = billing;
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(user, cancellationToken);
            })
            .Produces<ListMySubscriptionsResponse>()
            .Produces<SubscriptionErrorResponse>(StatusCodes.Status502BadGateway)
            .WithTags(SubscriptionResults.Tag);
    }

    public async Task<IResult> HandleAsync(ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        var response = new ListMySubscriptionsResponse();

        var userName = SubscriptionResults.UserName(user);
        if (userName is null)
        {
            return Results.Unauthorized();
        }

        try
        {
            // Email is contact data used only when creating a customer; listing never creates one.
            var list = await _billing.ListSubscriptionsAsync(new BillingCustomer(userName, string.Empty), cancellationToken);
            response.Subscriptions.AddRange(list.Subscriptions.Select(SubscriptionDto.From));
            return Results.Ok(response);
        }
        catch (SubscriptionBillingException ex)
        {
            return SubscriptionResults.Failure(ex, response.CorrelationId(), _logger);
        }
    }
}

public class ListMySubscriptionsResponse : BaseResponse
{
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}
