using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using dnGREP.Common;
using dnGREP.Engines;
using Xunit;

namespace Tests
{
    [Collection("BinaryStringSettings")]
    public sealed class GrepCoreBinaryStringsArchiveTest : IDisposable
    {
        private readonly string folder;
        private readonly string zipPath;
        private readonly string cacheFolder;
        private readonly bool originalExtract;
        private readonly bool originalExpand;
        private readonly long needleOffset;
        private readonly long utf16Offset;

        public GrepCoreBinaryStringsArchiveTest()
        {
            folder = Path.Combine(Path.GetTempPath(), "dnGREP-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            zipPath = Path.Combine(folder, "archivetest.zip");
            cacheFolder = Path.Combine(Utils.GetCacheFolder(), "dnGREP-BinaryStrings");
            originalExtract = GrepSettings.Instance.Get<bool>(GrepSettings.Key.ExtractBinaryStrings);
            originalExpand = GrepSettings.Instance.Get<bool>(GrepSettings.Key.ExpandResults);
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

            using MemoryStream ms = new();
            ms.Write(new byte[64]);
            needleOffset = ms.Length;
            ms.Write(Encoding.UTF8.GetBytes("The archived needle is here"));
            ms.Write(new byte[16]);
            utf16Offset = ms.Length;
            ms.Write(Encoding.Unicode.GetBytes("Wide archived haystack"));
            ms.Write(new byte[16]);

            using ZipArchive zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
            ZipArchiveEntry dll = zip.CreateEntry("bin/archivedlib.dll");
            using (Stream stream = dll.Open())
            {
                stream.Write(ms.ToArray());
            }
            ZipArchiveEntry text = zip.CreateEntry("readme.txt");
            using (StreamWriter writer = new(text.Open(), new UTF8Encoding(false)))
            {
                writer.WriteLine("A text file with a needle in it");
            }
        }

        public void Dispose()
        {
            GrepSettings.Instance.Set(GrepSettings.Key.ExtractBinaryStrings, originalExtract);
            GrepSettings.Instance.Set(GrepSettings.Key.ExpandResults, originalExpand);

            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, true);
            }
            if (Directory.Exists(cacheFolder))
            {
                foreach (string file in Directory.GetFiles(cacheFolder, "archivedlib.dll_*"))
                {
                    File.Delete(file);
                }
            }
        }

        private List<GrepSearchResult> Search(string pattern, bool includeBinary = true, int codePage = -1)
        {
            GrepCore core = new()
            {
                FileFilter = new(folder, "*.*", string.Empty, false, false, false, true, -1, true,
                    includeBinary, true, false, 0, 0, FileDateFilter.None, null, null)
            };
            return core.Search([zipPath], SearchType.PlainText, pattern, GrepSearchOption.Global, codePage);
        }

        private static GrepSearchResult Dll(List<GrepSearchResult> results) =>
            Assert.Single(results, r => r.FileNameDisplayed.EndsWith("archivedlib.dll", StringComparison.Ordinal));

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void BinaryFileInAnArchiveIsSearchedForStrings(bool expandResults)
        {
            GrepSettings.Instance.Set(GrepSettings.Key.ExtractBinaryStrings, true);
            GrepSettings.Instance.Set(GrepSettings.Key.ExpandResults, expandResults);

            GrepSearchResult result = Dll(Search("needle"));

            GrepLine line = Assert.Single(result.SearchResults, l => !l.IsContext);
            Assert.True(line.HasByteOffset);
            Assert.Equal(needleOffset, line.ByteOffset);
            Assert.Contains(ArchiveDirectory.ArchiveSeparator, result.FileNameDisplayed, StringComparison.Ordinal);
            Assert.False(string.IsNullOrEmpty(result.FileInfo.TempFile));
        }

        [Fact]
        public void ExplicitEncodingDoesNotChangeTheSearchOfABinaryFileInAnArchive()
        {
            GrepSettings.Instance.Set(GrepSettings.Key.ExtractBinaryStrings, true);

            GrepSearchResult result = Dll(Search("needle", codePage: 1252));

            GrepLine line = Assert.Single(result.SearchResults, l => !l.IsContext);
            Assert.Equal(needleOffset, line.ByteOffset);
        }

        [Fact]
        public void Utf16StringsInAnArchiveAreFound()
        {
            GrepSettings.Instance.Set(GrepSettings.Key.ExtractBinaryStrings, true);

            GrepSearchResult result = Dll(Search("haystack"));

            GrepLine line = Assert.Single(result.SearchResults, l => !l.IsContext);
            Assert.Equal(utf16Offset, line.ByteOffset);
        }

        [Fact]
        public void TextFileInTheArchiveIsStillSearchedAsText()
        {
            GrepSettings.Instance.Set(GrepSettings.Key.ExtractBinaryStrings, true);
            GrepSettings.Instance.Set(GrepSettings.Key.ExpandResults, true);

            var results = Search("needle");

            GrepSearchResult readme = Assert.Single(results, r => r.FileNameDisplayed.EndsWith("readme.txt", StringComparison.Ordinal));
            Assert.All(readme.SearchResults, l => Assert.False(l.HasByteOffset));
            Assert.Equal(2, results.Count);
        }

        [Fact]
        public void BinaryFileInAnArchiveHasNoByteOffsetWhenDisabled()
        {
            GrepSettings.Instance.Set(GrepSettings.Key.ExtractBinaryStrings, false);
            GrepSettings.Instance.Set(GrepSettings.Key.ExpandResults, true);

            var results = Search("needle");

            GrepSearchResult dll = Dll(results);
            Assert.All(dll.SearchResults, l => Assert.False(l.HasByteOffset));
        }

        [Fact]
        public void BinaryFileInAnArchiveIsSkippedWithoutIncludeBinary()
        {
            GrepSettings.Instance.Set(GrepSettings.Key.ExtractBinaryStrings, true);

            var results = Search("needle", includeBinary: false);

            Assert.DoesNotContain(results, r => r.FileNameDisplayed.EndsWith("archivedlib.dll", StringComparison.Ordinal));
        }

        [Fact]
        public void RepeatedSearchesOfTheArchiveAreConsistent()
        {
            GrepSettings.Instance.Set(GrepSettings.Key.ExtractBinaryStrings, true);

            for (int i = 0; i < 3; i++)
            {
                GrepSearchResult result = Dll(Search("needle"));
                GrepLine line = Assert.Single(result.SearchResults, l => !l.IsContext);
                Assert.Equal(needleOffset, line.ByteOffset);
            }
        }
    }
}
