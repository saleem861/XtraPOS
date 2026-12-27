using System.Runtime.CompilerServices;
using System.Text.Json;
using XtraPOS.Api.Offers;
using Xunit;
using static XtraPOS.Api.Offers.BundleOfferRules;

namespace XtraPOS.Api.Tests;

/// <summary>«العروض والحزم»: tests/fixtures/bundle-offers.json مشترك مع شاشة البيع (cart/offers.test.ts)، فالحسابان متطابقان.</summary>
public sealed class BundleOfferRulesTests
{
    private sealed record ExpectedOffer(Guid OfferId, int Count, decimal Discount);

    private sealed record VectorLine(string[] Numbers, decimal Units, decimal Value, bool Weighed);

    private sealed record Vector(string Name, List<BundleOffer> Offers, List<VectorLine> Lines, List<ExpectedOffer> Expected, List<decimal> LineDiscounts);

    private static readonly DateOnly Day = new(2026, 12, 25);

    private static OfferComponent Part(decimal quantity, params string[] numbers) =>
        new(quantity, numbers.Select(number => new OfferItem(Guid.NewGuid(), number, number)).ToList());

    private static List<Vector> Vectors([CallerFilePath] string here = "")
    {
        var path = Path.Combine(Path.GetDirectoryName(here)!, "..", "fixtures", "bundle-offers.json");
        return JsonSerializer.Deserialize<List<Vector>>(File.ReadAllText(path), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }

    [Fact]
    public void Shared_cases_match_the_sale_screen()
    {
        var vectors = Vectors();
        Assert.True(vectors.Count >= 20);
        foreach (var vector in vectors)
        {
            var lines = vector.Lines.Select(line => new Line(line.Numbers, line.Units, line.Value, line.Weighed)).ToList();
            var result = Evaluate(vector.Offers, lines);
            Assert.True(
                vector.Expected.SequenceEqual(result.Offers.Select(offer => new ExpectedOffer(offer.Offer.OfferId, offer.Count, offer.Discount))),
                $"{vector.Name}: {string.Join(" | ", result.Offers)}");
            Assert.True(vector.LineDiscounts.SequenceEqual(result.Discounts), $"{vector.Name}: {string.Join(", ", result.Discounts)}");
            // الموزَّع على الأسطر يساوي الخصم تماماً، ولا يقلب إشارة سطر.
            Assert.Equal(result.Total, result.Discounts.Sum());
            Assert.All(lines.Zip(result.Discounts), pair => Assert.True(Math.Abs(pair.Second) <= Math.Abs(pair.First.Value)));
        }
    }

    [Fact]
    public void Offer_runs_in_its_dates_and_branches_by_id_or_name()
    {
        var branch = Guid.NewGuid();
        var offer = new BundleOffer(Guid.NewGuid(), "x", 10m, [Part(3, "7")], [new OfferBranch(branch, "الفرع الاول")], null, Day, Day.AddDays(2));
        Assert.True(RunsOn(offer, Day, branch, null));
        Assert.True(RunsOn(offer, Day.AddDays(2), Guid.NewGuid(), " الفرع الاول "));
        Assert.False(RunsOn(offer, Day, Guid.NewGuid(), "الفرع الثاني"));
        Assert.False(RunsOn(offer, Day.AddDays(3), branch, null));
        Assert.False(RunsOn(offer, Day.AddDays(-1), branch, null));
        Assert.False(RunsOn(offer with { IsActive = false }, Day, branch, null));
        Assert.True(RunsOn(offer with { Branches = null }, Day, Guid.NewGuid(), null));
    }

    [Fact]
    public void Definition_is_validated()
    {
        Assert.Null(Validate("الثلاثة بعشرة", 10m, [Part(3, "7")], null, Day, Day));
        Assert.Null(Validate("x", 10m, [Part(0.25m, "1360"), Part(1, "1", "2")], 2, Day, Day.AddDays(14)));
        Assert.NotNull(Validate(" ", 10m, [Part(3, "7")], null, Day, Day));
        Assert.NotNull(Validate("x", 0m, [Part(3, "7")], null, Day, Day));
        Assert.NotNull(Validate("x", 10m, [], null, Day, Day));
        Assert.NotNull(Validate("x", 10m, [Part(0, "7")], null, Day, Day));
        Assert.NotNull(Validate("x", 10m, [Part(1, "7"), Part(1, "7 ")], null, Day, Day));
        Assert.NotNull(Validate("x", 10m, [Part(1, "7")], 0, Day, Day));
        Assert.NotNull(Validate("x", 10m, [Part(1, "7")], null, Day, Day.AddDays(-1)));
    }
}
