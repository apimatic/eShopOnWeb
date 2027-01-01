using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeRequest : BaseRequest
{
    /// <summary>Handle of the plan to subscribe to (optional: the configured/default plan is used when omitted).</summary>
    public string? PlanHandle { get; set; }
    // Accepted aliases for the same value.
    public string? ProductHandle { get => null; set => PlanHandle ??= value; }
    public string? Handle { get => null; set => PlanHandle ??= value; }
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(System.Guid correlationId) : base(correlationId) { }
    public SubscriptionResponse() { }
    public SubscriptionDto Subscription { get; set; } = new();
}

/// <summary>Subscribes the caller to a plan (idempotent)</summary>
public class SubscriptionSubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest? request, ClaimsPrincipal user, UserManager<ApplicationUser> users, ISubscriptionBillingService billing, CancellationToken ct)
                => await HandleAsync(request ?? new SubscribeRequest(), user, users, billing, ct))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, ClaimsPrincipal user, UserManager<ApplicationUser> users,
        ISubscriptionBillingService billing, CancellationToken ct)
    {
        var caller = await SubscriptionCaller.ResolveAsync(user, users);
        if (caller is null)
        {
            return Results.Unauthorized();
        }

        var subscription = await billing.SubscribeAsync(caller, request.PlanHandle, ct);
        return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = SubscriptionDto.From(subscription) });
    }
}
