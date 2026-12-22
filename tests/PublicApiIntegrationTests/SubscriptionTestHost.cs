using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.PublicApi.MaxioBilling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace PublicApiIntegrationTests;

/// <summary>
/// In-memory stand-in for <see cref="ISubscriptionBillingService"/> so the subscription
/// endpoints can be integration-tested (routing, JWT authorization, request binding,
/// response shaping and error mapping) without touching the Maxio sandbox.
/// </summary>
internal sealed class FakeSubscriptionBillingService : ISubscriptionBillingService
{
    public List<SubscriptionPlan> Plans { get; } = new()
    {
        new SubscriptionPlan
        {
            Id = 7126957,
            Name = "Pro Plan",
            Handle = "eshop-pro",
            Description = "Pro Plan",
            PriceInCents = 29900,
            Interval = 1,
            IntervalUnit = "month",
            RequireCreditCard = false,
            Taxable = false
        },
        new SubscriptionPlan
        {
            Id = 7126958,
            Name = "Basic Plan",
            Handle = "basic-plan",
            PriceInCents = 2900,
            Interval = 1,
            IntervalUnit = "month"
        }
    };

    public List<SubscriptionInfo> Subscriptions { get; } = new();

    public List<string> SubscribeCalls { get; } = new();

    public List<string> GetSubscriptionsCalls { get; } = new();

    public Exception? PlansException { get; set; }

    public Exception? SubscribeException { get; set; }

    public Exception? GetSubscriptionsException { get; set; }

    public void Reset()
    {
        Subscriptions.Clear();
        SubscribeCalls.Clear();
        GetSubscriptionsCalls.Clear();
        PlansException = null;
        SubscribeException = null;
        GetSubscriptionsException = null;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        if (PlansException is not null)
        {
            throw PlansException;
        }

        return Task.FromResult<IReadOnlyList<SubscriptionPlan>>(Plans);
    }

    public Task<IReadOnlyList<SubscriptionInfo>> GetSubscriptionsAsync(string userReference, CancellationToken cancellationToken = default)
    {
        GetSubscriptionsCalls.Add(userReference);
        if (GetSubscriptionsException is not null)
        {
            throw GetSubscriptionsException;
        }

        return Task.FromResult<IReadOnlyList<SubscriptionInfo>>(Subscriptions);
    }

    public Task<SubscriptionResult> SubscribeAsync(string userReference, string productHandle, CancellationToken cancellationToken = default)
    {
        SubscribeCalls.Add($"{userReference}|{productHandle}");
        if (SubscribeException is not null)
        {
            throw SubscribeException;
        }

        var subscription = new SubscriptionInfo
        {
            Id = 95842969,
            State = "active",
            PlanName = "Pro Plan",
            PlanHandle = productHandle,
            PriceInCents = 29900,
            Interval = 1,
            IntervalUnit = "month",
            NextBillingDate = new DateTimeOffset(2027, 1, 22, 0, 0, 0, TimeSpan.Zero),
            CreatedAt = new DateTimeOffset(2026, 12, 22, 0, 0, 0, TimeSpan.Zero),
            ActivatedAt = new DateTimeOffset(2026, 12, 22, 0, 0, 1, TimeSpan.Zero),
            Currency = "USD"
        };

        var subscriber = new Subscriber
        {
            Reference = userReference,
            Email = userReference,
            FirstName = "demouser",
            LastName = "demouser"
        };

        return Task.FromResult(new SubscriptionResult(subscription, subscriber, customerId: 100430126, isNewSubscription: true));
    }
}

/// <summary>
/// Creates a <see cref="WebApplicationFactory{TEntryPoint}"/> for the PublicApi with the
/// subscription billing service replaced by a fake.
/// </summary>
internal static class SubscriptionTestHost
{
    public static WebApplicationFactory<Program> CreateFactory(FakeSubscriptionBillingService fake) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ISubscriptionBillingService>();
                services.AddSingleton<ISubscriptionBillingService>(fake);
            });
        });

    /// <summary>
    /// Creates a test client that talks https to the TestServer directly. The app's
    /// UseHttpsRedirection() answers plain-http requests with a 307 redirect, and
    /// HttpClient strips the Authorization header on that cross-origin redirect — which
    /// would leave every [Authorize] endpoint seeing an anonymous request.
    /// </summary>
    public static HttpClient CreateClient(WebApplicationFactory<Program> factory, string? bearerToken = null)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });

        if (bearerToken is not null)
        {
            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", bearerToken);
        }

        return client;
    }
}