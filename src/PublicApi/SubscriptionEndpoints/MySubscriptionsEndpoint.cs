using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListMySubscriptionsResponse : BaseResponse
{
    public ListMySubscriptionsResponse(System.Guid correlationId) : base(correlationId) { }
    public ListMySubscriptionsResponse() { }
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}

/// <summary>Lists the caller's subscriptions</summary>
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public class MySubscriptionsEndpoint : EndpointBaseAsync
    .WithoutRequest
    .WithActionResult<ListMySubscriptionsResponse>
{
    private readonly ISubscriptionService _subscriptions;
    private readonly UserManager<ApplicationUser> _users;

    public MySubscriptionsEndpoint(ISubscriptionService subscriptions, UserManager<ApplicationUser> users)
    {
        _subscriptions = subscriptions;
        _users = users;
    }

    [HttpGet("api/my-subscriptions")]
    [SwaggerOperation(Summary = "Lists my subscriptions", OperationId = "subscriptions.mine", Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<ListMySubscriptionsResponse>> HandleAsync(CancellationToken cancellationToken = default)
    {
        var who = await SubscriptionEndpointSupport.ResolveAsync(User, _users);
        if (who is null) return Unauthorized();
        try
        {
            var subs = await _subscriptions.ListMineAsync(who, cancellationToken);
            return new ListMySubscriptionsResponse(System.Guid.NewGuid()) { Subscriptions = subs.Select(SubscriptionDto.From).ToList() };
        }
        catch (SubscriptionException ex)
        {
            return SubscriptionEndpointSupport.ToResult(ex);
        }
    }
}
