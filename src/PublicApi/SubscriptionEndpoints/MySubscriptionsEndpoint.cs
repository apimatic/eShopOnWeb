using System;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class MySubscriptionsResponse : BaseResponse
{
    public MySubscriptionsResponse(Guid correlationId) : base(correlationId) { }
    public MySubscriptionsResponse() { }
    public SubscriptionList Result { get; set; } = new();
}

/// <summary>Lists the caller's own subscriptions.</summary>
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public class MySubscriptionsEndpoint : EndpointBaseAsync.WithoutRequest.WithActionResult<MySubscriptionsResponse>
{
    private readonly ISubscriptionService _service;
    public MySubscriptionsEndpoint(ISubscriptionService service) => _service = service;

    [HttpGet("api/my-subscriptions")]
    [SwaggerOperation(Summary = "Lists the caller's subscriptions", OperationId = "subscriptions.mine", Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<MySubscriptionsResponse>> HandleAsync(CancellationToken cancellationToken = default)
    {
        var response = new MySubscriptionsResponse();
        response.Result = await _service.ListMineAsync(CallerIdentity.From(User), cancellationToken);
        return response;
    }
}
