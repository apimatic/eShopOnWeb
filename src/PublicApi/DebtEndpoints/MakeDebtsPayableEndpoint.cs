using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Debts;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>
/// Saves the details the shopper entered for each debt, then reports which debts Spinwheel can now pay.
/// One debt's rejected details never stop the others.
/// </summary>
public class MakeDebtsPayableEndpoint : IEndpoint<IResult, MakeDebtsPayableRequest, DebtManager>
{
    public const int MaxDebts = 50;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/debts/payable",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            ([FromBody] JsonElement body, ClaimsPrincipal user, DebtManager debts, CancellationToken ct) =>
            {
                var (entries, error) = Parse(body);
                if (entries is null) return DebtEndpointSupport.Error(StatusCodes.Status400BadRequest, error!);
                return await HandleAsync(new MakeDebtsPayableRequest(entries, user, ct), debts);
            })
            .Accepts<MakeDebtsPayableBody>("application/json")
            .Produces<MakeDebtsPayableResponse>()
            .Produces<DebtErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<DebtErrorResponse>(StatusCodes.Status409Conflict)
            .WithTags(DebtEndpointSupport.Tag);
    }

    public Task<IResult> HandleAsync(MakeDebtsPayableRequest request, DebtManager debts) =>
        DebtEndpointSupport.Run(request.User, async shopper =>
        {
            var results = await debts.MakePayableAsync(shopper, request.Entries, request.Aborted);
            return Results.Ok(new MakeDebtsPayableResponse(request.CorrelationId())
            {
                Debts = results.Select(r => new PayableDebtDto
                {
                    DebtId = r.DebtId,
                    Saved = r.Saved,
                    Reason = r.Reason,
                    CanBePaid = r.CanBePaid,
                }).ToList(),
            });
        });

    /// <summary>Accepts either <c>{ "debts": [ ... ] }</c> or a bare JSON array of debts.</summary>
    public static (List<PayableEntry>? Entries, string? Error) Parse(JsonElement body)
    {
        JsonElement list;
        if (body.ValueKind == JsonValueKind.Array)
        {
            list = body;
        }
        else if (body.ValueKind == JsonValueKind.Object
                 && body.EnumerateObject().FirstOrDefault(p => p.Name.Equals("debts", StringComparison.OrdinalIgnoreCase)) is { Value.ValueKind: JsonValueKind.Array } prop)
        {
            list = prop.Value;
        }
        else
        {
            return (null, "Send a list of debts: { \"debts\": [ { \"debtId\": \"...\", ... } ] }.");
        }

        var entries = new List<PayableEntry>();
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                return (null, "Each debt must be an object with a debtId.");

            PayableDebtInput? input;
            try
            {
                input = item.Deserialize<PayableDebtInput>(Json);
            }
            catch (JsonException)
            {
                return (null, "A debt in the list is not in the expected shape.");
            }

            if (string.IsNullOrWhiteSpace(input?.DebtId))
                return (null, "Each debt must have a debtId.");

            entries.Add(new PayableEntry(input.DebtId.Trim(), input));
        }

        if (entries.Count == 0) return (null, "Send at least one debt.");
        if (entries.Count > MaxDebts) return (null, $"Send at most {MaxDebts} debts at a time.");
        return (entries, null);
    }
}

public class MakeDebtsPayableRequest : BaseRequest
{
    public MakeDebtsPayableRequest(IReadOnlyList<PayableEntry> entries, ClaimsPrincipal user, CancellationToken aborted)
    {
        Entries = entries;
        User = user;
        Aborted = aborted;
    }

    public IReadOnlyList<PayableEntry> Entries { get; }
    public ClaimsPrincipal User { get; }
    public CancellationToken Aborted { get; }
}

/// <summary>One debt's details, as sent to <c>POST /api/debts/payable</c>.</summary>
public class PayableDebtInput : DebtDetailsInput
{
    public string? DebtId { get; set; }
}

/// <summary>The documented request body (a bare array of <see cref="PayableDebtInput"/> is accepted too).</summary>
public class MakeDebtsPayableBody
{
    public List<PayableDebtInput> Debts { get; set; } = new();
}

public class PayableDebtDto
{
    public string DebtId { get; set; } = string.Empty;
    public bool Saved { get; set; }
    public string? Reason { get; set; }
    public bool CanBePaid { get; set; }
}

public class MakeDebtsPayableResponse : BaseResponse
{
    public MakeDebtsPayableResponse(Guid correlationId) : base(correlationId)
    {
    }

    public MakeDebtsPayableResponse()
    {
    }

    /// <summary>Every debt sent, in the order sent.</summary>
    public List<PayableDebtDto> Debts { get; set; } = new();
}
