using System.Collections;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Monitor.Core.Collections;

namespace Monitor.Core.Tests;

[TestClass]
public sealed class RingBufferTests
{
    [TestMethod]
    [DataRow(0)]
    [DataRow(-1)]
    public void Constructor_NonpositiveCapacity_Throws(int capacity) =>
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new RingBuffer<int>(capacity));

    [TestMethod]
    [DataRow(1)]
    [DataRow(3)]
    public void Add_MultipleWraps_KeepsNewestValuesInOldestFirstOrder(int capacity)
    {
        var buffer = new RingBuffer<int>(capacity);
        Assert.AreEqual(capacity, buffer.Capacity);
        Assert.AreEqual(0, buffer.Count);
        CollectionAssert.AreEqual(Array.Empty<int>(), buffer.ToArray());

        for (int value = 0; value < capacity * 4 + 1; value++)
        {
            buffer.Add(value);
            int count = Math.Min(value + 1, capacity);
            int[] expected = Enumerable.Range(value - count + 1, count).ToArray();
            Assert.AreEqual(count, buffer.Count);
            for (int index = 0; index < count; index++)
                Assert.AreEqual(expected[index], buffer[index]);

            var copied = new int[count + 1];
            copied[count] = -1;
            buffer.CopyTo(copied);
            CollectionAssert.AreEqual(expected, copied[..count]);
            Assert.AreEqual(-1, copied[count], "CopyTo must leave the unused destination tail alone.");
            CollectionAssert.AreEqual(expected, buffer.ToArray());
            CollectionAssert.AreEqual(expected, ((IEnumerable)buffer).Cast<int>().ToArray());

            var enumerator = buffer.GetEnumerator();
            for (int pass = 0; pass < 2; pass++)
            {
                for (int index = 0; index < count; index++)
                {
                    Assert.IsTrue(enumerator.MoveNext());
                    Assert.AreEqual(expected[index], enumerator.Current);
                }
                Assert.IsFalse(enumerator.MoveNext());
                enumerator.Reset();
            }
        }
    }

    [TestMethod]
    public void Indexer_RejectsOutsideCurrentCount_AndCopyToRejectsShortDestination()
    {
        var buffer = new RingBuffer<int>(3);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => _ = buffer[0]);
        buffer.Add(7);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => _ = buffer[-1]);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => _ = buffer[1]);
        Assert.ThrowsExactly<ArgumentException>(() => buffer.CopyTo(Array.Empty<int>()));
    }

    [TestMethod]
    public void Clear_AfterWrap_ResetsCountAndAllowsReuse()
    {
        var buffer = new RingBuffer<string>(2);
        buffer.Add("old");
        buffer.Add("middle");
        buffer.Add("new");
        buffer.Clear();
        buffer.Clear();
        Assert.AreEqual(0, buffer.Count);
        Assert.AreEqual(2, buffer.Capacity);
        Assert.IsFalse(buffer.GetEnumerator().MoveNext());
        buffer.CopyTo(Span<string>.Empty);
        buffer.Add("fresh");
        CollectionAssert.AreEqual(new[] { "fresh" }, buffer.ToArray());
    }
}
