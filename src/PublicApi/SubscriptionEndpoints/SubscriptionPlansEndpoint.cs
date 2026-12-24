using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Options;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the subscribable plans from the configured Maxio product family.
/// </summary>
public class SubscriptionPlansEndpoint : IEndpoint<IResult, SubscriptionPlansRequest, IMaxioBillingService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly IOptions<MaxioOptions> _options;
    private readonly ICurrentUserService _currentUser;

    public SubscriptionPlansEndpoint(
        IHttpContextAccessor httpContextAccessor,
        IOptions<MaxioOptions> options,
        ICurrentUserService currentUser)
    {
        _httpContextAccessor = httpContextAccessor;
        _options = options;
        _currentUser = currentUser;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (IMaxioBillingService billingService) =>
            {
                return await HandleAsync(new SubscriptionPlansRequest(), billingService);
            })
            .Produces<SubscriptionPlansResponse>()
            .Produces(StatusCodes.Status401Unauthorized)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionPlansRequest request, IMaxioBillingService billingService)
    {
        var user = await _currentUser.GetCurrentUserAsync();
        if (user == null)
        {
            return Results.Unauthorized();
        }

        var cancellationToken = _httpContextAccessor.HttpContext?.RequestAborted ?? CancellationToken.None;
        var plans = await billingService.GetPlansAsync(cancellationToken);
        var response = new SubscriptionPlansResponse(request.CorrelationId())
        {
            ProductFamilyHandle = _options.Value.ProductFamilyHandle ?? string.Empty,
            Plans = plans.Select(SubscriptionPlanDto.FromPlan).ToList()
        };

        return Results.Ok(response);
    }
}

public class SubscriptionPlansRequest : BaseRequest
{
}

public class SubscriptionPlansResponse : BaseResponse
{
    public SubscriptionPlansResponse()
    {
    }

    public SubscriptionPlansResponse(Guid correlationId) : base(correlationId)
    {
    }

    public string ProductFamilyHandle { get; set; } = string.Empty;
    public List<SubscriptionPlanDto> Plans { get; set; } = new List<SubscriptionPlanDto>();
}