using System;
using SharpRTP;

namespace SharpRTP.Tests
{
    /// <summary>The bits read and written of whole runs of a byte: as of one bit at a time.</summary>
    [TestClass]
    public class BitsTests
    {
        [TestMethod]
        public void BitsAreReadAsOfEachBit()
        {
            var random = new Random(3);
            for (int round = 0; round < 2000; round++)
            {
                var data = new byte[random.Next(0, 8)];
                random.NextBytes(data);
                var reader = new BitReader(data);
                int bit = 0;
                // past the end too: zeros, and not Ok
                while (bit < data.Length * 8 + 20)
                {
                    int count = random.Next(0, 32);
                    int expected = 0;
                    for (int k = 0; k < count; k++, bit++)
                        expected = (expected << 1) | (bit < data.Length * 8 ? (data[bit >> 3] >> (7 - (bit & 7))) & 1 : 0);
                    Assert.AreEqual(expected, reader.Read(count));
                    Assert.AreEqual(bit, reader.Position);
                    Assert.AreEqual(bit <= data.Length * 8, reader.Ok);
                }
            }
        }

        [TestMethod]
        public void BitsAreWrittenAsOfEachBit()
        {
            var random = new Random(5);
            for (int round = 0; round < 2000; round++)
            {
                var expected = new byte[40];
                var actual = new byte[40];
                // of bytes not cleared before: each cleared as it is begun
                random.NextBytes(actual);
                actual.CopyTo(expected, 0);
                var writer = new BitWriter(actual);
                int bit = 0;
                while (bit < 250)
                {
                    int count = random.Next(0, 33);
                    int value = random.Next() ^ (random.Next(2) << 31);
                    for (int k = count - 1; k >= 0; k--, bit++)
                    {
                        if ((bit & 7) == 0)
                            expected[bit >> 3] = 0;
                        if (((value >> k) & 1) != 0)
                            expected[bit >> 3] |= (byte)(0x80 >> (bit & 7));
                    }
                    writer.Write(value, count);
                    Assert.AreEqual(bit, writer.Position);
                }
                CollectionAssert.AreEqual(expected, actual);
            }
        }
    }
}
