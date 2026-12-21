using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Debts;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>
/// Saves the account number, billing address or card expiry of one of the shopper's debts, and answers the debt.
/// </summary>
public class UpdateDebtDetailsEndpoint : IEndpoint<IResult, UpdateDebtDetailsRequest, DebtManager>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/debts/{debtId}/details",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string debtId, DebtDetailsInput details, ClaimsPrincipal user, DebtManager debts, CancellationToken ct) =>
            {
                return await HandleAsync(new UpdateDebtDetailsRequest(debtId, details, user, ct), debts);
            })
            .Produces<UpdateDebtDetailsResponse>()
            .Produces<DebtErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<DebtErrorResponse>(StatusCodes.Status404NotFound)
            .Produces<DebtErrorResponse>(StatusCodes.Status409Conflict)
            .WithTags(DebtEndpointSupport.Tag);
    }

    public Task<IResult> HandleAsync(UpdateDebtDetailsRequest request, DebtManager debts) =>
        DebtEndpointSupport.Run(request.User, async shopper =>
        {
            var debt = await debts.SaveDetailsAsync(shopper, request.DebtId, request.Details, request.Aborted);
            return Results.Ok(new UpdateDebtDetailsResponse(request.CorrelationId()) { Debt = debt });
        });
}

public class UpdateDebtDetailsRequest : BaseRequest
{
    public UpdateDebtDetailsRequest(string debtId, DebtDetailsInput details, ClaimsPrincipal user, CancellationToken aborted)
    {
        DebtId = debtId;
        Details = details;
        User = user;
        Aborted = aborted;
    }

    public string DebtId { get; }
    public DebtDetailsInput Details { get; }
    public ClaimsPrincipal User { get; }
    public CancellationToken Aborted { get; }
}

public class UpdateDebtDetailsResponse : BaseResponse
{
    public UpdateDebtDetailsResponse(Guid correlationId) : base(correlationId)
    {
    }

    public UpdateDebtDetailsResponse()
    {
    }

    /// <summary>The debt after the details were saved, as in the debts list.</summary>
    public DebtDto Debt { get; set; } = new();
}
