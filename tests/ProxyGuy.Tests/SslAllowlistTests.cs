using ProxyGuy.Models;
using ProxyGuy.Services;
using Xunit;

namespace ProxyGuy.Tests;

public sealed class SslAllowlistTests : IDisposable
{
    private readonly SslManager _rules = SslManager.Instance;

    public SslAllowlistTests() => _rules.Rules.Clear();

    public void Dispose() => _rules.Rules.Clear();

    [Fact]
    public void DecryptionRequiresAnEnabledMatchingRule()
    {
        Assert.False(_rules.ShouldDecrypt("api.example.com"));
        Assert.True(_rules.AddRule(" API.Example.COM. "));
        Assert.True(_rules.ShouldDecrypt("api.example.com"));
        Assert.False(_rules.ShouldDecrypt("other.example.com"));

        var rule = Assert.Single(_rules.Rules);
        rule.IsEnabled = false;
        Assert.False(_rules.ShouldDecrypt("api.example.com"));
        rule.IsEnabled = true;
        rule.HostPattern = "other.example.com";
        Assert.False(_rules.ShouldDecrypt("api.example.com"));
        Assert.True(_rules.ShouldDecrypt("other.example.com"));
        _rules.RemoveRule(rule);
        Assert.False(_rules.ShouldDecrypt("other.example.com"));
    }

    [Fact]
    public void WildcardCannotDecryptTheApexOrAnUnrelatedDomain()
    {
        Assert.True(_rules.AddRule("*.example.com"));
        Assert.True(_rules.ShouldDecrypt("a.example.com"));
        Assert.True(_rules.ShouldDecrypt("nested.a.example.com"));
        Assert.False(_rules.ShouldDecrypt("example.com"));
        Assert.False(_rules.ShouldDecrypt("otherexample.com"));
        Assert.False(_rules.ShouldDecrypt("a.example.com.unrelated.com"));
    }

    [Theory]
    [InlineData("*")]
    [InlineData("*.com")]
    [InlineData("api.*.example.com")]
    [InlineData("https://api.example.com")]
    [InlineData("api.example.com:443")]
    [InlineData("[::1]:443")]
    public void InvalidPatternsAlsoFailClosedWhenRestoredFromSettings(string pattern)
    {
        Assert.False(_rules.AddRule(pattern));
        _rules.Rules.Add(new SslRule { HostPattern = pattern });
        Assert.False(_rules.ShouldDecrypt("api.example.com"));
        Assert.False(_rules.ShouldDecrypt("[::1]"));
    }

    [Fact]
    public void IdnSpellingsShareTheSameRule()
    {
        Assert.True(_rules.AddRule("bücher.example"));
        Assert.False(_rules.AddRule("xn--bcher-kva.example"));
        Assert.True(_rules.ShouldDecrypt("BÜCHER.EXAMPLE."));
        Assert.True(_rules.ShouldDecrypt("xn--bcher-kva.example"));
    }

    [Fact]
    public async Task NetworkReadersUsePublishedSnapshotsWhileTheUiEdits()
    {
        var reader = Task.Run(() =>
        {
            for (var i = 0; i < 10_000; i++)
            {
                _rules.ShouldDecrypt("api.example.com");
                Assert.False(_rules.ShouldDecrypt("outside.example.net"));
            }
        });

        for (var i = 0; i < 500; i++)
        {
            var rule = new SslRule { HostPattern = "*.example.com" };
            _rules.Rules.Add(rule);
            rule.IsEnabled = false;
            _rules.Rules.Clear();
        }

        await reader;
    }
}
