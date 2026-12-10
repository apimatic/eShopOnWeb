using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.PublicApi.OrderEndpoints;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodEndpoints;

/// <summary>Card to save (vaulted at PayPal). Never logged or stored by this app.</summary>
public class CreatePaymentMethodRequest : BaseRequest
{
    public string? Number { get; set; }
    /// <summary>YYYY-MM</summary>
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public string? Name { get; set; }
    public BillingAddressDto? BillingAddress { get; set; }

    public override string ToString() => "CreatePaymentMethodRequest(redacted)";

    public CardInputDto ToCardInput() => new()
    {
        Number = Number,
        Expiry = Expiry,
        SecurityCode = SecurityCode,
        Name = Name,
        BillingAddress = BillingAddress,
    };
}

public class CreatePaymentMethodResponse : BaseResponse
{
    public CreatePaymentMethodResponse(Guid correlationId) : base(correlationId) { }

    public CreatePaymentMethodResponse() { }

    public int PaymentMethodId { get; set; }
    public PaymentMethodDto PaymentMethod { get; set; } = new();
}

/// <summary>
/// Saves a card for the signed-in shopper so later orders can be paid with it.
/// </summary>
public class CreatePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreatePaymentMethodRequest request, ClaimsPrincipal user, SavedCardService service, CancellationToken ct) =>
            {
                return await HandleAsync(request, CallerIdentity.BuyerId(user), service, ct);
            })
            .Produces<CreatePaymentMethodResponse>(StatusCodes.Status201Created)
            .WithTags("PaymentMethodEndpoints");
    }

    public async Task<IResult> HandleAsync(CreatePaymentMethodRequest request, string buyerId, SavedCardService service, CancellationToken ct)
    {
        var method = await service.SaveCardAsync(buyerId, request.ToCardInput().ToCardDetails(), ct);
        var response = new CreatePaymentMethodResponse(request.CorrelationId())
        {
            PaymentMethodId = method.Id,
            PaymentMethod = PaymentMethodDto.From(method),
        };
        return Results.Created($"api/payment-methods/{method.Id}", response);
    }
}
