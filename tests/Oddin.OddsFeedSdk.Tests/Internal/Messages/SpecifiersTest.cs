using Oddin.OddsFeedSdk.Internal.Messages;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Messages;

public class SpecifiersTest
{
    [Fact]
    public void WhatItHoldsCannotBeChanged()
    {
        var read = Specifiers.Parse("a=1|b=2");

        Assert.Equal(
            new[] { new KeyValuePair<string, string>("a", "1"), new KeyValuePair<string, string>("b", "2") },
            read);
        Assert.IsNotAssignableFrom<IDictionary<string, string>>(read);
        Assert.IsNotAssignableFrom<ICollection<KeyValuePair<string, string>>>(read);
        Assert.IsNotAssignableFrom<string[]>(read.Keys);
        Assert.IsNotAssignableFrom<string[]>(read.Values);
    }

    [Fact]
    public void AnIteratorEndsWhereTheMapDoes()
    {
        using var entries = Specifiers.Parse("a=1").GetEnumerator();
        Assert.True(entries.MoveNext());
        Assert.Equal("a", entries.Current.Key);
        Assert.False(entries.MoveNext());
        Assert.Throws<InvalidOperationException>(() => _ = entries.Current);
    }

    [Fact]
    public void LookupsAndResetWork()
    {
        var read = Specifiers.Parse("a=1|b=2");

        Assert.True(read.ContainsKey("a"));
        Assert.False(read.ContainsKey("z"));
        Assert.True(read.TryGetValue("b", out var value));
        Assert.Equal("2", value);
        Assert.False(read.TryGetValue("z", out _));
        Assert.Equal("1", read["a"]);
        Assert.Throws<KeyNotFoundException>(() => _ = read["z"]);
        Assert.Throws<ArgumentNullException>(() => read.ContainsKey(null!));
        Assert.Throws<ArgumentNullException>(() => read.TryGetValue(null!, out _));
        Assert.Throws<ArgumentNullException>(() => _ = read[null!]);

        using var entries = read.GetEnumerator();
        Assert.True(entries.MoveNext());
        entries.Reset();
        Assert.True(entries.MoveNext());
        Assert.Equal("a", entries.Current.Key);
    }
}
