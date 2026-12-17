using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public class CreateSubscriptionEndpoint : EndpointBaseAsync
    .WithRequest<CreateSubscriptionRequest>
    .WithActionResult<CreateSubscriptionResponse>
{
    private readonly IMaxioBillingService _billingService;
    private readonly UserManager<ApplicationUser> _userManager;

    public CreateSubscriptionEndpoint(IMaxioBillingService billingService, UserManager<ApplicationUser> userManager)
    {
        _billingService = billingService;
        _userManager = userManager;
    }

    [HttpPost("api/subscriptions")]
    [SwaggerOperation(
        Summary = "Subscribes the signed-in user to a plan",
        Description = "Ensures a Maxio customer exists for the authenticated user and creates a subscription to the requested plan.",
        OperationId = "subscriptions.create",
        Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<CreateSubscriptionResponse>> HandleAsync(
        [FromBody] CreateSubscriptionRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.ProductHandle))
        {
            return BadRequest(new BillingErrorResponse
            {
                StatusCode = 400,
                Message = "productHandle is required."
            });
        }

        var user = await CurrentUser.ResolveAsync(User, _userManager);
        if (user is null)
        {
            return Unauthorized();
        }

        var email = CurrentUser.EmailFor(user);
        if (string.IsNullOrWhiteSpace(email))
        {
            return UnprocessableEntity(new BillingErrorResponse
            {
                StatusCode = 422,
                Message = "The user profile does not contain an email address."
            });
        }

        var correlationId = request.CorrelationId();
        var subscription = await _billingService.SubscribeAsync(
            user.Id,
            email,
            user.UserName ?? email,
            request.ProductHandle.Trim(),
            correlationId,
            cancellationToken);

        var response = new CreateSubscriptionResponse(correlationId)
        {
            Subscription = subscription
        };

        return Created("api/my-subscriptions", response);
    }
}
