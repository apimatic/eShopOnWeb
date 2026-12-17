using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Builder;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class MySubscriptionsRequest : BaseRequest
{
    [JsonIgnore]
    public string UserName { get; init; } = string.Empty;
}

public class MySubscriptionsResponse : BaseResponse
{
    public MySubscriptionsResponse(System.Guid correlationId) : base(correlationId)
    {
    }

    public MySubscriptionsResponse()
    {
    }

    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}

public class MySubscriptionsEndpoint : MinimalApi.Endpoint.IEndpoint<Microsoft.AspNetCore.Http.IResult, MySubscriptionsRequest, ISubscriptionBillingService>
{
    private readonly Microsoft.AspNetCore.Http.IHttpContextAccessor _httpContextAccessor;

    public MySubscriptionsEndpoint(Microsoft.AspNetCore.Http.IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(Microsoft.AspNetCore.Routing.IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Microsoft.AspNetCore.Authorization.Authorize(AuthenticationSchemes = Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerDefaults.AuthenticationScheme)] async
            (System.Security.Claims.ClaimsPrincipal user, ISubscriptionBillingService billingService) =>
            {
                var request = new MySubscriptionsRequest
                {
                    UserName = SubscriptionIdentity.GetUserName(user) ?? string.Empty
                };
                return await HandleAsync(request, billingService);
            })
            .Produces<MySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async System.Threading.Tasks.Task<Microsoft.AspNetCore.Http.IResult> HandleAsync(
        MySubscriptionsRequest request,
        ISubscriptionBillingService billingService)
    {
        var ct = _httpContextAccessor.HttpContext?.RequestAborted ?? System.Threading.CancellationToken.None;
        var subscriptions = await billingService.GetSubscriptionsAsync(request.UserName, request.CorrelationId(), ct);

        var response = new MySubscriptionsResponse(request.CorrelationId());
        foreach (var subscription in subscriptions)
        {
            response.Subscriptions.Add(SubscriptionDto.From(subscription));
        }

        return Microsoft.AspNetCore.Http.Results.Ok(response);
    }
}
