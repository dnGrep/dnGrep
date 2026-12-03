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
    [Collection("BinaryStringSettings")]
    public sealed class GrepCoreBinaryStringsTest : IDisposable
    {
        private readonly string folder;
        private readonly string binaryPath;
        private readonly string cacheFolder;
        private readonly bool originalExtract;
        private readonly int originalCodePage;
        private readonly int originalMinNonLatin;
        private readonly long needleOffset;
        private readonly long utf16Offset;

        public GrepCoreBinaryStringsTest()
        {
            folder = Path.Combine(Path.GetTempPath(), "dnGREP-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            binaryPath = Path.Combine(folder, "coretest.dll");
            cacheFolder = Path.Combine(Utils.GetCacheFolder(), "dnGREP-BinaryStrings");
            originalExtract = GrepSettings.Instance.Get<bool>(GrepSettings.Key.ExtractBinaryStrings);
            originalCodePage = GrepSettings.Instance.Get<int>(GrepSettings.Key.BinaryStringCodePage);
            originalMinNonLatin = GrepSettings.Instance.Get<int>(GrepSettings.Key.BinaryStringMinNonLatinLength);
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

            using MemoryStream ms = new();
            ms.Write(new byte[64]);
            needleOffset = ms.Length;
            ms.Write(Encoding.UTF8.GetBytes("The needle is here"));
            ms.Write(new byte[16]);
            utf16Offset = ms.Length;
            ms.Write(Encoding.Unicode.GetBytes("Wide haystack text"));
            ms.Write(new byte[16]);
            File.WriteAllBytes(binaryPath, ms.ToArray());
        }

        public void Dispose()
        {
            GrepSettings.Instance.Set(GrepSettings.Key.ExtractBinaryStrings, originalExtract);
            GrepSettings.Instance.Set(GrepSettings.Key.BinaryStringCodePage, originalCodePage);
            GrepSettings.Instance.Set(GrepSettings.Key.BinaryStringMinNonLatinLength, originalMinNonLatin);

            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, true);
            }
            if (Directory.Exists(cacheFolder))
            {
                foreach (string file in Directory.GetFiles(cacheFolder, "coretest.dll_*"))
                {
                    File.Delete(file);
                }
            }
        }

        private List<GrepSearchResult> Search(string pattern, SearchType searchType = SearchType.PlainText, int codePage = -1)
        {
            GrepCore core = new();
            return core.Search([binaryPath], searchType, pattern, GrepSearchOption.Global, codePage);
        }

        [Fact]
        public void BinaryFileIsSearchedForStringsWhenEnabled()
        {
            GrepSettings.Instance.Set(GrepSettings.Key.ExtractBinaryStrings, true);

            GrepSearchResult result = Assert.Single(Search("needle"));

            GrepLine line = Assert.Single(result.SearchResults, l => !l.IsContext);
            Assert.True(line.HasByteOffset);
            Assert.Equal(needleOffset, line.ByteOffset);
            Assert.Equal(binaryPath, result.FileNameReal);
        }

        [Fact]
        public void Utf16StringsAreFoundWhenEnabled()
        {
            GrepSettings.Instance.Set(GrepSettings.Key.ExtractBinaryStrings, true);

            GrepSearchResult result = Assert.Single(Search("haystack"));

            GrepLine line = Assert.Single(result.SearchResults, l => !l.IsContext);
            Assert.Equal(utf16Offset, line.ByteOffset);
        }

        [Fact]
        public void RegexSearchUsesBinaryStrings()
        {
            GrepSettings.Instance.Set(GrepSettings.Key.ExtractBinaryStrings, true);

            GrepSearchResult result = Assert.Single(Search(@"nee\w+", SearchType.Regex));

            Assert.All(result.SearchResults.Where(l => !l.IsContext), l => Assert.True(l.HasByteOffset));
        }

        [Fact]
        public void RepeatedSearchesWithTheSameCoreAreConsistent()
        {
            GrepSettings.Instance.Set(GrepSettings.Key.ExtractBinaryStrings, true);
            GrepCore core = new();

            for (int i = 0; i < 3; i++)
            {
                var results = core.Search([binaryPath], SearchType.PlainText, "needle", GrepSearchOption.Global, -1);
                GrepSearchResult result = Assert.Single(results);
                Assert.Equal(needleOffset, result.SearchResults.First(l => !l.IsContext).ByteOffset);
            }
        }

        [Fact]
        public void BinaryStringsAreNotUsedWhenDisabled()
        {
            GrepSettings.Instance.Set(GrepSettings.Key.ExtractBinaryStrings, false);

            foreach (GrepSearchResult result in Search("needle"))
            {
                Assert.All(result.SearchResults, l => Assert.False(l.HasByteOffset));
            }
        }

        [Fact]
        public void ExplicitEncodingDoesNotChangeTheBinaryStringSearch()
        {
            GrepSettings.Instance.Set(GrepSettings.Key.ExtractBinaryStrings, true);

            GrepSearchResult result = Assert.Single(Search("needle", SearchType.PlainText, 1252));

            GrepLine line = Assert.Single(result.SearchResults, l => !l.IsContext);
            Assert.Equal(needleOffset, line.ByteOffset);
        }

        [Fact]
        public void ExplicitEncodingIsUsedForTextFilesWhenBinaryFilesAreSearchedForStrings()
        {
            GrepSettings.Instance.Set(GrepSettings.Key.ExtractBinaryStrings, true);
            string textPath = Path.Combine(folder, "latin1.txt");
            File.WriteAllBytes(textPath, Encoding.GetEncoding(1252).GetBytes("caf\u00E9 needle"));

            GrepCore core = new();
            var results = core.Search([binaryPath, textPath], SearchType.PlainText, "caf\u00E9 needle", GrepSearchOption.Global, 1252);

            GrepSearchResult text = Assert.Single(results);
            Assert.Equal(textPath, text.FileNameReal);
            Assert.All(text.SearchResults, l => Assert.False(l.HasByteOffset));

            results = core.Search([binaryPath, textPath], SearchType.PlainText, "needle", GrepSearchOption.Global, 1252);

            Assert.Equal(2, results.Count);
            GrepSearchResult binary = Assert.Single(results, r => r.FileNameReal == binaryPath);
            Assert.All(binary.SearchResults.Where(l => !l.IsContext), l => Assert.True(l.HasByteOffset));
            text = Assert.Single(results, r => r.FileNameReal == textPath);
            Assert.All(text.SearchResults, l => Assert.False(l.HasByteOffset));
        }

        [Fact]
        public void HexSearchIsNotRedirectedToBinaryStrings()
        {
            GrepSettings.Instance.Set(GrepSettings.Key.ExtractBinaryStrings, true);

            GrepSearchResult result = Assert.Single(Search("6E 65 65 64 6C 65", SearchType.Hex));

            Assert.All(result.SearchResults, l => Assert.False(l.HasByteOffset));
        }

        private string WriteCp1251File(string text)
        {
            string path = Path.Combine(folder, "cyrillic.dll");
            using MemoryStream ms = new();
            ms.Write(new byte[32]);
            ms.Write(Encoding.GetEncoding(1251).GetBytes(text));
            ms.Write(new byte[16]);
            File.WriteAllBytes(path, ms.ToArray());
            return path;
        }

        [Fact]
        public void ShortNonLatinStringsNeedTheConfiguredMinimumLength()
        {
            GrepSettings.Instance.Set(GrepSettings.Key.ExtractBinaryStrings, true);
            GrepSettings.Instance.Set(GrepSettings.Key.BinaryStringCodePage, 1251);
            string path = WriteCp1251File("Привет мир");
            GrepCore core = new();

            GrepSettings.Instance.Set(GrepSettings.Key.BinaryStringMinNonLatinLength, 20);
            Assert.DoesNotContain(core.Search([path], SearchType.PlainText, "Привет", GrepSearchOption.Global, -1), r => r.IsSuccess);

            GrepSettings.Instance.Set(GrepSettings.Key.BinaryStringMinNonLatinLength, 8);
            var results = core.Search([path], SearchType.PlainText, "Привет", GrepSearchOption.Global, -1);
            Assert.Single(results, r => r.IsSuccess);
        }

        [Fact]
        public void ConfiguredCodePageFindsAnsiStrings()
        {
            GrepSettings.Instance.Set(GrepSettings.Key.ExtractBinaryStrings, true);
            GrepSettings.Instance.Set(GrepSettings.Key.BinaryStringCodePage, 1251);
            string path = WriteCp1251File("Привет, это строка в кодировке Windows-1251");

            GrepCore core = new();
            var results = core.Search([path], SearchType.PlainText, "строка", GrepSearchOption.Global, -1);

            GrepSearchResult result = Assert.Single(results);
            GrepLine line = Assert.Single(result.SearchResults, l => !l.IsContext);
            Assert.Equal(32, line.ByteOffset);
        }

        [Fact]
        public void AnsiStringsAreNotFoundWithoutACodePage()
        {
            GrepSettings.Instance.Set(GrepSettings.Key.ExtractBinaryStrings, true);
            GrepSettings.Instance.Set(GrepSettings.Key.BinaryStringCodePage, -1);
            string path = WriteCp1251File("Привет, это строка в кодировке Windows-1251");

            GrepCore core = new();
            var results = core.Search([path], SearchType.PlainText, "строка", GrepSearchOption.Global, -1);

            Assert.DoesNotContain(results, r => r.IsSuccess);
        }

        [Fact]
        public void TextFilesAreStillSearchedAsText()
        {
            GrepSettings.Instance.Set(GrepSettings.Key.ExtractBinaryStrings, true);
            string textPath = Path.Combine(folder, "plain.txt");
            File.WriteAllText(textPath, "line one\r\nthe needle line\r\nline three\r\n");

            GrepCore core = new();
            var results = core.Search([textPath], SearchType.PlainText, "needle", GrepSearchOption.Global, -1);

            GrepSearchResult result = Assert.Single(results);
            GrepLine line = Assert.Single(result.SearchResults, l => !l.IsContext);
            Assert.False(line.HasByteOffset);
            Assert.Equal(2, line.LineNumber);
        }
    }
}
