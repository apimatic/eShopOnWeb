using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public record ReconciliationRequest(string? From, string? To, CancellationToken Ct);

/// <summary>Operator: PayPal's transactions for a date range lined up against eShop payments, both ways.</summary>
public class ReconciliationEndpoint : IEndpoint<IResult, ReconciliationRequest, ReconciliationService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, ReconciliationService svc, CancellationToken ct) =>
                await HandleAsync(new ReconciliationRequest(from, to, ct), svc))
            .Produces<ReconciliationReport>().WithTags("ReconciliationEndpoints");
    }

    public async Task<IResult> HandleAsync(ReconciliationRequest r, ReconciliationService svc)
    {
        static DateTimeOffset Parse(string? s, string name) =>
            DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t)
                ? t : throw new PaymentException(400, "invalid_date", $"'{name}' must be an ISO-8601 date-time.");
        var from = Parse(r.From, "from");
        var to = Parse(r.To, "to");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(r.Ct);
        budget.CancelAfter(TimeSpan.FromMinutes(3));
        return Results.Ok(await svc.Run(from, to, budget.Token));
    }
}
