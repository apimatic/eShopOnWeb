using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Lists the authenticated shopper's subscriptions, refreshed from Maxio.
/// </summary>
public class MySubscriptionListEndpoint : IEndpoint<IResult, ISubscriptionService, HttpContext>
{
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ILogger<MySubscriptionListEndpoint> _logger;

    public MySubscriptionListEndpoint(
        UserManager<ApplicationUser> userManager,
        ILogger<MySubscriptionListEndpoint> logger)
    {
        _userManager = userManager;
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ISubscriptionService service, HttpContext context) =>
            {
                return await HandleAsync(service, context);
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ISubscriptionService service, HttpContext context)
    {
        var correlationId = Guid.NewGuid();
        using var scope = SubscriptionEndpointSupport.LogScope(_logger, correlationId);
        var (user, identityError) = await SubscriptionEndpointSupport.ResolveUserAsync(context, _userManager);
        if (identityError is not null) return identityError;

        using var budget = SubscriptionEndpointSupport.CreateBudget(context);
        try
        {
            var subscriptions = await service.ListMineAsync(user!.UserKey, correlationId, budget.Token);
            return Results.Ok(new ListMySubscriptionsResponse(correlationId)
            {
                Subscriptions = new System.Collections.Generic.List<SubscriptionDto>(subscriptions)
            });
        }
        catch (MaxioGatewayException ex)
        {
            return SubscriptionEndpointSupport.Failure(ex);
        }
    }
}
