using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Builder;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeRequest : BaseRequest
{
    public string PlanHandle { get; set; } = string.Empty;

    [JsonIgnore]
    public string UserName { get; set; } = string.Empty;
}

public class SubscribeResponse : BaseResponse
{
    public SubscribeResponse(System.Guid correlationId) : base(correlationId)
    {
    }

    public SubscribeResponse()
    {
    }

    public bool Created { get; set; }

    public SubscriptionDto Subscription { get; set; } = new();
}

public class SubscribeEndpoint : MinimalApi.Endpoint.IEndpoint<Microsoft.AspNetCore.Http.IResult, SubscribeRequest, Microsoft.eShopWeb.ApplicationCore.Interfaces.ISubscriptionBillingService>
{
    private readonly Microsoft.AspNetCore.Http.IHttpContextAccessor _httpContextAccessor;

    public SubscribeEndpoint(Microsoft.AspNetCore.Http.IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(Microsoft.AspNetCore.Routing.IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Microsoft.AspNetCore.Authorization.Authorize(AuthenticationSchemes = Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, System.Security.Claims.ClaimsPrincipal user, Microsoft.eShopWeb.ApplicationCore.Interfaces.ISubscriptionBillingService billingService) =>
            {
                request.UserName = SubscriptionIdentity.GetUserName(user) ?? string.Empty;
                return await HandleAsync(request, billingService);
            })
            .Produces<SubscribeResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async System.Threading.Tasks.Task<Microsoft.AspNetCore.Http.IResult> HandleAsync(
        SubscribeRequest request,
        Microsoft.eShopWeb.ApplicationCore.Interfaces.ISubscriptionBillingService billingService)
    {
        if (string.IsNullOrWhiteSpace(request.UserName))
        {
            return Microsoft.AspNetCore.Http.Results.Unauthorized();
        }

        var ct = _httpContextAccessor.HttpContext?.RequestAborted ?? System.Threading.CancellationToken.None;
        var result = await billingService.SubscribeAsync(
            request.UserName,
            request.PlanHandle,
            request.CorrelationId(),
            ct);

        var response = new SubscribeResponse(request.CorrelationId())
        {
            Created = result.Created,
            Subscription = SubscriptionDto.From(result.Subscription)
        };

        return result.Created
            ? Microsoft.AspNetCore.Http.Results.Created("api/my-subscriptions", response)
            : Microsoft.AspNetCore.Http.Results.Ok(response);
    }
}
