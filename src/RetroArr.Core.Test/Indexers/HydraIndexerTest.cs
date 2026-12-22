using System.Globalization;
using NUnit.Framework;
using RetroArr.Core.Indexers;

namespace RetroArr.Core.Test.Indexers
{
    [TestFixture]
    public class HydraIndexerTest
    {
        [TestCase("5.4 GB", 5798205849L)]
        [TestCase("1.5 TB", 1649267441664L)]
        [TestCase("700 MB", 734003200L)]
        [TestCase("", 0L)]
        [TestCase(null, 0L)]
        [SetCulture("de-DE")]
        public void ParseSize(string? size, long expected)
        {
            Assert.That(CultureInfo.CurrentCulture.Name, Is.EqualTo("de-DE"));
            Assert.That(HydraIndexer.ParseSize(size), Is.EqualTo(expected));
        }
    }
}
