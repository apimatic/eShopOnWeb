using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Subscriptions;

public class SubscriberTests
{
    [Fact]
    public void ReferenceIgnoresTheCasingTypedAtSignIn()
    {
        var typed = Subscriber.FromAccount("Shopper@Example.com", null);
        var stored = Subscriber.FromAccount("shopper@example.com", null);

        Assert.Equal(stored.CustomerReference, typed.CustomerReference);
    }

    [Fact]
    public void DerivesTheNameBillingRequires()
    {
        var subscriber = Subscriber.FromAccount("jane.doe", "jane@example.com");

        Assert.Equal("jane@example.com", subscriber.Email);
        Assert.Equal("jane", subscriber.FirstName);
        Assert.False(string.IsNullOrEmpty(subscriber.LastName));
    }

    [Fact]
    public void KeepsReferencesWithinTheBillingLimit()
    {
        var first = Subscriber.FromAccount(new string('a', 300), null);
        var second = Subscriber.FromAccount(new string('a', 301), null);

        Assert.True(first.CustomerReference.Length <= Subscriber.MaxReferenceLength);
        Assert.NotEqual(first.CustomerReference, second.CustomerReference);
    }
}
