using projectFrameCut.Services;

namespace projectFrameCut.Frontend.Tests;

[TestClass]
public sealed class RandomNameGeneratorTests
{
    [TestMethod]
    public void SeededGenerateIsDeterministicAndUsesCustomConnector()
    {
        var g1 = new RandomNameGenerator(["红", "蓝"], ["猫", "鸟"], (a, n) => $"{a}-{n}", seed: 12345);
        var g2 = new RandomNameGenerator(["红", "蓝"], ["猫", "鸟"], (a, n) => $"{a}-{n}", seed: 12345);

        Assert.AreEqual(g1.Generate(), g2.Generate());
        Assert.AreEqual(g1.Generate(), g2.Generate());
        Assert.Contains("-", g1.Generate());
    }

    [TestMethod]
    public void EmptyWordListsThrowArgumentException()
    {
        Assert.ThrowsExactly<ArgumentException>(() => new RandomNameGenerator(adjectives: [], nouns: ["猫"]));
        Assert.ThrowsExactly<ArgumentException>(() => new RandomNameGenerator(adjectives: ["红"], nouns: []));
    }

    [TestMethod]
    public void GenerateUniqueReturnsDistinctItemsAndThrowsWhenExceedingCombinations()
    {
        var generator = new RandomNameGenerator(["A", "B"], ["1", "2"], (a, n) => a + n, seed: 42);

        Assert.HasCount(0, generator.GenerateUnique(0).ToList());
        var all = generator.GenerateUnique(4).ToList();
        Assert.HasCount(4, all);
        CollectionAssert.AllItemsAreUnique(all);

        Assert.ThrowsExactly<ArgumentException>(() => generator.GenerateUnique(5).ToList());
    }
}
