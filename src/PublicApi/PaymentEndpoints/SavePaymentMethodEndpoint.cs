using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class SavePaymentMethodEndpoint : IEndpoint<IResult, SavePaymentMethodRequest, PaymentMethodService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SavePaymentMethodRequest request, ClaimsPrincipal user, PaymentMethodService service) =>
            {
                request.BuyerId = user.GetCallerId();
                return await HandleAsync(request, service);
            })
            .Produces<SavePaymentMethodResponse>(201)
            .WithTags("PaymentMethods");
    }

    public async Task<IResult> HandleAsync(SavePaymentMethodRequest request, PaymentMethodService service)
    {
        var input = request.ResolveCardSource().ToInput();
        var saved = await service.SavePaymentMethodAsync(request.BuyerId!, input);
        var dto = PaymentDtoMapper.ToDto(saved);
        var response = new SavePaymentMethodResponse
        {
            PaymentMethodId = dto.PaymentMethodId,
            Brand = dto.Brand,
            Last4 = dto.Last4,
            Expiry = dto.Expiry,
            CardType = dto.CardType,
            Alias = dto.Alias,
            Description = dto.Description,
            CreatedAt = dto.CreatedAt,
            PaymentMethod = dto
        };
        return Results.Created($"api/payment-methods/{dto.PaymentMethodId}", response);
    }
}
