using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// Settles billing writes whose result was lost, by asking the provider. It never creates anything.
/// </summary>
public class BillingClaimSweeper
{
    private const int BatchSize = 50;

    private readonly IBillingClaimStore _claims;
    private readonly IBillingGateway _gateway;
    private readonly TimeProvider _clock;
    private readonly BillingTimings _timings;
    private readonly IAppLogger<BillingClaimSweeper> _logger;

    public BillingClaimSweeper(IBillingClaimStore claims, IBillingGateway gateway, TimeProvider clock,
        BillingTimings timings, IAppLogger<BillingClaimSweeper> logger)
    {
        _claims = claims;
        _gateway = gateway;
        _clock = clock;
        _timings = timings;
        _logger = logger;
    }

    public async Task SweepAsync(CancellationToken cancellationToken)
    {
        // Only expired claims are listed, so a lookup that finds nothing means the write never landed.
        var claims = await _claims.ListUnsettledAsync(_gateway.Scope, _clock.GetUtcNow(), BatchSize, cancellationToken);
        foreach (var claim in claims)
        {
            try
            {
                await SettleAsync(claim, cancellationToken);
            }
            catch (BillingException ex)
            {
                _logger.LogWarning("Billing claim {ClaimId} could not be settled yet: {Reason}", claim.Id, ex.Message);
            }
        }
    }

    private async Task SettleAsync(BillingClaim claim, CancellationToken cancellationToken)
    {
        var providerId = claim.Kind == BillingClaimKind.Customer
            ? (await _gateway.FindCustomerAsync(claim.Reference, cancellationToken))?.Id
            : (await _gateway.FindSubscriptionAsync(claim.Reference, claim.CustomerReference, cancellationToken))?.Id;

        if (providerId is int id)
        {
            await _claims.TryUpdateAsync(claim, c => c.Complete(id, _clock.GetUtcNow(), _timings.ClaimLease), cancellationToken);
            _logger.LogInformation("Billing claim {ClaimId} settled: the provider has record {ProviderId}", claim.Id, id);
        }
        else
        {
            await _claims.TryReleaseAsync(claim, cancellationToken);
            _logger.LogWarning("Billing claim {ClaimId} settled: the write never reached the provider", claim.Id);
        }
    }
}
