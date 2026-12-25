using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;
using Microsoft.Extensions.Options;

namespace PublicApiIntegrationTests.Subscriptions;

internal enum CreateResponseLoss { None, Accepted, NotDiscoverable }

// Deliberately does not deduplicate creates: duplicate calls must be prevented by the API.
internal sealed class FakeMaxioClient : IMaxioClient
{
    private readonly object _gate = new();
    private readonly List<MaxioCustomer> _customers = new();
    private readonly List<MaxioSubscription> _subscriptions = new();
    private readonly TaskCompletionSource<bool> _customerCreateEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> _releaseCustomerCreate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _nextCustomerId;
    private int _nextSubscriptionId;
    private int _subscriptionCreateAttempts;

    public static readonly MaxioProduct Basic = new()
    {
        Id = 1, Handle = "basic-test-plan", Name = "Basic Test Plan",
        PriceInCents = 1200, Interval = 1, IntervalUnit = "month", RequireCreditCard = false
    };

    public static readonly MaxioProduct Premium = new()
    {
        Id = 2, Handle = "premium-test-plan", Name = "Premium Test Plan",
        PriceInCents = 2400, Interval = 1, IntervalUnit = "month", RequireCreditCard = false
    };

    public bool PauseCustomerCreation { get; set; }
    public CreateResponseLoss SubscriptionResponseLoss { get; set; }
    public int SubscriptionCreateAttempts { get { lock (_gate) return _subscriptionCreateAttempts; } }
    public Task CustomerCreateEntered => _customerCreateEntered.Task;
    public void ReleaseCustomerCreation() => _releaseCustomerCreate.TrySetResult(true);

    public IReadOnlyList<MaxioCustomer> Customers
    {
        get { lock (_gate) return _customers.ToArray(); }
    }

    public IReadOnlyList<MaxioSubscription> Subscriptions
    {
        get { lock (_gate) return _subscriptions.ToArray(); }
    }

    public Task<IReadOnlyList<MaxioProduct>> GetProductsAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<MaxioProduct>>(new[] { Basic, Premium });

    public Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        lock (_gate) return Task.FromResult(_customers.FirstOrDefault(c => c.Reference == reference));
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(string firstName, string lastName, string email, string reference, CancellationToken ct)
    {
        if (PauseCustomerCreation)
        {
            _customerCreateEntered.TrySetResult(true);
            await _releaseCustomerCreate.Task.WaitAsync(ct);
        }

        lock (_gate)
        {
            var customer = new MaxioCustomer { Id = ++_nextCustomerId, Reference = reference };
            _customers.Add(customer);
            return customer;
        }
    }

    public Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken ct)
    {
        lock (_gate) return Task.FromResult(_subscriptions.FirstOrDefault(s => s.Reference == reference));
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(int customerId, string productHandle, string reference, CancellationToken ct)
    {
        MaxioSubscription subscription;
        var responseLoss = SubscriptionResponseLoss;
        lock (_gate)
        {
            _subscriptionCreateAttempts++;
            var customer = _customers.Single(c => c.Id == customerId);
            var product = new[] { Basic, Premium }.Single(p => p.Handle == productHandle);
            subscription = new MaxioSubscription
            {
                Id = ++_nextSubscriptionId,
                Reference = reference,
                State = "active",
                Customer = customer,
                Product = new MaxioSubscriptionProduct { Id = product.Id, Name = product.Name, Handle = product.Handle },
                ProductPriceInCents = product.PriceInCents,
                CurrentPeriodEndsAt = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero)
            };
            if (responseLoss != CreateResponseLoss.NotDiscoverable) _subscriptions.Add(subscription);
        }
        if (responseLoss != CreateResponseLoss.None)
        {
            // The real client wraps a lost HTTP response in MaxioException, whose constructor
            // is internal. Use a local throwing handler to reproduce that public contract.
            using var http = new HttpClient(new LostResponseHandler());
            var client = new MaxioClient(http, Options.Create(new MaxioOptions
            {
                ApiKey = "not-a-real-key", BaseUrl = "https://maxio.invalid/", ProductFamilyHandle = "test-family"
            }));
            return await client.CreateSubscriptionAsync(customerId, productHandle, reference, ct);
        }
        return subscription;
    }

    private sealed class LostResponseHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post) throw new HttpRequestException("Simulated lost response");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"site\":{\"relationship_invoicing_enabled\":true}}", Encoding.UTF8, "application/json")
            });
        }
    }

    public Task<IReadOnlyList<MaxioSubscription>> GetSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyList<MaxioSubscription>>(_subscriptions.Where(s => s.Customer?.Id == customerId).ToArray());
    }
}
