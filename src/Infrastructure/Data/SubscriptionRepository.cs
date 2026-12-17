using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Data;

public sealed class SubscriptionRepository : ISubscriptionRepository
{
    private readonly CatalogContext _context;

    public SubscriptionRepository(CatalogContext context)
    {
        _context = context;
    }

    public async Task UpsertAsync(SubscriptionRecord record, CancellationToken cancellationToken = default)
    {
        var existing = await _context.SubscriptionRecords
            .FirstOrDefaultAsync(item => item.MaxioSubscriptionId == record.MaxioSubscriptionId, cancellationToken);

        if (existing is null)
        {
            _context.SubscriptionRecords.Add(record);
        }
        else
        {
            existing.UpdateFrom(new SubscriptionDetails
            {
                Id = record.MaxioSubscriptionId,
                CustomerId = record.MaxioCustomerId,
                ProductHandle = record.ProductHandle,
                ProductName = record.ProductName,
                State = record.State,
                PriceInCents = record.PriceInCents,
                Currency = record.Currency,
                NextAssessmentAt = record.NextAssessmentAt,
                CurrentPeriodEndsAt = record.CurrentPeriodEndsAt,
                Reference = record.Reference
            });
        }

        await _context.SaveChangesAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<SubscriptionRecord>> ListForUserAsync(
        string userIdentity,
        CancellationToken cancellationToken = default)
    {
        return await _context.SubscriptionRecords
            .Where(item => item.UserIdentity == userIdentity)
            .OrderByDescending(item => item.CreatedAt)
            .ToListAsync(cancellationToken);
    }
}
