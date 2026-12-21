using System.Linq;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Spinwheel;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>
/// The debt manager: link a Spinwheel user, list debts, save details, make debts payable, refresh balances.
/// </summary>
public class LinkEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/debts/link",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (LinkRequest request, ClaimsPrincipal user, DebtService debts, CancellationToken ct) =>
            {
                await debts.LinkAsync(user, request.UserId, ct);
                return Results.Ok(new LinkResponse(request.CorrelationId()) { UserId = request.UserId!.Trim(), Linked = true });
            })
            .Produces<LinkResponse>()
            .WithTags("DebtEndpoints");
    }
}

public class ListDebtsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/debts",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, DebtService debts, CancellationToken ct) =>
            {
                var list = await debts.ListAsync(user, ct);
                return Results.Ok(new ListDebtsResponse(System.Guid.NewGuid()) { Debts = list.Select(DebtDto.From).ToList() });
            })
            .Produces<ListDebtsResponse>()
            .WithTags("DebtEndpoints");
    }
}

public class SaveDebtDetailsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/debts/{debtId}/details",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string debtId, SaveDetailsRequest request, ClaimsPrincipal user, DebtService debts, CancellationToken ct) =>
            {
                await debts.SaveDetailsAsync(user, debtId, request.ToDetails(), ct);
                return Results.Ok(new SaveDetailsResponse(request.CorrelationId()) { DebtId = debtId, Saved = true });
            })
            .Produces<SaveDetailsResponse>()
            .WithTags("DebtEndpoints");
    }
}

public class MakeDebtsPayableEndpoint : IEndpoint
{
    private const int MaxDebts = 100;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/debts/payable",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (MakePayableRequest request, ClaimsPrincipal user, DebtService debts, CancellationToken ct) =>
            {
                if (request.Debts == null || request.Debts.Count == 0)
                    throw new DebtApiException(400, "Send at least one debt.");
                if (request.Debts.Count > MaxDebts)
                    throw new DebtApiException(400, $"Send at most {MaxDebts} debts at a time.");
                if (request.Debts.Any(d => d == null || string.IsNullOrWhiteSpace(d.DebtId)))
                    throw new DebtApiException(400, "Every debt needs a debtId.");

                var sent = request.Debts
                    .Select(d => ((string?)d.DebtId!.Trim(), (DebtDetails?)new DebtDetails
                    {
                        AccountNumber = d.AccountNumber,
                        BillingAddress = d.BillingAddress,
                        CardExpiry = d.CardExpiry
                    }))
                    .ToList();
                var results = await debts.MakePayableAsync(user, sent, ct);
                return Results.Ok(new MakePayableResponse(request.CorrelationId())
                {
                    Debts = results.Select(r => new PayableDebtResult
                    {
                        DebtId = r.DebtId,
                        Saved = r.Saved,
                        Reason = r.Reason,
                        CanBePaid = r.CanBePaid
                    }).ToList()
                });
            })
            .Produces<MakePayableResponse>()
            .WithTags("DebtEndpoints");
    }
}

public class RefreshDebtsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/debts/refresh",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, DebtService debts, CancellationToken ct) =>
            {
                var list = await debts.RefreshAsync(user, ct);
                return Results.Ok(new ListDebtsResponse(System.Guid.NewGuid()) { Debts = list.Select(DebtDto.From).ToList() });
            })
            .Produces<ListDebtsResponse>()
            .WithTags("DebtEndpoints");
    }
}
