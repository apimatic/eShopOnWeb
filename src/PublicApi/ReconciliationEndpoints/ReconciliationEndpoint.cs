using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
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
    public ReconciliationRequest(string? from, string? to, CancellationToken cancellationToken)
    {
        From = from;
        To = to;
        CancellationToken = cancellationToken;
    }

    public string? From { get; }
    public string? To { get; }
    public CancellationToken CancellationToken { get; }
}

public class ReconciliationResponse : BaseResponse
{
    public ReconciliationResponse(Guid correlationId) : base(correlationId) { }

    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }

    /// <summary>False when the PayPal side could not be read in full; see <see cref="IncompleteReason"/>.</summary>
    public bool Complete { get; set; }
    public string? IncompleteReason { get; set; }

    /// <summary>PayPal's reporting lags live activity; movements after this instant are not in PayPal's report yet.</summary>
    public DateTimeOffset? PayPalDataRefreshedAt { get; set; }

    public int PayPalTransactionCount { get; set; }
    public int EshopTransactionCount { get; set; }
    public int MatchedCount { get; set; }
    public int DiscrepancyCount { get; set; }
    public int PagesRead { get; set; }
    public IReadOnlyList<ReconciliationLine> Lines { get; set; } = Array.Empty<ReconciliationLine>();
}

/// <summary>
/// Operator: PayPal's own record of transactions in a date range lined up against eShop's orders, so money one side
/// knows about and the other does not is visible. Covers every page of the range.
/// </summary>
public class ReconciliationEndpoint : IEndpoint<IResult, ReconciliationRequest, ReconciliationService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, ReconciliationService service, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(new ReconciliationRequest(from, to, cancellationToken), service);
            })
            .Produces<ReconciliationResponse>()
            .WithTags("ReconciliationEndpoints");
    }

    public async Task<IResult> HandleAsync(ReconciliationRequest request, ReconciliationService service)
    {
        var from = ParseIso(request.From, "from");
        var to = ParseIso(request.To, "to");

        var report = await service.RunAsync(from, to, request.CancellationToken);
        return Results.Ok(new ReconciliationResponse(request.CorrelationId())
        {
            From = report.From,
            To = report.To,
            Complete = report.Complete,
            IncompleteReason = report.IncompleteReason,
            PayPalDataRefreshedAt = report.PayPalLastRefreshed,
            PayPalTransactionCount = report.PayPalTransactionCount,
            EshopTransactionCount = report.EshopTransactionCount,
            MatchedCount = report.MatchedCount,
            DiscrepancyCount = report.DiscrepancyCount,
            PagesRead = report.PagesRead,
            Lines = report.Lines,
        });
    }

    private static DateTimeOffset ParseIso(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new PaymentException(PaymentErrorCode.Validation, $"Query parameter '{name}' (ISO-8601 date-time) is required.");
        // A '+' offset that was not URL-encoded arrives as a space ("...T00:00:00 01:00").
        value = Regex.Replace(value.Trim(), @"(T\d{2}:\d{2}(?::\d{2}(?:\.\d+)?)?) (\d{2}:?\d{2})$", "$1+$2");
        if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
            throw new PaymentException(PaymentErrorCode.Validation, $"Query parameter '{name}' is not an ISO-8601 date-time.");
        return parsed;
    }
}
