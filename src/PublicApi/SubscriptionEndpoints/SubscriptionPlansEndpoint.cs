using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Builder;
using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListSubscriptionPlansRequest : BaseRequest
{
    public string UserName { get; init; } = string.Empty;
}

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(System.Guid correlationId) : base(correlationId)
    {
    }

    public ListSubscriptionPlansResponse()
    {
    }

    public bool IsPartial { get; set; }

    public List<SubscriptionPlanDto> Plans { get; set; } = new();
}

public class SubscriptionPlansEndpoint : MinimalApi.Endpoint.IEndpoint<Microsoft.AspNetCore.Http.IResult, ListSubscriptionPlansRequest, ISubscriptionBillingService>
{
    private readonly Microsoft.AspNetCore.Http.IHttpContextAccessor _httpContextAccessor;

    public SubscriptionPlansEndpoint(Microsoft.AspNetCore.Http.IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(Microsoft.AspNetCore.Routing.IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Microsoft.AspNetCore.Authorization.Authorize(AuthenticationSchemes = Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerDefaults.AuthenticationScheme)] async
            (System.Security.Claims.ClaimsPrincipal user, ISubscriptionBillingService billingService) =>
            {
                var request = new ListSubscriptionPlansRequest
                {
                    UserName = SubscriptionIdentity.GetUserName(user) ?? string.Empty
                };
                return await HandleAsync(request, billingService);
            })
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async System.Threading.Tasks.Task<Microsoft.AspNetCore.Http.IResult> HandleAsync(
        ListSubscriptionPlansRequest request,
        ISubscriptionBillingService billingService)
    {
        var ct = _httpContextAccessor.HttpContext?.RequestAborted ?? System.Threading.CancellationToken.None;
        var result = await billingService.GetAvailablePlansAsync(request.UserName, request.CorrelationId(), ct);

        var response = new ListSubscriptionPlansResponse(request.CorrelationId())
        {
            IsPartial = result.IsPartial
        };

        foreach (var plan in result.Plans)
        {
            response.Plans.Add(SubscriptionPlanDto.From(plan));
        }

        return Microsoft.AspNetCore.Http.Results.Ok(response);
    }
}
