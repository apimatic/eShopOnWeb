using System.Security.Claims;
using System.Threading;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>What a debt endpoint receives: the caller (from the JWT), the cancellation token and the request body, if any.</summary>
public record DebtCall<TBody>(TBody Body, ClaimsPrincipal User, CancellationToken Ct);

public record DebtCall(ClaimsPrincipal User, CancellationToken Ct);
