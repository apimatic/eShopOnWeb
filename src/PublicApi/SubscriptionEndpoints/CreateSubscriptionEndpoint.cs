using System;
using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of a plan returned by GET api/subscription-plans. Optional when a default plan is configured.</summary>
    public string? PlanHandle { get; set; }

    [JsonIgnore]
    public string? UserName { get; set; }

    [JsonIgnore]
    public CancellationToken CancellationToken { get; set; }
}

public class CreateSubscriptionResponse : BaseResponse
{
    public CreateSubscriptionResponse(Guid correlationId) : base(correlationId) { }
    public CreateSubscriptionResponse() { }

    public SubscriptionDto? Subscription { get; set; }

    /// <summary>True when the user already held this subscription (e.g. a double submit); nothing new was created.</summary>
    public bool AlreadySubscribed { get; set; }
}

/// <summary>
/// Subscribe the authenticated user to a plan
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (CreateSubscriptionRequest request, ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) =>
            {
                request.UserName = user.Identity?.Name;
                request.CancellationToken = ct;
                return await HandleAsync(request, service);
            })
            .Produces<CreateSubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, ISubscriptionService service)
    {
        try
        {
            var result = await service.SubscribeAsync(request.UserName, request.PlanHandle, request.CancellationToken);
            return Results.Ok(new CreateSubscriptionResponse(request.CorrelationId())
            {
                Subscription = result.Subscription,
                AlreadySubscribed = result.AlreadySubscribed,
            });
        }
        catch (SubscriptionException ex)
        {
            return SubscriptionEndpointResults.Failure(ex);
        }
    }
}
