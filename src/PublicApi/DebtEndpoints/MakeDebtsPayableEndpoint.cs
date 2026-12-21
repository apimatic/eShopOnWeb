using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

public class MakeDebtsPayableRequest : BaseRequest
{
    /// <summary>The debts to save details for, each with its debtId and any of accountNumber, billingAddress, cardExpiry.</summary>
    public List<PayableDebtItem>? Debts { get; set; }

    [JsonIgnore] public string BuyerId { get; set; } = string.Empty;
    [JsonIgnore] public CancellationToken CancellationToken { get; set; }
}

public class MakeDebtsPayableResponse : BaseResponse
{
    public MakeDebtsPayableResponse(Guid correlationId) : base(correlationId) { }
    public MakeDebtsPayableResponse() { }

    public List<PayableDebtResult> Debts { get; set; } = new();
}

/// <summary>
/// Saves the details of several debts, then asks Spinwheel which of them can now be paid.
/// One debt's rejected details do not stop the others.
/// </summary>
public class MakeDebtsPayableEndpoint : IEndpoint<IResult, MakeDebtsPayableRequest, DebtService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/debts/payable",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (MakeDebtsPayableRequest request, ClaimsPrincipal user, DebtService debtService, CancellationToken cancellationToken) =>
                await DebtEndpointSupport.RunAsync(user, async buyerId =>
                {
                    request.BuyerId = buyerId;
                    request.CancellationToken = cancellationToken;
                    return await HandleAsync(request, debtService);
                }))
            .Produces<MakeDebtsPayableResponse>()
            .Produces<DebtErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<DebtErrorResponse>(StatusCodes.Status409Conflict)
            .WithTags(DebtEndpointSupport.Tag);
    }

    public async Task<IResult> HandleAsync(MakeDebtsPayableRequest request, DebtService debtService)
    {
        var results = await debtService.MakePayableAsync(request.BuyerId, request.Debts, request.CancellationToken);
        var response = new MakeDebtsPayableResponse(request.CorrelationId());
        response.Debts.AddRange(results);
        return Results.Ok(response);
    }
}
