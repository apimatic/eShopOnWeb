using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

public class UpdateDebtDetailsRequest : BaseRequest
{
    public UpdateDebtDetailsRequest(string buyerId, string debtId, DebtDetailsDto? details, CancellationToken cancellationToken)
    {
        BuyerId = buyerId;
        DebtId = debtId;
        Details = details;
        CancellationToken = cancellationToken;
    }

    public string BuyerId { get; }
    public string DebtId { get; }
    public DebtDetailsDto? Details { get; }
    public CancellationToken CancellationToken { get; }
}

public class UpdateDebtDetailsResponse : BaseResponse
{
    public UpdateDebtDetailsResponse(Guid correlationId) : base(correlationId) { }
    public UpdateDebtDetailsResponse() { }

    public DebtDto Debt { get; set; } = new();
}

/// <summary>
/// Saves the account number, billing address and/or card expiry of one of the shopper's debts at Spinwheel.
/// </summary>
public class UpdateDebtDetailsEndpoint : IEndpoint<IResult, UpdateDebtDetailsRequest, DebtService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/debts/{debtId}/details",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string debtId, DebtDetailsDto? details, ClaimsPrincipal user, DebtService debtService, CancellationToken cancellationToken) =>
                await DebtEndpointSupport.RunAsync(user, buyerId =>
                    HandleAsync(new UpdateDebtDetailsRequest(buyerId, debtId, details, cancellationToken), debtService)))
            .Produces<UpdateDebtDetailsResponse>()
            .Produces<DebtErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<DebtErrorResponse>(StatusCodes.Status404NotFound)
            .Produces<DebtErrorResponse>(StatusCodes.Status409Conflict)
            .WithTags(DebtEndpointSupport.Tag);
    }

    public async Task<IResult> HandleAsync(UpdateDebtDetailsRequest request, DebtService debtService)
    {
        var debt = await debtService.SaveDetailsAsync(request.BuyerId, request.DebtId, request.Details, request.CancellationToken);
        return Results.Ok(new UpdateDebtDetailsResponse(request.CorrelationId()) { Debt = debt });
    }
}
