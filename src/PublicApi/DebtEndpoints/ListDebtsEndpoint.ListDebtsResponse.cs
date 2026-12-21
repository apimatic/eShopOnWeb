using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using Microsoft.eShopWeb.PublicApi.Debts;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

public class ListDebtsRequest : BaseRequest
{
    public ListDebtsRequest(ClaimsPrincipal user, CancellationToken aborted)
    {
        User = user;
        Aborted = aborted;
    }

    public ClaimsPrincipal User { get; }
    public CancellationToken Aborted { get; }
}

/// <summary>The shopper's debts (features 1 and 4).</summary>
public class ListDebtsResponse : BaseResponse
{
    public ListDebtsResponse(Guid correlationId) : base(correlationId)
    {
    }

    public ListDebtsResponse()
    {
    }

    public List<DebtDto> Debts { get; set; } = new();

    /// <summary>True when Spinwheel said the profile is only partial (for example a frozen credit file).</summary>
    public bool Partial { get; set; }

    /// <summary>Spinwheel's explanation when <see cref="Partial"/> is true.</summary>
    public string? PartialReason { get; set; }

    internal static ListDebtsResponse From(Guid correlationId, DebtList list) => new(correlationId)
    {
        Debts = list.Debts.ToList(),
        Partial = list.Partial,
        PartialReason = list.PartialReason,
    };
}
