using ProxyGuy.Helpers;
using ProxyGuy.Models;
using Xunit;

namespace ProxyGuy.Tests;

public sealed class PublicSuffixRulesTests
{
    private static readonly PublicSuffixRules Synthetic = PublicSuffixRules.Parse(new StringReader("""
        // Whitespace and comments are allowed.
        TEST
          bar.test    // The rule stops at the first whitespace.
        *.wild.test
        !city.wild.test
        deep.city.wild.test
        """));

    private static readonly Lazy<PublicSuffixRules> Snapshot = new(() =>
    {
        using var reader = File.OpenText(Path.Combine(AppContext.BaseDirectory, "public_suffix_list.dat"));
        return PublicSuffixRules.Parse(reader);
    });

    [Theory]
    [InlineData("www.example.test", "example.test")]
    [InlineData("top.site.bar.test", "site.bar.test")]
    [InlineData("bar.test", "bar.test")]
    [InlineData("a.b.wild.test", "a.b.wild.test")]
    [InlineData("top.a.b.wild.test", "a.b.wild.test")]
    [InlineData("top.deep.city.wild.test", "city.wild.test")]
    [InlineData("other.city.wild.test", "city.wild.test")]
    [InlineData("a.b.unlisted", "b.unlisted")]
    [InlineData("WWW.EXAMPLE.TEST.", "example.test")]
    public void AppliesLongestRuleWithExceptionAndDefaultFallback(string authority, string group)
        => Assert.Equal(group, Synthetic.GetGroupKey(authority));

    [Theory]
    [InlineData("localhost", "localhost")]
    [InlineData("localhost:5173", "localhost")]
    [InlineData("localhost:8080", "localhost")]
    [InlineData("single-label:80", "single-label")]
    [InlineData("127.0.0.1:443", "127.0.0.1")]
    [InlineData("[::1]", "[::1]")]
    [InlineData("[::1]:8080", "[::1]")]
    [InlineData("[2001:0DB8:0:0:0:0:0:1]:8080", "[2001:db8::1]")]
    [InlineData("2001:db8::1", "[2001:db8::1]")]
    [InlineData("(unknown)", "(unknown)")]
    public void UsesTheLocalOrIpHostWithoutThePort(string authority, string group)
        => Assert.Equal(group, Synthetic.GetGroupKey(authority));

    [Theory]
    [InlineData("www.example.co.uk:8443", "example.co.uk")]
    [InlineData("api.example.com.au", "example.com.au")]
    [InlineData("static.tenant.github.io", "tenant.github.io")]
    [InlineData("assets.tenant.blogspot.com", "tenant.blogspot.com")]
    [InlineData("shop.food.vendor.ck", "food.vendor.ck")]
    [InlineData("assets.www.ck", "www.ck")]
    [InlineData("shop.city.kawasaki.jp", "city.kawasaki.jp")]
    [InlineData("shop.食狮.公司.cn:8080", "xn--85x722f.xn--55qx5d.cn")]
    [InlineData("shop.xn--85x722f.xn--55qx5d.cn", "xn--85x722f.xn--55qx5d.cn")]
    public void MatchesThePackagedIcannAndPrivateRules(string authority, string group)
        => Assert.Equal(group, Snapshot.Value.GetGroupKey(authority));

    [Fact]
    public void TheSharedGroupKeyDoesNotReplaceExactTrafficAuthorityKeys()
    {
        var first = TrafficAuthority.Parse("http://api.example.co.uk:8080/path").Key;
        var second = TrafficAuthority.Parse("https://api.example.co.uk:8443/path").Key;
        Assert.Equal("api.example.co.uk:8080", first);
        Assert.Equal("api.example.co.uk:8443", second);
        Assert.Equal(Snapshot.Value.GetGroupKey(first), Snapshot.Value.GetGroupKey(second));
    }
}
