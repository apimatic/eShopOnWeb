using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Lists the plans published in the configured Maxio product family.</summary>
public class SubscriptionPlansListEndpoint : IEndpoint<IResult, ListSubscriptionPlansRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, HttpContext context, ISubscriptionService service) =>
            {
                var identity = SubscriptionEndpointHelpers.TryGetIdentity(user);
                if (identity is null)
                {
                    return Results.Unauthorized();
                }

                return await HandleAsync(new ListSubscriptionPlansRequest(context.RequestAborted), service);
            })
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints")
            .WithMetadata(new SwaggerOperationAttribute
            {
                Summary = "List subscription plans",
                Description = "Lists active plans from the configured Maxio product family.",
                OperationId = "subscriptions.listPlans",
                Tags = new[] { "SubscriptionEndpoints" }
            });
    }

    public async Task<IResult> HandleAsync(ListSubscriptionPlansRequest request, ISubscriptionService service)
    {
        var plans = await service.GetPlansAsync(request.CancellationToken);
        var response = new ListSubscriptionPlansResponse(request.CorrelationId())
        {
            Plans = plans.ToList()
        };

        return Results.Ok(response);
    }
}

public class ListSubscriptionPlansRequest : BaseRequest
{
    public CancellationToken CancellationToken { get; }

    public ListSubscriptionPlansRequest() : this(CancellationToken.None)
    {
    }

    public ListSubscriptionPlansRequest(CancellationToken cancellationToken)
    {
        CancellationToken = cancellationToken;
    }
}

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId)
    {
    }

    public ListSubscriptionPlansResponse()
    {
    }

    public IList<SubscriptionPlanDto> Plans { get; set; } = new List<SubscriptionPlanDto>();
}
