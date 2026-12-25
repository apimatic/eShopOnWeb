using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeRequest : BaseRequest
{
    [Required, StringLength(255)]
    public string ProductHandle { get; init; } = string.Empty;
}

public class SubscribeResponse(SubscribeRequest request, Subscription subscription) : BaseResponse(request.CorrelationId())
{
    public Subscription Subscription { get; } = subscription;
}

public class ListPlansResponse(IReadOnlyList<SubscriptionPlan> plans) : BaseResponse
{
    public IReadOnlyList<SubscriptionPlan> Plans { get; } = plans;
}

public class MySubscriptionsResponse(IReadOnlyList<Subscription> subscriptions) : BaseResponse
{
    public IReadOnlyList<Subscription> Subscriptions { get; } = subscriptions;
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public class ListPlansEndpoint(ISubscriptionBilling billing) : EndpointBaseAsync
    .WithoutRequest.WithActionResult<ListPlansResponse>
{
    [HttpGet("api/subscription-plans")]
    [SwaggerOperation(Summary = "List available recurring plans", Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<ListPlansResponse>> HandleAsync(CancellationToken cancellationToken = default)
    {
        return new ListPlansResponse(await billing.ListPlansAsync(cancellationToken));
    }
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public class SubscribeEndpoint(ISubscriptionBilling billing, UserManager<ApplicationUser> users) : EndpointBaseAsync
    .WithRequest<SubscribeRequest>.WithActionResult<SubscribeResponse>
{
    [HttpPost("api/subscriptions")]
    [SwaggerOperation(Summary = "Enroll in a plan or return the existing enrollment", Tags = new[] { "SubscriptionEndpoints" })]
    [ProducesResponseType(typeof(SubscribeResponse), 201)]
    [ProducesResponseType(typeof(SubscribeResponse), 200)]
    [ProducesResponseType(400)]
    [ProducesResponseType(404)]
    public override async Task<ActionResult<SubscribeResponse>> HandleAsync([FromBody] SubscribeRequest request,
        CancellationToken cancellationToken = default)
    {
        var user = await users.GetUserAsync(User);
        if (user == null) return Unauthorized();
        if (string.IsNullOrWhiteSpace(user.Email)) return Problem(statusCode: 422, title: "An account email is required.");

        var enrollment = await billing.SubscribeAsync(user.Id, user.Email, request.ProductHandle, cancellationToken);
        if (enrollment == null) return Problem(statusCode: 404, title: "Plan not available.");

        var response = new SubscribeResponse(request, enrollment.Subscription);
        return enrollment.Created ? Created("/api/my-subscriptions", response) : Ok(response);
    }
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public class MySubscriptionsEndpoint(ISubscriptionBilling billing, UserManager<ApplicationUser> users) : EndpointBaseAsync
    .WithoutRequest.WithActionResult<MySubscriptionsResponse>
{
    [HttpGet("api/my-subscriptions")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [SwaggerOperation(Summary = "List the signed-in shopper's subscriptions", Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<MySubscriptionsResponse>> HandleAsync(CancellationToken cancellationToken = default)
    {
        var user = await users.GetUserAsync(User);
        if (user == null) return Unauthorized();
        return new MySubscriptionsResponse(await billing.ListSubscriptionsAsync(user.Id, cancellationToken));
    }
}
