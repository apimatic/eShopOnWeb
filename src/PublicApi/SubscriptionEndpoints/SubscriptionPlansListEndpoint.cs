using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    public string Handle { get; set; } = "";
    public string Name { get; set; } = "";
    public long? PriceInCents { get; set; }
    public decimal? Price { get; set; }
    public string BillingInterval { get; set; } = "";
    public string? Description { get; set; }
}

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId) { }
    public ListSubscriptionPlansResponse() { }

    public List<SubscriptionPlanDto> Plans { get; set; } = new();

    /// <summary>True when the plan list was cut short by the page cap.</summary>
    public bool IsTruncated { get; set; }
}

/// <summary>
/// Lists the subscription plans on offer
/// </summary>
public class SubscriptionPlansListEndpoint : IEndpoint<IResult, ISubscriptionService, CancellationToken>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService service, CancellationToken ct) => await HandleAsync(service, ct))
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(ISubscriptionService service, CancellationToken ct) =>
        SubscriptionEndpointSupport.RunAnonymousAsync(async () =>
        {
            var result = await service.ListPlansAsync(ct);
            var response = new ListSubscriptionPlansResponse { IsTruncated = result.IsTruncated };
            response.Plans.AddRange(result.Plans.Select(p => new SubscriptionPlanDto
            {
                Handle = p.Handle, Name = p.Name, PriceInCents = p.PriceInCents, Price = p.Price,
                BillingInterval = p.BillingInterval, Description = p.Description
            }));
            return Results.Ok(response);
        });
}
