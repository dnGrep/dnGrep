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
    public class BinaryStringExtractorTest
    {
        static BinaryStringExtractorTest()
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        }

        private static readonly byte[] Gap = [0x00, 0x00, 0x00, 0x00];

        /// <summary>
        /// Builds binary data from strings in different encodings separated by non-text bytes
        /// </summary>
        private sealed class DataBuilder
        {
            private readonly MemoryStream ms = new();

            public long Position => ms.Length;

            public DataBuilder Pad(int count)
            {
                ms.Write(new byte[count]);
                return this;
            }

            public DataBuilder Bytes(params byte[] bytes)
            {
                ms.Write(bytes);
                return this;
            }

            public long Add(string text, Encoding encoding, bool gapAfter = true)
            {
                long offset = ms.Length;
                ms.Write(encoding.GetBytes(text));
                if (gapAfter)
                {
                    ms.Write(Gap);
                }
                return offset;
            }

            public DataBuilder With(string text, Encoding encoding, bool gapAfter = true)
            {
                Add(text, encoding, gapAfter);
                return this;
            }

            public byte[] ToArray() => ms.ToArray();
        }

        private static List<ExtractedString> Extract(byte[] data, BinaryStringExtractorOptions? options = null)
        {
            BinaryStringExtractor extractor = new(options ?? new BinaryStringExtractorOptions());
            using MemoryStream stream = new(data);
            return [.. extractor.Extract(stream)];
        }

        private static string DecodeAt(byte[] data, ExtractedString s)
        {
            Encoding encoding = s.TextEncoding switch
            {
                BinaryStringEncoding.Utf8 => Encoding.UTF8,
                BinaryStringEncoding.Utf16LE => Encoding.Unicode,
                BinaryStringEncoding.Utf16BE => Encoding.BigEndianUnicode,
                _ => Encoding.GetEncoding(1252),
            };
            return encoding.GetString(data, (int)s.Offset, s.ByteLength);
        }

        #region ASCII and UTF-8

        [Fact]
        public void FindsAsciiStringWithOffset()
        {
            DataBuilder builder = new();
            builder.Bytes(0x01, 0x02, 0x03);
            long offset = builder.Add("Hello, world", Encoding.ASCII);

            var results = Extract(builder.ToArray());

            var s = Assert.Single(results);
            Assert.Equal("Hello, world", s.Text);
            Assert.Equal(offset, s.Offset);
            Assert.Equal(12, s.ByteLength);
            Assert.Equal(BinaryStringEncoding.Utf8, s.TextEncoding);
        }

        [Fact]
        public void IgnoresStringsShorterThanMinimum()
        {
            byte[] data = new DataBuilder().With("abcd", Encoding.ASCII).With("wxyz1", Encoding.ASCII).ToArray();

            var defaultResults = Extract(data);
            var shortResults = Extract(data, new BinaryStringExtractorOptions { MinLength = 4 });

            Assert.Equal(["wxyz1"], defaultResults.Select(r => r.Text));
            Assert.Equal(["abcd", "wxyz1"], shortResults.Select(r => r.Text));
        }

        [Fact]
        public void TrimsWhitespaceAndAdjustsOffset()
        {
            DataBuilder builder = new();
            builder.Bytes(0x01);
            long offset = builder.Add(" \t Hello World \r\n", Encoding.ASCII);

            var s = Assert.Single(Extract(builder.ToArray()));

            Assert.Equal("Hello World", s.Text);
            Assert.Equal(offset + 3, s.Offset);
            Assert.Equal(11, s.ByteLength);
        }

        [Fact]
        public void IgnoresStringsWithoutLettersOrDigits()
        {
            byte[] data = new DataBuilder().With("!@#$%^&*()", Encoding.ASCII).ToArray();

            Assert.Empty(Extract(data));
        }

        [Fact]
        public void FindsUtf8StringWithNonAsciiCharacters()
        {
            const string text = "Grüße aus München";
            DataBuilder builder = new();
            builder.Bytes(0x01, 0x02);
            long offset = builder.Add(text, Encoding.UTF8);

            var s = Assert.Single(Extract(builder.ToArray()));

            Assert.Equal(text, s.Text);
            Assert.Equal(offset, s.Offset);
            Assert.Equal(Encoding.UTF8.GetByteCount(text), s.ByteLength);
            Assert.Equal(BinaryStringEncoding.Utf8, s.TextEncoding);
        }

        [Fact]
        public void ControlCharactersEndAString()
        {
            byte[] data = new DataBuilder()
                .With("first string", Encoding.ASCII, gapAfter: false)
                .Bytes(0x07)
                .With("second string", Encoding.ASCII)
                .ToArray();

            var results = Extract(data);

            Assert.Equal(["first string", "second string"], results.Select(r => r.Text));
        }

        #endregion

        #region UTF-16

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        public void FindsUtf16LittleEndianAtAnyAlignment(int pad)
        {
            DataBuilder builder = new();
            builder.Pad(pad);
            long offset = builder.Add("Hello World", Encoding.Unicode);

            var s = Assert.Single(Extract(builder.ToArray()));

            Assert.Equal("Hello World", s.Text);
            Assert.Equal(offset, s.Offset);
            Assert.Equal(22, s.ByteLength);
            Assert.Equal(BinaryStringEncoding.Utf16LE, s.TextEncoding);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        public void FindsUtf16BigEndianAtAnyAlignment(int pad)
        {
            const string text = "Здравствуй, мир";
            DataBuilder builder = new();
            builder.Pad(pad);
            long offset = builder.Add(text, Encoding.BigEndianUnicode);

            var s = Assert.Single(Extract(builder.ToArray()));

            Assert.Equal(text, s.Text);
            Assert.Equal(offset, s.Offset);
            Assert.Equal(text.Length * 2, s.ByteLength);
            Assert.Equal(BinaryStringEncoding.Utf16BE, s.TextEncoding);
        }

        [Fact]
        public void AsciiIsNotAlsoReportedAsUtf16()
        {
            byte[] data = new DataBuilder()
                .With("This is a longer ASCII string that could be misread as UTF-16", Encoding.ASCII)
                .ToArray();

            var s = Assert.Single(Extract(data));

            Assert.Equal(BinaryStringEncoding.Utf8, s.TextEncoding);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void FindsUtf16CyrillicWithCorrectByteOrder(bool littleEndian)
        {
            const string text = "Привет, мир! Это тест";
            Encoding encoding = littleEndian ? Encoding.Unicode : Encoding.BigEndianUnicode;
            DataBuilder builder = new();
            builder.Pad(2);
            long offset = builder.Add(text, encoding);

            var s = Assert.Single(Extract(builder.ToArray()));

            Assert.Equal(text, s.Text);
            Assert.Equal(offset, s.Offset);
            Assert.Equal(littleEndian ? BinaryStringEncoding.Utf16LE : BinaryStringEncoding.Utf16BE, s.TextEncoding);
        }

        [Fact]
        public void NonLatinUtf16NeedsLongerStrings()
        {
            const string longText = "日本語のテキストを検索します";   // 14 characters
            const string shortText = "日本語のテキスト";             // 8 characters
            byte[] data = new DataBuilder()
                .With(longText, Encoding.Unicode)
                .With(shortText, Encoding.Unicode)
                .ToArray();

            var defaultResults = Extract(data);
            var relaxed = Extract(data, new BinaryStringExtractorOptions { MinNonLatinLength = 5 });

            Assert.Equal([longText], defaultResults.Select(r => r.Text));
            Assert.Equal([longText, shortText], relaxed.Select(r => r.Text));
        }

        [Fact]
        public void FindsUtf16SurrogatePairs()
        {
            const string text = "Smile 😀 and more";
            DataBuilder builder = new();
            builder.Pad(1);
            long offset = builder.Add(text, Encoding.Unicode);

            var s = Assert.Single(Extract(builder.ToArray()));

            Assert.Equal(text, s.Text);
            Assert.Equal(offset, s.Offset);
            Assert.Equal(text.Length * 2, s.ByteLength);
        }

        [Fact]
        public void Utf16CanBeDisabled()
        {
            byte[] data = new DataBuilder().With("Hello World", Encoding.Unicode).ToArray();

            Assert.Empty(Extract(data, new BinaryStringExtractorOptions { IncludeUtf16 = false }));
        }

        #endregion

        #region Mixed content

        [Fact]
        public void FindsDifferentEncodingsInOneFile()
        {
            DataBuilder builder = new();
            builder.Bytes(0x4D, 0x5A, 0x90, 0x00, 0x03);
            long utf8 = builder.Add("An ASCII string", Encoding.ASCII);
            long utf16 = builder.Add("A UTF-16 string", Encoding.Unicode);
            builder.Pad(1);
            long utf16be = builder.Add("Большая строка", Encoding.BigEndianUnicode);
            long utf8b = builder.Add("Ünïcödé in UTF-8", Encoding.UTF8);

            var results = Extract(builder.ToArray());

            Assert.Equal(
                [
                    ("An ASCII string", utf8, BinaryStringEncoding.Utf8),
                    ("A UTF-16 string", utf16, BinaryStringEncoding.Utf16LE),
                    ("Большая строка", utf16be, BinaryStringEncoding.Utf16BE),
                    ("Ünïcödé in UTF-8", utf8b, BinaryStringEncoding.Utf8),
                ],
                results.Select(r => (r.Text, r.Offset, r.TextEncoding)));
        }

        [Fact]
        public void PureBinaryDataIsDiscarded()
        {
            // control characters only
            byte[] allowed = [.. Enumerable.Range(0, 32).Where(b => b != 9 && b != 10 && b != 13).Select(b => (byte)b)];
            Random random = new(1234);
            byte[] data = new byte[8192];
            for (int i = 0; i < data.Length; i++)
            {
                data[i] = allowed[random.Next(allowed.Length)];
            }

            Assert.Empty(Extract(data));
        }

        [Fact]
        public void EmptyAndTinyInputsReturnNothing()
        {
            Assert.Empty(Extract([]));
            Assert.Empty(Extract([0x41]));
            Assert.Empty(Extract([0x41, 0x00, 0x42]));
        }

        [Fact]
        public void SpanOverloadMatchesStreamOverload()
        {
            byte[] data = new DataBuilder()
                .With("An ASCII string", Encoding.ASCII)
                .With("A UTF-16 string", Encoding.Unicode)
                .ToArray();

            var fromSpan = new BinaryStringExtractor().Extract(data.AsSpan());

            Assert.Equal(Extract(data), fromSpan);
            Assert.Equal(2, fromSpan.Count);
        }

        #endregion

        #region Line breaks

        [Fact]
        public void KeepsEmbeddedLineBreaksInUtf16()
        {
            // like an RT_STRING resource: a length word, then the text without a terminator
            const string text = "Line one\r\nLine two\r\n";
            DataBuilder builder = new();
            builder.Bytes(0x14, 0x00);
            long offset = builder.Add(text, Encoding.Unicode);
            byte[] data = builder.ToArray();

            var s = Assert.Single(Extract(data));

            Assert.Equal("Line one\r\nLine two", s.Text);
            Assert.Equal(offset, s.Offset);

            int second = s.Text.IndexOf("Line two", StringComparison.Ordinal);
            long secondOffset = s.GetByteOffset(second);
            Assert.Equal("Line two", Encoding.Unicode.GetString(data, (int)secondOffset, 16));
        }

        [Fact]
        public void KeepsEmbeddedLineBreaksInUtf8()
        {
            const string text = "first line\nsecond line\r\nthird line";
            DataBuilder builder = new();
            builder.Bytes(0x01);
            long offset = builder.Add(text, Encoding.UTF8);
            byte[] data = builder.ToArray();

            var s = Assert.Single(Extract(data));

            Assert.Equal(text, s.Text);
            Assert.Equal(offset, s.Offset);
        }

        [Theory]
        [InlineData(BinaryStringEncoding.Utf8)]
        [InlineData(BinaryStringEncoding.Utf16LE)]
        [InlineData(BinaryStringEncoding.Utf16BE)]
        public void GetByteOffsetMatchesTheSourceBytes(BinaryStringEncoding kind)
        {
            Encoding encoding = kind switch
            {
                BinaryStringEncoding.Utf8 => Encoding.UTF8,
                BinaryStringEncoding.Utf16LE => Encoding.Unicode,
                _ => Encoding.BigEndianUnicode,
            };
            const string text = "Grüße\nMünchen city\r\nÅngström 😀 end";
            DataBuilder builder = new();
            builder.Pad(3);
            builder.Add(text, encoding);
            byte[] data = builder.ToArray();

            var s = Assert.Single(Extract(data));
            Assert.Equal(kind, s.TextEncoding);
            Assert.Equal(text, s.Text);

            foreach (string word in new[] { "München", "Ångström", "end" })
            {
                int index = s.Text.IndexOf(word, StringComparison.Ordinal);
                long offset = s.GetByteOffset(index);
                int byteCount = encoding.GetByteCount(word);
                Assert.Equal(word, encoding.GetString(data, (int)offset, byteCount));
            }

            Assert.Equal(s.Offset, s.GetByteOffset(0));
            Assert.Equal(s.EndOffset, s.GetByteOffset(s.Text.Length));
        }

        #endregion

        #region Long strings and chunking

        [Fact]
        public void SplitsStringsLongerThanMaximum()
        {
            string text = string.Concat(Enumerable.Repeat("0123456789", 10)); // 100 chars
            byte[] data = new DataBuilder().With(text, Encoding.ASCII).ToArray();

            var results = Extract(data, new BinaryStringExtractorOptions { MaxLength = 40 });

            Assert.Equal([40, 40, 20], results.Select(r => r.Text.Length));
            Assert.Equal(text, string.Concat(results.Select(r => r.Text)));
            Assert.Equal([0L, 40L, 80L], results.Select(r => r.Offset));
        }

        [Theory]
        [InlineData(16)]
        [InlineData(17)]
        [InlineData(31)]
        [InlineData(64)]
        [InlineData(100)]
        [InlineData(1000)]
        public void ChunkSizeDoesNotChangeTheResults(int chunkSize)
        {
            DataBuilder builder = new();
            builder.Bytes(0x01, 0x02, 0x03);
            builder.Add("An ASCII string", Encoding.ASCII);
            builder.Add("A UTF-16 string", Encoding.Unicode);
            builder.Pad(1);
            builder.Add("A big endian string", Encoding.BigEndianUnicode);
            builder.Add("Ünïcödé in UTF-8", Encoding.UTF8);
            builder.Add(string.Concat(Enumerable.Repeat("a long string ", 30)), Encoding.ASCII);
            builder.Add(string.Concat(Enumerable.Repeat("a long utf-16 string ", 20)), Encoding.Unicode);
            builder.Add("日本語のテキストを検索します", Encoding.BigEndianUnicode);
            builder.Add("Smile 😀 and more", Encoding.Unicode);
            builder.Add("short", Encoding.ASCII);
            builder.Add("trailing string at end", Encoding.ASCII, gapAfter: false);
            byte[] data = builder.ToArray();

            BinaryStringExtractorOptions whole = new() { MaxLength = 200, ChunkSize = 1 << 20 };
            BinaryStringExtractorOptions chunked = new() { MaxLength = 200, ChunkSize = chunkSize };

            var expected = Extract(data, whole);
            var actual = Extract(data, chunked);

            Assert.True(expected.Count >= 10);
            Assert.Equal(expected, actual);
        }

        [Fact]
        public void OffsetsStartAtTheStreamPosition()
        {
            byte[] data = new DataBuilder().Pad(10).With("Hello World", Encoding.ASCII).ToArray();
            using MemoryStream stream = new(data) { Position = 4 };

            var s = Assert.Single(new BinaryStringExtractor().Extract(stream));

            Assert.Equal(10, s.Offset);
        }

        [Fact]
        public void StopsWhenCancelled()
        {
            byte[] data = new DataBuilder().With("Hello World", Encoding.ASCII).ToArray();
            using PauseCancelTokenSource source = new();
            source.Cancel();
            using MemoryStream stream = new(data);

            Assert.Throws<OperationCanceledException>(() =>
                new BinaryStringExtractor().Extract(stream, source.Token).ToList());
        }

        #endregion

        #region Code page

        [Fact]
        public void FindsCodePageStringsWhenEnabled()
        {
            const string text = "Café au lait – menu";
            Encoding cp1252 = Encoding.GetEncoding(1252);
            DataBuilder builder = new();
            builder.Bytes(0x01);
            long offset = builder.Add(text, cp1252);
            byte[] data = builder.ToArray();

            var withCodePage = Extract(data, new BinaryStringExtractorOptions { CodePage = 1252 });
            var without = Extract(data);

            var s = Assert.Single(withCodePage);
            Assert.Equal(text, s.Text);
            Assert.Equal(offset, s.Offset);
            Assert.Equal(BinaryStringEncoding.CodePage, s.TextEncoding);
            Assert.DoesNotContain(without, r => r.TextEncoding == BinaryStringEncoding.CodePage);
        }

        [Fact]
        public void ValidUtf8IsNotReportedAsCodePage()
        {
            byte[] data = new DataBuilder().With("Grüße aus München", Encoding.UTF8).ToArray();

            var s = Assert.Single(Extract(data, new BinaryStringExtractorOptions { CodePage = 1252 }));

            Assert.Equal(BinaryStringEncoding.Utf8, s.TextEncoding);
        }

        [Fact]
        public void RejectsMultiByteCodePage()
        {
            Assert.Throws<ArgumentException>(() => new BinaryStringExtractor(new BinaryStringExtractorOptions { CodePage = 932 }));
        }

        [Theory]
        [InlineData(1251, "Привет, это строка в кодировке Windows-1251")]
        [InlineData(1251, "ЭТО СТРОКА ТОЛЬКО ИЗ ПРОПИСНЫХ БУКВ")]
        [InlineData(1253, "Αυτό είναι ένα ελληνικό κείμενο")]
        [InlineData(1255, "זוהי מחרוזת בעברית לבדיקה")]
        public void FindsNonLatinCodePageStrings(int codePage, string text)
        {
            DataBuilder builder = new();
            builder.Bytes(0x01);
            long offset = builder.Add(text, Encoding.GetEncoding(codePage));

            var s = Assert.Single(Extract(builder.ToArray(), new BinaryStringExtractorOptions { CodePage = codePage }));

            Assert.Equal(text, s.Text);
            Assert.Equal(offset, s.Offset);
            Assert.Equal(BinaryStringEncoding.CodePage, s.TextEncoding);
        }

        [Fact]
        public void RandomDataIsNotReportedAsNonLatinCodePageText()
        {
            Random random = new(12345);
            byte[] data = new byte[200_000];
            random.NextBytes(data);

            var strings = Extract(data, new BinaryStringExtractorOptions { CodePage = 1251 });

            // runs that are mostly high bytes must look like prose; runs with a few high bytes among ASCII are allowed
            var highDominant = strings.Where(s => s.TextEncoding == BinaryStringEncoding.CodePage &&
                s.Text.Count(c => c >= 0x80) * 2 > s.Text.Length).ToList();
            Assert.True(highDominant.Count <= 40, $"{highDominant.Count} strings found in random data: " +
                string.Join(" | ", highDominant.Take(8).Select(s => s.Text)));
        }

        #endregion

        #region Real binary

        [Fact]
        public void ExtractsStringsFromAManagedAssembly()
        {
            byte[] data = File.ReadAllBytes(typeof(BinaryStringExtractor).Assembly.Location);

            var results = Extract(data);

            // type names are in the UTF-8 metadata heap, string literals in the UTF-16 user string heap
            Assert.Contains(results, r => r.TextEncoding == BinaryStringEncoding.Utf8 &&
                r.Text.Equals(nameof(BinaryStringExtractor), StringComparison.Ordinal));
            Assert.Contains(results, r => r.TextEncoding == BinaryStringEncoding.Utf16LE &&
                r.Text.Contains("is not an ASCII-compatible single-byte encoding", StringComparison.Ordinal));

            long previousEnd = 0;
            foreach (ExtractedString s in results)
            {
                Assert.True(s.Offset >= previousEnd, $"Overlap at {s.Offset}: {s.Text}");
                Assert.Equal(s.Text, DecodeAt(data, s));
                previousEnd = s.EndOffset;
            }
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        public void StringsLongerThanTheChunkAreNotSplit(int pad)
        {
            const string text = "Smile 😀 and more";
            DataBuilder builder = new();
            builder.Pad(pad);
            long offset = builder.Add(text, Encoding.Unicode);
            byte[] data = builder.ToArray();

            for (int size = 16; size <= 40; size++)
            {
                var s = Assert.Single(Extract(data, new BinaryStringExtractorOptions { ChunkSize = size }));

                Assert.Equal(text, s.Text);
                Assert.Equal(offset, s.Offset);
                Assert.Equal(BinaryStringEncoding.Utf16LE, s.TextEncoding);
            }
        }

        [Theory]
        [InlineData(257)]
        [InlineData(1021)]
        [InlineData(4099)]
        [InlineData(5003)]
        [InlineData(8192)]
        [InlineData(30011)]
        [InlineData(65536)]
        public void ChunkedExtractionOfAManagedAssemblyMatchesWholeFile(int chunkSize)
        {
            byte[] data = File.ReadAllBytes(typeof(BinaryStringExtractor).Assembly.Location);

            var whole = Extract(data);
            var chunked = Extract(data, new BinaryStringExtractorOptions { ChunkSize = chunkSize });

            string Describe(List<ExtractedString> list, int index) =>
                string.Join(" | ", list.Skip(Math.Max(0, index - 1)).Take(3).Select(s => $"{s.Offset}+{s.ByteLength} {s.TextEncoding}"));

            for (int i = 0; i < Math.Min(whole.Count, chunked.Count); i++)
            {
                Assert.True(whole[i] == chunked[i], $"First difference at index {i}: whole [{Describe(whole, i)}] chunked [{Describe(chunked, i)}]");
            }
            Assert.Equal(whole.Count, chunked.Count);
        }

        #endregion

        #region Control character padding

        [Theory]
        [InlineData(false, 1024, "Привет Мир!\rHello World!")]
        [InlineData(false, 1025, "Привет Мир!\rHello World!")]
        [InlineData(true, 1024, "Привет Мир!\rHello World!")]
        [InlineData(true, 1025, "Привет Мир!\rHello World!")]
        [InlineData(false, 1024, "Hello World!\rПривет Мир!")]
        [InlineData(false, 1025, "Hello World!\rПривет Мир!")]
        [InlineData(true, 1024, "Hello World!\rПривет Мир!")]
        [InlineData(true, 1025, "Hello World!\rПривет Мир!")]
        public void FindsUtf16TextBetweenControlCharacters(bool bigEndian, int paddingLength, string text)
        {
            // control bytes pair up into valid characters, so the padding looks like text in UTF-16
            Random random = new(paddingLength);
            byte[] Padding() => Enumerable.Range(0, paddingLength).Select(_ => (byte)random.Next(1, 0x20)).ToArray();

            Encoding encoding = bigEndian ? Encoding.BigEndianUnicode : Encoding.Unicode;
            byte[] textBytes = [0x11, .. encoding.GetBytes(text), 0x1b];
            byte[] data = [.. Padding(), .. textBytes, .. Padding()];

            var results = Extract(data);

            var found = Assert.Single(results);
            // the control byte after the text and the padding byte next to it can form one more valid character
            Assert.StartsWith(text, found.Text, StringComparison.Ordinal);
            Assert.True(found.Text.Length <= text.Length + 1, found.Text);
            Assert.Equal(bigEndian ? BinaryStringEncoding.Utf16BE : BinaryStringEncoding.Utf16LE, found.TextEncoding);
            Assert.Equal(paddingLength + 1, found.Offset);
        }

        [Theory]
        [InlineData(1252, true)]
        [InlineData(1251, true)]
        [InlineData(1253, true)]
        [InlineData(437, true)]
        [InlineData(28591, true)]
        [InlineData(37, false)]
        [InlineData(500, false)]
        [InlineData(1047, false)]
        [InlineData(1140, false)]
        [InlineData(65001, false)]
        public void OnlyAsciiCompatibleSingleByteCodePagesAreSupported(int codePage, bool expected)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            Assert.Equal(expected, BinaryStringExtractor.IsSupportedCodePage(Encoding.GetEncoding(codePage)));
        }

        #endregion
    }
}
