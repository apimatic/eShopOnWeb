using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AutoMapper;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Caching.Memory;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// List Subscription Plans
/// </summary>
public class SubscriptionPlanListEndpoint : IEndpoint<IResult, ISubscriptionService, CancellationToken>
{
    private const string CACHE_KEY = "subscription-plans";

    // Browsing should neither wait for Maxio every time nor use up the few concurrent calls it allows per site.
    private static readonly TimeSpan _cacheDuration = TimeSpan.FromSeconds(30);

    private readonly IMapper _mapper;
    private readonly IMemoryCache _cache;

    public SubscriptionPlanListEndpoint(IMapper mapper, IMemoryCache cache)
    {
        _mapper = mapper;
        _cache = cache;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService subscriptionService, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(subscriptionService, cancellationToken);
            })
            .Produces<ListSubscriptionPlansResponse>()
            .Produces(StatusCodes.Status401Unauthorized)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ISubscriptionService subscriptionService, CancellationToken cancellationToken)
    {
        var response = new ListSubscriptionPlansResponse();

        if (!_cache.TryGetValue(CACHE_KEY, out IReadOnlyList<BillingPlan>? plans))
        {
            plans = await subscriptionService.ListPlansAsync(cancellationToken);
            _cache.Set(CACHE_KEY, plans, _cacheDuration);
        }

        response.SubscriptionPlans.AddRange(plans!.Select(_mapper.Map<SubscriptionPlanDto>));

        return Results.Ok(response);
    }
}
