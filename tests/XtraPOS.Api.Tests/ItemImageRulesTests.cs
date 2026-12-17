using Xunit;
using XtraPOS.Api.Catalog;

namespace XtraPOS.Api.Tests;

public sealed class ItemImageRulesTests
{
    [Theory]
    [InlineData(2400, 1200, 1200, 1200, 600)]
    [InlineData(1200, 2400, 1200, 600, 1200)]
    [InlineData(800, 600, 1200, 800, 600)]
    [InlineData(2400, 1200, 240, 240, 120)]
    public void Fit_keeps_ratio_and_caps_the_longest_side(int width, int height, int max, int expectedWidth, int expectedHeight)
    {
        Assert.Equal((expectedWidth, expectedHeight), ItemImageRules.Fit(width, height, max));
    }

    [Fact]
    public void Validate_accepts_a_fitted_jpeg_and_hashes_the_full_bytes()
    {
        var full = new byte[] { 1, 2, 3, 4 };
        var result = ItemImageRules.Validate(new ItemImagePayload(
            "image/jpeg",
            Convert.ToBase64String(full),
            Convert.ToBase64String(new byte[] { 9 }),
            800,
            600));

        Assert.Equal(full, result.Full);
        Assert.Equal(64, result.Hash.Length);
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(full)).ToLowerInvariant(), result.Hash);
    }

    [Fact]
    public void Validate_rejects_an_oversize_side_and_an_unknown_type()
    {
        Assert.Throws<ItemEditException>(() => ItemImageRules.Validate(new ItemImagePayload(
            "image/jpeg",
            Convert.ToBase64String(new byte[] { 1 }),
            Convert.ToBase64String(new byte[] { 2 }),
            2000,
            1000)));
        Assert.Throws<ItemEditException>(() => ItemImageRules.Validate(new ItemImagePayload(
            "image/gif",
            Convert.ToBase64String(new byte[] { 1 }),
            Convert.ToBase64String(new byte[] { 2 }),
            100,
            100)));
    }

    [Theory]
    [InlineData("{\"deleted\":true}", true)]
    [InlineData("{\"contentHash\":\"abc\"}", false)]
    [InlineData("{\"deleted\":false}", false)]
    [InlineData(null, false)]
    [InlineData("not json", false)]
    public void IsDeletion_reads_the_delete_marker(string? payload, bool expected)
    {
        Assert.Equal(expected, ItemImageStore.IsDeletion(payload));
    }
}
