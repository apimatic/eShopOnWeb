using System.Security.Claims;
using System.Threading.Tasks;
using AutoMapper;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated user to a plan. Idempotent: ensures a Maxio customer exists for
/// the user and enrolls them in the plan; a repeated call (e.g. a double-click) returns the
/// existing enrollment instead of creating a second customer or subscription.
/// POST /api/subscriptions
/// </summary>
public class SubscriptionCreateEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, IMaxioSubscriptionService, SubscriptionSignupInfo>
{
    private readonly IMapper _mapper;

    public SubscriptionCreateEndpoint(IMapper mapper)
    {
        _mapper = mapper;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (CreateSubscriptionRequest request, IMaxioSubscriptionService subscriptionService, UserManager<ApplicationUser> userManager, ClaimsPrincipal principal) =>
            {
                var signupInfo = await SubscriptionUserResolver.ResolveAsync(userManager, principal);
                if (signupInfo is null)
                {
                    return Results.Unauthorized();
                }

                return await HandleAsync(request, subscriptionService, signupInfo);
            })
            .Produces<CreateSubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, IMaxioSubscriptionService subscriptionService, SubscriptionSignupInfo signupInfo)
    {
        if (string.IsNullOrWhiteSpace(request.ProductHandle))
        {
            return Results.BadRequest(new { error = "productHandle is required." });
        }

        var response = new CreateSubscriptionResponse(request.CorrelationId());

        var subscription = await subscriptionService.SubscribeAsync(signupInfo, request.ProductHandle);

        response.Subscription = _mapper.Map<SubscriptionDto>(subscription);

        // 200 OK for both a newly created enrollment and a pre-existing one: the operation is
        // idempotent, so callers can safely retry.
        return Results.Ok(response);
    }
}