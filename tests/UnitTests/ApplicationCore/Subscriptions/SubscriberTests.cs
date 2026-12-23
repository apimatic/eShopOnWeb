using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Subscriptions;

public class SubscriberTests
{
    [Theory]
    [InlineData("demouser@microsoft.com")]
    [InlineData("DemoUser@Microsoft.com")]
    [InlineData("  DEMOUSER@MICROSOFT.COM ")]
    public void BuyerIdIsTheSameHoweverTheUserNameIsCased(string userName)
    {
        Assert.Equal("demouser@microsoft.com", Subscriber.ForUser(userName, "demouser@microsoft.com").BuyerId);
    }

    [Theory]
    [InlineData("demouser@microsoft.com", "Demouser", "Shopper")]
    [InlineData("jane.doe@example.com", "Jane", "Doe")]
    [InlineData("mary_ann-smith+shop@example.com", "Mary", "Ann smith shop")]
    public void DerivesTheNameTheBillingSystemRequiresFromTheMailbox(string email, string firstName, string lastName)
    {
        var subscriber = Subscriber.ForUser(email, email);

        Assert.Equal(firstName, subscriber.FirstName);
        Assert.Equal(lastName, subscriber.LastName);
        Assert.Equal(email, subscriber.Email);
    }

    [Fact]
    public void FallsBackToTheUserNameWhenTheAccountHasNoEmail()
    {
        Assert.Equal("someone@example.com", Subscriber.ForUser("someone@example.com", null).Email);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public void RequiresAUserName(string? userName)
    {
        Assert.Throws<ArgumentException>(() => Subscriber.ForUser(userName!, "a@b.c"));
    }

    [Theory]
    [InlineData("active", false)]
    [InlineData("trialing", false)]
    [InlineData("past_due", false)]
    [InlineData("unpaid", false)]
    [InlineData("on_hold", false)]
    [InlineData("a_state_added_later", false)]
    [InlineData("canceled", true)]
    [InlineData("expired", true)]
    [InlineData("failed_to_create", true)]
    [InlineData("trial_ended", true)]
    public void OnlyTerminalStatesFreeThePlanForANewSubscription(string state, bool ended)
    {
        Assert.Equal(ended, SubscriptionStates.IsEnded(state));
    }
}
