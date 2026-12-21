using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Spinwheel;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>Saves the account details of one of the shopper's debts (feature 2).</summary>
public class SaveDebtDetailsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/debts/{debtId}/details",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (string debtId, SaveDebtDetailsRequest request, ClaimsPrincipal user,
                   ISpinwheelDebtService service, CancellationToken ct) =>
            {
                var callerId = DebtEndpointHelpers.GetCallerId(user);
                if (string.IsNullOrWhiteSpace(callerId))
                {
                    return Results.Json(new DebtErrorResponse { Reason = "The caller could not be identified." },
                        statusCode: StatusCodes.Status401Unauthorized);
                }

                var details = new DebtDetailsInput
                {
                    AccountNumber = request?.AccountNumber,
                    BillingAddress = request?.BillingAddress.ToInput(),
                    CardExpiry = request?.CardExpiry,
                };

                try
                {
                    await service.SaveDetailsAsync(callerId, debtId, details, ct);
                    return Results.Ok(new SaveDebtDetailsResponse { DebtId = debtId, Saved = true });
                }
                catch (SpinwheelException ex)
                {
                    return ex.ToResult();
                }
            })
            .Produces<SaveDebtDetailsResponse>()
            .WithTags("DebtEndpoints");
    }
}
