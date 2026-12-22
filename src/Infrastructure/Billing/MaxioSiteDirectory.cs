using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Reads and caches site-level billing settings that affect how subscriptions must
/// be created. The payment collection method differs by site architecture:
/// Relationship Invoicing sites bill by "remittance", legacy Statements sites by
/// "invoice"; either way a subscription can be created without capturing a card
/// at signup (no card capture / 3-D Secure flow required).
/// </summary>
public class MaxioSiteDirectory
{
    private readonly MaxioApiClient _apiClient;
    private readonly ILogger<MaxioSiteDirectory> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _paymentCollectionMethod;

    public MaxioSiteDirectory(MaxioApiClient apiClient, ILogger<MaxioSiteDirectory> logger)
    {
        _apiClient = apiClient;
        _logger = logger;
    }

    /// <summary>
    /// The payment collection method to pass when creating subscriptions that do not
    /// capture a payment method at signup. Fetched once and cached per application.
    /// </summary>
    public async Task<string> GetSubscriptionPaymentCollectionMethodAsync(CancellationToken cancellationToken = default)
    {
        if (_paymentCollectionMethod is not null)
        {
            return _paymentCollectionMethod;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_paymentCollectionMethod is not null)
            {
                return _paymentCollectionMethod;
            }

            var response = await _apiClient.GetAsync<MaxioSiteResponse>("site.json", cancellationToken);
            var site = response?.Site
                ?? throw new InvalidOperationException("The billing system did not return site information.");

            _paymentCollectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";

            _logger.LogInformation(
                "Maxio site uses {Architecture}; subscriptions will be created with payment collection method '{PaymentCollectionMethod}'.",
                site.RelationshipInvoicingEnabled ? "Relationship Invoicing" : "Statements",
                _paymentCollectionMethod);

            return _paymentCollectionMethod;
        }
        finally
        {
            _gate.Release();
        }
    }
}