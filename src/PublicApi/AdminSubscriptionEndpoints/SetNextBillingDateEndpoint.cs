using System;
using System.Globalization;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.AdminSubscriptionEndpoints;

/// <summary>
/// Staff set the date a subscriber is next billed.
/// </summary>
public class SetNextBillingDateEndpoint : IEndpoint<IResult, SetNextBillingDateRequest, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SetNextBillingDateRequest request, MaxioBillingService billing) =>
            {
                request.SubscriptionId = subscriptionId;
                return await HandleAsync(request, billing);
            })
            .Produces<SetNextBillingDateResponse>()
            .WithTags("AdminSubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SetNextBillingDateRequest request, MaxioBillingService billing)
    {
        var date = string.IsNullOrWhiteSpace(request.Date) ? request.NextBillingDate : request.Date;
        if (!DateTimeOffset.TryParse(
                date,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var nextBillingAt))
        {
            throw new MaxioBillingException(400, "date must be an ISO-8601 date, for example 2026-01-15.");
        }

        var subscription = await billing.SetNextBillingDateAsync(
            request.SubscriptionId, nextBillingAt, billing.RequestAborted);
        return Results.Ok(new SetNextBillingDateResponse(request.CorrelationId())
        {
            Subscription = subscription
        });
    }
}

public class SetNextBillingDateRequest : BaseRequest
{
    public int SubscriptionId { get; set; }
    public string Date { get; set; }
    public string NextBillingDate { get; set; }
}

public class SetNextBillingDateResponse : BaseResponse
{
    public SetNextBillingDateResponse(Guid correlationId) : base(correlationId)
    {
    }

    public SetNextBillingDateResponse()
    {
    }

    public SubscriptionDto Subscription { get; set; }
}
