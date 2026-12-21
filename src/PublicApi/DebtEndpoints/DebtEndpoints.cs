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
using Microsoft.Extensions.DependencyInjection;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

public class LinkRequest
{
    public string? UserId { get; set; }
}

public class PayableDebtRequest : DebtDetails
{
    public string? DebtId { get; set; }
}

public class PayableRequest
{
    public List<PayableDebtRequest>? Debts { get; set; }
}

public class PayableDebtResult
{
    public string DebtId { get; set; } = "";
    public bool Saved { get; set; }
    public string? Reason { get; set; }
    public bool CanBePaid { get; set; }
}

public class PayableResponse
{
    public List<PayableDebtResult> Debts { get; set; } = new();
}

public class LinkResponse
{
    public string UserId { get; set; } = "";
}

/// <summary>Shared plumbing: who is calling, which Spinwheel user they linked, how a failure is answered.</summary>
internal static class DebtEndpointSupport
{
    public const string Tag = "DebtEndpoints";

    public static IResult Fail(DebtException ex) =>
        Results.Json(new { statusCode = ex.StatusCode, message = ex.Message }, statusCode: ex.StatusCode);

    public static IResult Fail(int status, string reason) =>
        Results.Json(new { statusCode = status, message = reason }, statusCode: status);

    public static async Task<string> LinkedUserAsync(ClaimsPrincipal caller, DebtLinkStore links)
    {
        var id = await links.GetAsync(caller);
        return id ?? throw new DebtException(400, "Link your Spinwheel user first (PUT /api/debts/link).");
    }

    public static async Task<IResult> Run(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (DebtException ex)
        {
            return Fail(ex);
        }
    }
}

/// <summary>Links the signed-in shopper to their existing Spinwheel user.</summary>
public class LinkDebtUserEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/debts/link",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (LinkRequest request, ClaimsPrincipal caller, DebtLinkStore links, SpinwheelDebtService debts, CancellationToken ct) =>
                await DebtEndpointSupport.Run(async () =>
                {
                    var userId = request?.UserId?.Trim();
                    if (string.IsNullOrEmpty(userId)) return DebtEndpointSupport.Fail(400, "userId is required.");
                    await debts.EnsureUserExistsAsync(userId, ct);
                    if (!await links.SetAsync(caller, userId)) return DebtEndpointSupport.Fail(401, "Your account could not be found.");
                    return Results.Ok(new LinkResponse { UserId = userId });
                }))
            .Produces<LinkResponse>()
            .WithTags(DebtEndpointSupport.Tag);
    }
}

/// <summary>Lists every debt Spinwheel holds for the shopper.</summary>
public class ListDebtsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/debts",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal caller, DebtLinkStore links, SpinwheelDebtService debts, CancellationToken ct) =>
                await DebtEndpointSupport.Run(async () =>
                {
                    var userId = await DebtEndpointSupport.LinkedUserAsync(caller, links);
                    var snapshot = await debts.ReadSnapshotAsync(userId, ct);
                    return Results.Ok(new DebtListResponse { Debts = snapshot.Debts.Select(d => d.Dto).ToList() });
                }))
            .Produces<DebtListResponse>()
            .WithTags(DebtEndpointSupport.Tag);
    }
}

/// <summary>Saves the account details of one debt.</summary>
public class SaveDebtDetailsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/debts/{debtId}/details",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string debtId, DebtDetails request, ClaimsPrincipal caller, DebtLinkStore links, SpinwheelDebtService debts, CancellationToken ct) =>
                await DebtEndpointSupport.Run(async () =>
                {
                    var userId = await DebtEndpointSupport.LinkedUserAsync(caller, links);
                    var invalid = SpinwheelDebtService.ValidateDetails(request);
                    if (invalid is not null) return DebtEndpointSupport.Fail(400, invalid);
                    var snapshot = await debts.ReadSnapshotAsync(userId, ct);
                    await debts.SaveDetailsAsync(snapshot, debtId, request);
                    return Results.Ok(new PayableDebtResult { DebtId = debtId, Saved = true });
                }))
            .Produces<PayableDebtResult>()
            .WithTags(DebtEndpointSupport.Tag);
    }
}

/// <summary>Saves the details of several debts, then reports which can now be paid.</summary>
public class MakeDebtsPayableEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/debts/payable",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PayableRequest request, ClaimsPrincipal caller, DebtLinkStore links, SpinwheelDebtService debts, CancellationToken ct) =>
                await DebtEndpointSupport.Run(async () =>
                {
                    var userId = await DebtEndpointSupport.LinkedUserAsync(caller, links);
                    var sent = request?.Debts;
                    if (sent is null || sent.Count == 0 || sent.Any(d => string.IsNullOrWhiteSpace(d?.DebtId)))
                        return DebtEndpointSupport.Fail(400, "Send a list of debts, each with a debtId.");
                    if (sent.Count > SpinwheelDebtService.MaxPayable)
                        return DebtEndpointSupport.Fail(400, $"Send at most {SpinwheelDebtService.MaxPayable} debts at a time.");

                    var snapshot = await debts.ReadSnapshotAsync(userId, ct);
                    var results = new List<PayableDebtResult>();
                    foreach (var d in sent)
                    {
                        var r = new PayableDebtResult { DebtId = d.DebtId! };
                        try
                        {
                            await debts.SaveDetailsAsync(snapshot, d.DebtId!, d);
                            r.Saved = true;
                        }
                        catch (DebtException ex)
                        {
                            r.Reason = ex.Message;
                        }
                        results.Add(r);
                    }

                    // Which debts can be paid now: ask Spinwheel once more, after the saves.
                    var fresh = await debts.ReadSnapshotAsync(userId, ct);
                    foreach (var r in results)
                    {
                        r.CanBePaid = fresh.Debts.FirstOrDefault(x => x.Dto.DebtId == r.DebtId)?.Dto.CanBePaid ?? false;
                    }
                    return Results.Ok(new PayableResponse { Debts = results });
                }))
            .Produces<PayableResponse>()
            .WithTags(DebtEndpointSupport.Tag);
    }
}

/// <summary>Asks Spinwheel for fresh balances, waits for them, and answers with the debts.</summary>
public class RefreshDebtsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/debts/refresh",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal caller, DebtLinkStore links, SpinwheelDebtService debts, CancellationToken ct) =>
                await DebtEndpointSupport.Run(async () =>
                {
                    var userId = await DebtEndpointSupport.LinkedUserAsync(caller, links);
                    var snapshot = await debts.RefreshAsync(userId, ct);
                    return Results.Ok(new DebtListResponse { Debts = snapshot.Debts.Select(d => d.Dto).ToList() });
                }))
            .Produces<DebtListResponse>()
            .WithTags(DebtEndpointSupport.Tag);
    }
}
