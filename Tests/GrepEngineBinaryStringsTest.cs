using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using dnGREP.Common;
using dnGREP.Engines;
using Xunit;

namespace Tests
{
    public sealed class GrepEngineBinaryStringsTest : IDisposable
    {
        private static readonly byte[] Gap = [0x00, 0x00, 0x00, 0x00];

        private readonly string folder;
        private string binaryPath;
        private readonly string cacheFolder;

        public GrepEngineBinaryStringsTest()
        {
            folder = Path.Combine(Path.GetTempPath(), "dnGREP-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            binaryPath = Path.Combine(folder, "sample.dll");
            cacheFolder = Path.Combine(Utils.GetCacheFolder(), "dnGREP-BinaryStrings");
        }

        public void Dispose()
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, true);
            }
            DeleteCacheFiles("sample.dll");
        }

        private void DeleteCacheFiles(string fileName)
        {
            if (Directory.Exists(cacheFolder))
            {
                foreach (string file in Directory.GetFiles(cacheFolder, fileName + "_*"))
                {
                    File.Delete(file);
                }
            }
        }

        private sealed class DataBuilder
        {
            private readonly MemoryStream ms = new();

            public long Add(string text, Encoding encoding)
            {
                long offset = ms.Length;
                ms.Write(encoding.GetBytes(text));
                ms.Write(Gap);
                return offset;
            }

            public DataBuilder Binary(int count)
            {
                ms.Write(new byte[count]);
                return this;
            }

            public byte[] ToArray() => ms.ToArray();
        }

        private static GrepEngineBinaryStrings CreateEngine(int linesBefore = 0, int linesAfter = 0)
        {
            GrepEngineBinaryStrings engine = new();
            engine.Initialize(new GrepEngineInitParams(linesBefore, linesAfter, 0.5, true, false), new FileFilter(), null);
            return engine;
        }

        private List<GrepSearchResult> Search(GrepEngineBinaryStrings engine, string pattern,
            SearchType searchType = SearchType.PlainText, GrepSearchOption options = GrepSearchOption.Global)
        {
            return engine.Search(binaryPath, pattern, searchType, options, Encoding.UTF8, default);
        }

        private static List<GrepLine> MatchLines(GrepSearchResult result) =>
            [.. result.SearchResults.Where(l => !l.IsContext)];

        [Fact]
        public void FindsUtf8TextWithItsByteOffset()
        {
            DataBuilder data = new();
            data.Binary(100);
            long offset = data.Add("The needle is here", Encoding.UTF8);
            data.Binary(50);
            data.Add("Something else entirely", Encoding.UTF8);
            File.WriteAllBytes(binaryPath, data.ToArray());

            List<GrepSearchResult> results = Search(CreateEngine(), "needle");

            GrepSearchResult result = Assert.Single(results);
            GrepLine line = Assert.Single(MatchLines(result));
            Assert.Equal("The needle is here", line.LineText.TrimEnd('\r', '\n'));
            Assert.Equal(offset, line.ByteOffset);
            Assert.True(line.HasByteOffset);
        }

        [Fact]
        public void FindsUtf16TextWithItsByteOffset()
        {
            DataBuilder data = new();
            data.Binary(37);
            data.Add("Plain ascii first", Encoding.ASCII);
            long offset = data.Add("A UTF-16 needle string", Encoding.Unicode);
            File.WriteAllBytes(binaryPath, data.ToArray());

            GrepSearchResult result = Assert.Single(Search(CreateEngine(), "needle"));

            GrepLine line = Assert.Single(MatchLines(result));
            Assert.Equal("A UTF-16 needle string", line.LineText.TrimEnd('\r', '\n'));
            Assert.Equal(offset, line.ByteOffset);
        }

        [Fact]
        public void EachLineOfAStringHasItsOwnOffset()
        {
            const string firstLine = "first line of text";
            DataBuilder data = new();
            data.Binary(10);
            long offset = data.Add(firstLine + "\r\nsecond line has the needle\r\nthird line", Encoding.Unicode);
            File.WriteAllBytes(binaryPath, data.ToArray());

            GrepSearchResult result = Assert.Single(Search(CreateEngine(), "needle"));

            GrepLine line = Assert.Single(MatchLines(result));
            Assert.Equal("second line has the needle", line.LineText.TrimEnd('\r', '\n'));
            Assert.Equal(offset + (firstLine.Length + 2) * 2, line.ByteOffset);
        }

        [Fact]
        public void ContextLinesHaveOffsets()
        {
            DataBuilder data = new();
            data.Binary(8);
            long before = data.Add("the line before", Encoding.UTF8);
            long match = data.Add("the needle line", Encoding.UTF8);
            long after = data.Add("the line after", Encoding.UTF8);
            File.WriteAllBytes(binaryPath, data.ToArray());

            GrepSearchResult result = Assert.Single(Search(CreateEngine(1, 1), "needle"));

            Assert.Equal([before, match, after], [.. result.SearchResults.Select(l => l.ByteOffset)]);
            Assert.Equal([true, false, true], [.. result.SearchResults.Select(l => l.IsContext)]);
        }

        [Fact]
        public void ResultsPointToTheBinaryFile()
        {
            File.WriteAllBytes(binaryPath, new DataBuilder().Binary(5).Also(d => d.Add("find the needle", Encoding.UTF8)).ToArray());

            GrepSearchResult result = Assert.Single(Search(CreateEngine(), "needle"));

            Assert.Equal(binaryPath, result.FileNameDisplayed);
            Assert.Equal(binaryPath, result.FileNameReal);
            Assert.Equal(binaryPath, result.FileInfo.FullName);
            Assert.True(result.IsReadOnlyFileType);
            Assert.True(result.IsReadOnly);
            Assert.False(result.IsHexFile);
        }

        [Fact]
        public void PreviewShowsTheExtractedText()
        {
            File.WriteAllBytes(binaryPath, new DataBuilder().Also(d => d.Add("find the needle", Encoding.UTF8)).ToArray());
            GrepEngineBinaryStrings engine = CreateEngine();

            GrepSearchResult result = Assert.Single(Search(engine, "needle"));

            Assert.False(string.IsNullOrEmpty(result.FileInfo.TempFile));
            Assert.Contains("find the needle", File.ReadAllText(result.FileInfo.TempFile), StringComparison.Ordinal);

            engine.PreviewPlainText = false;
            result = Assert.Single(Search(engine, "needle"));
            Assert.True(string.IsNullOrEmpty(result.FileInfo.TempFile));
        }

        [Fact]
        public void MatchPositionsAreInTheExtractedText()
        {
            File.WriteAllBytes(binaryPath, new DataBuilder().Also(d => d.Add("needle at the start", Encoding.UTF8)).ToArray());

            GrepSearchResult result = Assert.Single(Search(CreateEngine(), "needle"));

            GrepMatch match = Assert.Single(result.Matches);
            Assert.Equal(0, match.StartLocation);
            Assert.Equal(6, match.Length);
        }

        [Fact]
        public void NoMatchReturnsNoResults()
        {
            File.WriteAllBytes(binaryPath, new DataBuilder().Also(d => d.Add("some ordinary text", Encoding.UTF8)).ToArray());

            Assert.Empty(Search(CreateEngine(), "absent"));
        }

        [Fact]
        public void FileWithoutTextReturnsNoResults()
        {
            File.WriteAllBytes(binaryPath, new byte[256]);

            Assert.Empty(Search(CreateEngine(), "anything"));
        }

        [Fact]
        public void SupportsRegexSearch()
        {
            DataBuilder data = new();
            long offset = data.Add("version 12.34.56 build", Encoding.Unicode);
            File.WriteAllBytes(binaryPath, data.ToArray());

            GrepSearchResult result = Assert.Single(Search(CreateEngine(), @"\d+\.\d+\.\d+", SearchType.Regex));

            Assert.Equal(offset, Assert.Single(MatchLines(result)).ByteOffset);
        }

        [Fact]
        public void SupportsMultilineSearch()
        {
            DataBuilder data = new();
            data.Binary(16);
            long offset = data.Add("first line\r\nsecond line\r\nthird line", Encoding.UTF8);
            File.WriteAllBytes(binaryPath, data.ToArray());

            GrepSearchResult result = Assert.Single(Search(CreateEngine(), @"first line\r\nsecond", SearchType.Regex,
                GrepSearchOption.Global | GrepSearchOption.Multiline));

            List<GrepLine> lines = MatchLines(result);
            Assert.Equal(2, lines.Count);
            Assert.Equal(offset, lines[0].ByteOffset);
            Assert.Equal(offset + "first line\r\n".Length, lines[1].ByteOffset);
        }

        [Fact]
        public void SecondSearchUsesTheCache()
        {
            File.WriteAllBytes(binaryPath, new DataBuilder().Also(d => d.Add("find the needle", Encoding.UTF8)).ToArray());
            GrepEngineBinaryStrings engine = CreateEngine();

            string cacheFile = Assert.Single(Search(engine, "needle")).FileInfo.TempFile;
            string indexFile = BinaryStringCache.GetIndexPath(cacheFile);
            DateTime textTime = File.GetLastWriteTimeUtc(cacheFile);
            DateTime indexTime = File.GetLastWriteTimeUtc(indexFile);
            System.Threading.Thread.Sleep(50);

            Assert.Single(Search(engine, "needle"));

            Assert.Equal(textTime, File.GetLastWriteTimeUtc(cacheFile));
            Assert.Equal(indexTime, File.GetLastWriteTimeUtc(indexFile));
        }

        [Fact]
        public void ChangedExtractionSettingsRebuildTheCache()
        {
            File.WriteAllBytes(binaryPath, new DataBuilder().Also(d => d.Add("find the needle", Encoding.UTF8)).ToArray());

            string cacheFile = Assert.Single(Search(CreateEngine(), "needle")).FileInfo.TempFile;
            Assert.NotNull(BinaryStringCache.TryOpen(cacheFile, new BinaryStringExtractorOptions()));

            GrepEngineBinaryStrings stricter = new(new BinaryStringExtractorOptions { MinLength = 20 });
            stricter.Initialize(GrepEngineInitParams.Default, new FileFilter(), null);

            Assert.Empty(Search(stricter, "needle"));
            Assert.Null(BinaryStringCache.TryOpen(cacheFile, new BinaryStringExtractorOptions()));
        }

        [Fact]
        public void StreamSearchFindsTextWithOffsets()
        {
            DataBuilder data = new();
            data.Binary(20);
            long offset = data.Add("inside an archive: needle", Encoding.UTF8);
            File.WriteAllBytes(binaryPath, data.ToArray());
            GrepEngineBinaryStrings engine = CreateEngine();

            using FileStream stream = File.OpenRead(binaryPath);
            List<GrepSearchResult> results = engine.Search(stream, new FileData(binaryPath), "needle",
                SearchType.PlainText, GrepSearchOption.Global, Encoding.UTF8, default);

            GrepSearchResult result = Assert.Single(results);
            Assert.Equal(offset, Assert.Single(MatchLines(result)).ByteOffset);
            Assert.Equal(binaryPath, result.FileNameDisplayed);
        }

        [Fact]
        public void CanceledSearchReturnsNoResults()
        {
            File.WriteAllBytes(binaryPath, new DataBuilder().Also(d => d.Add("find the needle", Encoding.UTF8)).ToArray());
            using PauseCancelTokenSource source = new();
            source.Cancel();

            List<GrepSearchResult> results = CreateEngine().Search(binaryPath, "needle", SearchType.PlainText,
                GrepSearchOption.Global, Encoding.UTF8, source.Token);

            Assert.Empty(results);
        }

        [Fact]
        public void MissingFileReturnsAnErrorResult()
        {
            GrepSearchResult result = Assert.Single(Search(CreateEngine(), "needle"));

            Assert.False(result.IsSuccess);
        }

        [Fact]
        public void ReplaceIsNotSupported()
        {
            Assert.True(CreateEngine().IsSearchOnly);
            Assert.Throws<NotSupportedException>(() => CreateEngine().Replace("a", "b", "x", "y",
                SearchType.PlainText, GrepSearchOption.None, Encoding.UTF8, [], default));
        }

        [Fact]
        public void FindsStringsInAManagedAssembly()
        {
            // a UTF-8 identifier in the metadata and a UTF-16 string literal in the user strings heap
            binaryPath = typeof(BinaryStringExtractor).Assembly.Location;
            GrepEngineBinaryStrings engine = CreateEngine();

            foreach (string pattern in new[] { "BinaryStringExtractorOptions", "is not an ASCII-compatible single-byte encoding" })
            {
                GrepSearchResult result = Assert.Single(Search(engine, pattern));
                GrepLine line = MatchLines(result).First();
                Assert.True(line.HasByteOffset);

                // the text can be read back at the reported offset in one of the encodings
                byte[] file = File.ReadAllBytes(binaryPath);
                string text = line.LineText.TrimEnd('\r', '\n');
                int offset = (int)line.ByteOffset;
                bool found = Encoding.UTF8.GetString(file, offset, Math.Min(Encoding.UTF8.GetByteCount(text), file.Length - offset)) == text ||
                    Encoding.Unicode.GetString(file, offset, Math.Min(text.Length * 2, file.Length - offset)) == text;
                Assert.True(found, $"'{text}' was not found at offset {offset}");
            }

            DeleteCacheFiles(Path.GetFileName(binaryPath));
        }

        [Fact]
        public void LineNumberIsStillTheCacheLineNumber()
        {
            DataBuilder data = new();
            data.Add("the first string", Encoding.UTF8);
            data.Add("the second needle", Encoding.UTF8);
            File.WriteAllBytes(binaryPath, data.ToArray());

            GrepSearchResult result = Assert.Single(Search(CreateEngine(), "needle"));

            Assert.Equal(2, Assert.Single(MatchLines(result)).LineNumber);
        }

        [Theory]
        [InlineData(0L, "00000000")]
        [InlineData(0x1A2BL, "00001A2B")]
        [InlineData(0xFFFFFFFFL, "FFFFFFFF")]
        [InlineData(0x100000000L, "0000000100000000")]
        public void ByteOffsetIsFormattedAsHex(long offset, string expected)
        {
            GrepLine line = new(1, "text", false, null) { ByteOffset = offset };

            Assert.True(line.HasByteOffset);
            Assert.Equal(expected, line.FormattedByteOffset);
        }

        [Fact]
        public void LinesHaveNoByteOffsetByDefault()
        {
            GrepLine line = new(1, "text", false, null);

            Assert.False(line.HasByteOffset);
            Assert.Equal(-1, line.ByteOffset);
        }
    }

    internal static class DataBuilderExtensions
    {
        public static T Also<T>(this T value, Action<T> action)
        {
            action(value);
            return value;
        }
    }
}
