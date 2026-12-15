using XtraPOS.Api.Sales;
using Xunit;

namespace XtraPOS.Api.Tests;

public class CashDrawerRulesTests
{
    [Theory]
    [InlineData(100, 100, "Matched", false)]
    [InlineData(90, 100, "Shortage", true)]
    [InlineData(110, 100, "Surplus", false)]
    public void Classifies_the_drawer_difference(decimal counted, decimal expected, string status, bool charged)
    {
        var difference = CashDrawerRules.Difference(counted, expected);
        var actual = CashDrawerRules.Status(difference);
        Assert.Equal(status, actual);
        Assert.Equal(status != "Matched", CashDrawerRules.NeedsJustification(actual));
        Assert.Equal(charged, CashDrawerRules.ChargesEmployee(actual));
    }

    [Fact]
    public void Waiver_applies_only_to_a_shortage()
    {
        Assert.True(CashDrawerRules.DecisionMatches("Shortage", CashDrawerRules.Waive));
        Assert.True(CashDrawerRules.DecisionMatches("Shortage", CashDrawerRules.KeepShortage));
        Assert.True(CashDrawerRules.DecisionMatches("Surplus", CashDrawerRules.KeepSurplus));
        Assert.False(CashDrawerRules.DecisionMatches("Surplus", CashDrawerRules.Waive));
        Assert.False(CashDrawerRules.DecisionMatches("Matched", CashDrawerRules.KeepShortage));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(37.5)]
    [InlineData(1250.25)]
    public void Deferred_paper_amount_is_taken_by_value(decimal amount)
    {
        Assert.Equal(amount, CashDrawerRules.Deferred(amount));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(10.555)]
    [InlineData(1000001)]
    public void Deferred_paper_amount_rejects_bad_values(decimal amount)
    {
        var error = Assert.Throws<CashDrawerException>(() => CashDrawerRules.Deferred(amount));
        Assert.Equal(400, error.StatusCode);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(120.5)]
    public void Card_amount_is_taken_by_value_when_cards_are_enabled(decimal amount)
    {
        Assert.Equal(amount, CashDrawerRules.Card(amount, cardsEnabled: true));
    }

    [Fact]
    public void Card_amount_is_refused_when_cards_are_disabled()
    {
        Assert.Equal(0m, CashDrawerRules.Card(0m, cardsEnabled: false));
        var error = Assert.Throws<CashDrawerException>(() => CashDrawerRules.Card(10m, cardsEnabled: false));
        Assert.Equal(400, error.StatusCode);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(10.555)]
    [InlineData(1000001)]
    public void Card_amount_rejects_bad_values(decimal amount)
    {
        var error = Assert.Throws<CashDrawerException>(() => CashDrawerRules.Card(amount, cardsEnabled: true));
        Assert.Equal(400, error.StatusCode);
    }

    [Fact]
    public void Card_payments_join_the_expected_amount_only_when_enabled()
    {
        Assert.Equal(350m, CashDrawerRules.Expected(200m, 150m, cardsEnabled: true));
        Assert.Equal(200m, CashDrawerRules.Expected(200m, 150m, cardsEnabled: false));
    }

    [Fact]
    public void OptionalJustificationStoresTextThatSatisfiesTheFinalCountCheck()
    {
        // القاعدة CK_CashDrawerCounts_Justification تشترط نصاً للفارق في العد النهائي، والتبرير صار اختيارياً.
        Assert.False(string.IsNullOrWhiteSpace(CashDrawerRules.NoJustification));
        Assert.True(CashDrawerRules.NoJustification.Length <= 500);
    }
}
