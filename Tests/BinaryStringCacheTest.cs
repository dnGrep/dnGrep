using System;
using System.IO;
using System.Linq;
using System.Text;
using dnGREP.Common;
using dnGREP.Engines;
using Xunit;

namespace Tests
{
    public sealed class BinaryStringCacheTest : IDisposable
    {
        private static readonly byte[] Gap = [0x00, 0x00, 0x00, 0x00];

        private readonly string folder;
        private readonly string textPath;
        private readonly BinaryStringExtractorOptions options = new();

        public BinaryStringCacheTest()
        {
            folder = Path.Combine(Path.GetTempPath(), "dnGREP-tests-" + Guid.NewGuid().ToString("N"));
            textPath = Path.Combine(folder, "sample.dll_ABC123.txt");
        }

        public void Dispose()
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, true);
            }
        }

        private static byte[] Build(params (string Text, Encoding Encoding)[] parts)
        {
            using MemoryStream ms = new();
            ms.Write(Gap);
            foreach (var (text, encoding) in parts)
            {
                ms.Write(encoding.GetBytes(text));
                ms.Write(Gap);
            }
            return ms.ToArray();
        }

        private BinaryStringIndex Create(byte[] data, BinaryStringExtractorOptions? opts = null)
        {
            using MemoryStream stream = new(data);
            return BinaryStringCache.Create(stream, textPath, opts ?? options);
        }

        private string[] ReadLines() => File.ReadAllLines(textPath, Encoding.UTF8);

        [Fact]
        public void WritesOneLinePerStringWithItsOffset()
        {
            byte[] data = Build(("Hello World", Encoding.ASCII), ("Second string", Encoding.UTF8));

            BinaryStringIndex index = Create(data);

            Assert.Equal(["Hello World", "Second string"], ReadLines());
            Assert.Equal(2, index.LineCount);
            Assert.Equal(Gap.Length, index.GetOffset(0));
            Assert.Equal(Gap.Length + "Hello World".Length + Gap.Length, index.GetOffset(1));
            Assert.Equal(BinaryStringEncoding.Utf8, index.GetEncoding(0));
        }

        [Fact]
        public void SplitsEmbeddedLineBreaksIntoLinesWithOffsets()
        {
            const string text = "first line\r\nsecond line\nthird line\rfourth line";
            byte[] data = Build((text, Encoding.UTF8));

            BinaryStringIndex index = Create(data);

            Assert.Equal(["first line", "second line", "third line", "fourth line"], ReadLines());
            Assert.Equal(4, index.LineCount);
            for (int i = 0; i < index.LineCount; i++)
            {
                string line = ReadLines()[i];
                Assert.Equal(line, Encoding.UTF8.GetString(data, (int)index.GetOffset(i), line.Length));
            }
        }

        [Fact]
        public void SplitsUtf16LinesWithOffsetsInBytes()
        {
            const string text = "first line\r\nsecond line\nthird line";
            byte[] data = Build((text, Encoding.Unicode));

            BinaryStringIndex index = Create(data);

            string[] lines = ReadLines();
            Assert.Equal(["first line", "second line", "third line"], lines);
            Assert.All(Enumerable.Range(0, index.LineCount), i =>
            {
                Assert.Equal(BinaryStringEncoding.Utf16LE, index.GetEncoding(i));
                Assert.Equal(lines[i], Encoding.Unicode.GetString(data, (int)index.GetOffset(i), lines[i].Length * 2));
            });
        }

        [Fact]
        public void BlankLinesInsideAStringKeepTheirOwnLine()
        {
            byte[] data = Build(("before\r\n\r\nafter the gap", Encoding.UTF8));

            BinaryStringIndex index = Create(data);

            Assert.Equal(["before", "", "after the gap"], ReadLines());
            Assert.Equal(3, index.LineCount);
            Assert.Equal(Gap.Length + "before\r\n".Length, index.GetOffset(1));
            Assert.Equal(Gap.Length + "before\r\n\r\n".Length, index.GetOffset(2));
        }

        [Fact]
        public void LineCountMatchesTheTextFile()
        {
            byte[] data = Build(("one\r\ntwo\r\nthree", Encoding.UTF8), ("four five", Encoding.Unicode), ("six seven", Encoding.ASCII));

            BinaryStringIndex index = Create(data);

            Assert.Equal(ReadLines().Length, index.LineCount);
        }

        [Fact]
        public void TextFileStartsWithAByteOrderMark()
        {
            Create(Build(("Hello World", Encoding.ASCII)));

            byte[] bytes = File.ReadAllBytes(textPath);
            Assert.Equal([0xEF, 0xBB, 0xBF], bytes[..3]);
        }

        [Fact]
        public void WritesNonAsciiText()
        {
            byte[] data = Build(("Grüße aus Köln", Encoding.UTF8));

            Create(data);

            Assert.Equal(["Grüße aus Köln"], ReadLines());
        }

        [Fact]
        public void ReopenedIndexMatchesTheCreatedIndex()
        {
            byte[] data = Build(("alpha beta", Encoding.UTF8), ("gamma\r\ndelta", Encoding.Unicode), ("epsilon zeta", Encoding.ASCII));
            BinaryStringIndex created = Create(data);

            BinaryStringIndex? opened = BinaryStringCache.TryOpen(textPath, options);

            Assert.NotNull(opened);
            Assert.Equal(created.LineCount, opened.LineCount);
            for (int i = 0; i < created.LineCount; i++)
            {
                Assert.Equal(created.GetOffset(i), opened.GetOffset(i));
                Assert.Equal(created.GetEncoding(i), opened.GetEncoding(i));
            }
        }

        [Fact]
        public void EmptyResultIsStillACache()
        {
            BinaryStringIndex index = Create(new byte[64]);

            Assert.Equal(0, index.LineCount);
            Assert.True(File.Exists(textPath));
            BinaryStringIndex? opened = BinaryStringCache.TryOpen(textPath, options);
            Assert.NotNull(opened);
            Assert.Equal(0, opened.LineCount);
        }

        [Fact]
        public void IndexPathReplacesTheExtension()
        {
            Assert.Equal(Path.Combine(folder, "sample.dll_ABC123.idx"), BinaryStringCache.GetIndexPath(textPath));
        }

        [Fact]
        public void TryOpenReturnsNullWhenThereIsNoCache()
        {
            Assert.Null(BinaryStringCache.TryOpen(textPath, options));
        }

        [Fact]
        public void TryOpenReturnsNullWhenTheIndexIsMissing()
        {
            Create(Build(("Hello World", Encoding.ASCII)));
            File.Delete(BinaryStringCache.GetIndexPath(textPath));

            Assert.Null(BinaryStringCache.TryOpen(textPath, options));
        }

        [Fact]
        public void TryOpenReturnsNullWhenTheTextFileIsMissing()
        {
            Create(Build(("Hello World", Encoding.ASCII)));
            File.Delete(textPath);

            Assert.Null(BinaryStringCache.TryOpen(textPath, options));
        }

        [Fact]
        public void TryOpenReturnsNullWhenTheTextFileChanged()
        {
            Create(Build(("Hello World", Encoding.ASCII)));
            File.AppendAllText(textPath, "extra\r\n");

            Assert.Null(BinaryStringCache.TryOpen(textPath, options));
        }

        [Fact]
        public void TryOpenReturnsNullWhenTheIndexIsTruncated()
        {
            Create(Build(("Hello World", Encoding.ASCII), ("Second string", Encoding.ASCII)));
            string indexPath = BinaryStringCache.GetIndexPath(textPath);
            byte[] bytes = File.ReadAllBytes(indexPath);
            File.WriteAllBytes(indexPath, bytes[..^3]);

            Assert.Null(BinaryStringCache.TryOpen(textPath, options));
        }

        [Fact]
        public void TryOpenReturnsNullWhenTheIndexIsGarbage()
        {
            Create(Build(("Hello World", Encoding.ASCII)));
            File.WriteAllBytes(BinaryStringCache.GetIndexPath(textPath), [1, 2, 3]);

            Assert.Null(BinaryStringCache.TryOpen(textPath, options));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        public void TryOpenReturnsNullWhenTheSettingsChanged(int variant)
        {
            Create(Build(("Hello World", Encoding.ASCII)));

            BinaryStringExtractorOptions changed = variant switch
            {
                0 => new() { MinLength = 6 },
                1 => new() { MinNonLatinLength = 12 },
                2 => new() { MaxLength = 1000 },
                3 => new() { IncludeUtf16 = false },
                _ => new() { CodePage = 1252 },
            };

            Assert.Null(BinaryStringCache.TryOpen(textPath, changed));
            Assert.NotNull(BinaryStringCache.TryOpen(textPath, options));
        }

        [Fact]
        public void ChunkSizeDoesNotInvalidateTheCache()
        {
            Create(Build(("Hello World", Encoding.ASCII)));

            Assert.NotNull(BinaryStringCache.TryOpen(textPath, new BinaryStringExtractorOptions { ChunkSize = 64 }));
        }

        [Fact]
        public void CreateReplacesAnExistingCache()
        {
            Create(Build(("Hello World", Encoding.ASCII)));

            BinaryStringIndex index = Create(Build(("Entirely different", Encoding.ASCII)), new BinaryStringExtractorOptions { MinLength = 6 });

            Assert.Equal(["Entirely different"], ReadLines());
            Assert.Equal(1, index.LineCount);
            Assert.NotNull(BinaryStringCache.TryOpen(textPath, new BinaryStringExtractorOptions { MinLength = 6 }));
            Assert.Null(BinaryStringCache.TryOpen(textPath, options));
        }

        [Fact]
        public void CanceledCreateLeavesNoFiles()
        {
            using PauseCancelTokenSource source = new();
            source.Cancel();
            using MemoryStream stream = new(Build(("Hello World", Encoding.ASCII)));

            Assert.Throws<OperationCanceledException>(() =>
                BinaryStringCache.Create(stream, textPath, options, source.Token));

            Assert.Empty(Directory.GetFileSystemEntries(folder));
        }

        [Fact]
        public void CanceledCreateKeepsTheExistingCache()
        {
            Create(Build(("Hello World", Encoding.ASCII)));
            using PauseCancelTokenSource source = new();
            source.Cancel();
            using MemoryStream stream = new(Build(("Something else", Encoding.ASCII)));

            Assert.Throws<OperationCanceledException>(() =>
                BinaryStringCache.Create(stream, textPath, options, source.Token));

            Assert.Equal(["Hello World"], ReadLines());
            Assert.NotNull(BinaryStringCache.TryOpen(textPath, options));
        }

        [Fact]
        public void CreateLeavesOnlyTheTextAndIndexFiles()
        {
            Create(Build(("Hello World", Encoding.ASCII)));

            string[] names = [.. Directory.GetFiles(folder).Select(Path.GetFileName).OfType<string>().Order(StringComparer.Ordinal)];
            Assert.Equal(["sample.dll_ABC123.idx", "sample.dll_ABC123.txt"], names);
        }

        [Fact]
        public void OffsetsStartAtTheStreamPosition()
        {
            byte[] data = Build(("Hello World", Encoding.ASCII));
            using MemoryStream stream = new(data);
            stream.Position = Gap.Length;

            BinaryStringIndex index = BinaryStringCache.Create(stream, textPath, options);

            Assert.Equal(Gap.Length, index.GetOffset(0));
        }
    }
}
