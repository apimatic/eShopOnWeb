using System;
using System.ComponentModel.DataAnnotations;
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
/// Subscribes the authenticated shopper to one of the plans offered by Maxio.
/// </summary>
public class SubscriptionCreateEndpoint : IEndpoint<IResult, SubscribeRequest, ISubscriptionService, HttpContext>
{
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ILogger<SubscriptionCreateEndpoint> _logger;

    public SubscriptionCreateEndpoint(
        UserManager<ApplicationUser> userManager,
        ILogger<SubscriptionCreateEndpoint> logger)
    {
        _userManager = userManager;
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (SubscribeRequest request, ISubscriptionService service, HttpContext context) =>
            {
                return await HandleAsync(request, service, context);
            })
            .Produces<SubscribeResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, ISubscriptionService service, HttpContext context)
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle) || request.PlanHandle.Length > 200)
        {
            return Results.BadRequest(new { error = "planHandle is required (max 200 characters)." });
        }

        var correlationId = request.CorrelationId();
        using var scope = SubscriptionEndpointSupport.LogScope(_logger, correlationId);
        var (user, identityError) = await SubscriptionEndpointSupport.ResolveUserAsync(context, _userManager);
        if (identityError is not null) return identityError;

        using var budget = SubscriptionEndpointSupport.CreateBudget(context);
        try
        {
            var subscription = await service.SubscribeAsync(user!, request.PlanHandle, correlationId, budget.Token);
            return Results.Ok(new SubscribeResponse(correlationId) { Subscription = subscription });
        }
        catch (MaxioGatewayException ex)
        {
            return SubscriptionEndpointSupport.Failure(ex);
        }
    }
}
