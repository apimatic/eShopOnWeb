using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.ReconciliationEndpoints;

public class ReconciliationRequest : BaseRequest
{
    public ReconciliationRequest(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        From = from;
        To = to;
        CancellationToken = cancellationToken;
    }

    public DateTimeOffset From { get; }
    public DateTimeOffset To { get; }
    public CancellationToken CancellationToken { get; }
}

public class ReconciliationResponse : BaseResponse
{
    public ReconciliationResponse(Guid correlationId, ReconciliationReport report) : base(correlationId)
    {
        Report = report;
    }

    public ReconciliationResponse()
    {
    }

    public ReconciliationReport? Report { get; set; }
}

/// <summary>
/// Operator: PayPal's own transaction record for [from, to] (every page, every 31-day window) lined up
/// against eShop orders. <c>report.complete</c> is false if a page cap cut the listing short.
/// </summary>
public class ReconciliationEndpoint : IEndpoint<IResult, ReconciliationRequest, ReconciliationService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, ReconciliationService reconciliation, HttpContext context) =>
            {
                return await HandleAsync(new ReconciliationRequest(ParseIso("from", from), ParseIso("to", to), context.RequestAborted), reconciliation);
            })
            .Produces<ReconciliationResponse>()
            .WithTags("ReconciliationEndpoints");
    }

    public async Task<IResult> HandleAsync(ReconciliationRequest request, ReconciliationService reconciliation)
    {
        var report = await reconciliation.BuildAsync(request.From, request.To, request.CancellationToken);
        return Results.Ok(new ReconciliationResponse(request.CorrelationId(), report));
    }

    private static DateTimeOffset ParseIso(string name, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)
            || !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
        {
            throw PaymentException.Invalid($"'{name}' must be an ISO-8601 date-time, e.g. 2026-12-01T00:00:00Z.");
        }

        return parsed;
    }
}
