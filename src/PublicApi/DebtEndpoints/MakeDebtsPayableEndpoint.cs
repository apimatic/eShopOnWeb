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
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>One debt's account details, as entered by the shopper.</summary>
public class PayableDebtRequest : DebtDetailsRequest
{
    public string? DebtId { get; set; }
}

public class MakeDebtsPayableBody
{
    public List<PayableDebtRequest?>? Debts { get; set; }
}

public class MakeDebtsPayableRequest : DebtRequestBase
{
    public MakeDebtsPayableRequest(string buyerId, IReadOnlyList<PayableDebtRequest> debts, CancellationToken cancellationToken)
        : base(buyerId, cancellationToken)
    {
        Debts = debts;
    }

    public IReadOnlyList<PayableDebtRequest> Debts { get; }
}

public class MakeDebtsPayableResponse : BaseResponse
{
    public MakeDebtsPayableResponse(Guid correlationId) : base(correlationId) { }

    public List<PayableDebtResult> Debts { get; set; } = new();
}

/// <summary>
/// Saves the details entered for each debt, then reports which debts Spinwheel can now pay.
/// Accepts <c>{"debts":[...]}</c> or a bare JSON array of debts.
/// </summary>
public class MakeDebtsPayableEndpoint : IEndpoint<IResult, MakeDebtsPayableRequest, DebtService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/debts/payable",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpRequest httpRequest, ClaimsPrincipal user, DebtService debtService, CancellationToken cancellationToken) =>
            {
                var buyerId = DebtEndpointSupport.BuyerId(user);
                if (buyerId is null)
                {
                    return DebtEndpointSupport.Unauthorized();
                }

                return await DebtEndpointSupport.RunAsync(async () =>
                {
                    var debts = await ReadDebtsAsync(httpRequest, cancellationToken);
                    return await HandleAsync(new MakeDebtsPayableRequest(buyerId, debts, cancellationToken), debtService);
                });
            })
            .Accepts<MakeDebtsPayableBody>("application/json")
            .Produces<MakeDebtsPayableResponse>()
            .Produces<DebtErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<DebtErrorResponse>(StatusCodes.Status409Conflict)
            .WithTags(DebtEndpointSupport.Tag);
    }

    public async Task<IResult> HandleAsync(MakeDebtsPayableRequest request, DebtService debtService)
    {
        var results = await debtService.MakePayableAsync(request.BuyerId, request.Debts, request.CancellationToken);
        return Results.Ok(new MakeDebtsPayableResponse(request.CorrelationId()) { Debts = results });
    }

    private static async Task<IReadOnlyList<PayableDebtRequest>> ReadDebtsAsync(HttpRequest httpRequest, CancellationToken cancellationToken)
    {
        using var document = await DebtEndpointSupport.ReadJsonAsync(httpRequest, cancellationToken);
        var root = document.RootElement;

        List<PayableDebtRequest?>? debts = root.ValueKind switch
        {
            JsonValueKind.Array => DebtEndpointSupport.Deserialize<List<PayableDebtRequest?>>(root),
            JsonValueKind.Object => DebtEndpointSupport.Deserialize<MakeDebtsPayableBody>(root).Debts,
            _ => throw new DebtEndpointSupport.BodyException("The request body must be an object with a debts list.")
        };

        if (debts is null)
        {
            throw new DebtEndpointSupport.BodyException("debts is required: a list of debts, each with its debtId and account details.");
        }

        // A null entry is reported back against an empty debtId rather than failing the whole request.
        return debts.Select(d => d ?? new PayableDebtRequest()).ToList();
    }
}
