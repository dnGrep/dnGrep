using System;
using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;
using dnGREP.Common;
using dnGREP.WPF;
using UtfUnknown;
using Xunit;

namespace Tests
{
    [CollectionDefinition("EncodingDetectionSettings", DisableParallelization = true)]
    public sealed class EncodingDetectionSettingsCollection;

    [Collection("EncodingDetectionSettings")]
    public sealed class EncodingDetectionTest : IDisposable
    {
        // larger than the 1 MB the detector inspects
        private const int LargeSize = 1536 * 1024;

        private readonly string tempFolder = Path.Combine(Path.GetTempPath(), "dnGREP-enc-" + Guid.NewGuid().ToString("N"));
        private readonly int originalThreshold;
        private readonly bool originalFallbackToWindowsDefault;
        private readonly int originalFallbackCodePage;

        public EncodingDetectionTest()
        {
            originalThreshold = GrepSettings.Instance.Get<int>(GrepSettings.Key.EncodingDetectionConfidenceThreshold);
            originalFallbackToWindowsDefault = GrepSettings.Instance.Get<bool>(GrepSettings.Key.EncodingDetectionFallbackToWindowsDefault);
            originalFallbackCodePage = GrepSettings.Instance.Get<int>(GrepSettings.Key.EncodingDetectionFallbackCodePage);
            GrepSettings.Instance.Set(GrepSettings.Key.EncodingDetectionConfidenceThreshold, 60);
            GrepSettings.Instance.Set(GrepSettings.Key.EncodingDetectionFallbackToWindowsDefault, true);
            GrepSettings.Instance.Set(GrepSettings.Key.EncodingDetectionFallbackCodePage, -1);
            Directory.CreateDirectory(tempFolder);
        }

        public void Dispose()
        {
            GrepSettings.Instance.Set(GrepSettings.Key.EncodingDetectionConfidenceThreshold, originalThreshold);
            GrepSettings.Instance.Set(GrepSettings.Key.EncodingDetectionFallbackToWindowsDefault, originalFallbackToWindowsDefault);
            GrepSettings.Instance.Set(GrepSettings.Key.EncodingDetectionFallbackCodePage, originalFallbackCodePage);
            Directory.Delete(tempFolder, true);
        }

        private string WriteFile(byte[] bytes)
        {
            string path = Path.Combine(tempFolder, Guid.NewGuid().ToString("N") + ".txt");
            File.WriteAllBytes(path, bytes);
            return path;
        }

        private static byte[] AsciiBytes(int size)
        {
            const string line = "The quick brown fox jumps over the lazy dog 0123456789\r\n";
            StringBuilder sb = new(size + line.Length);
            while (sb.Length < size)
                sb.Append(line);
            return Encoding.ASCII.GetBytes(sb.ToString(0, size));
        }

        private static byte[] Utf8Text(int repeat) =>
            Encoding.UTF8.GetBytes(string.Concat(System.Linq.Enumerable.Repeat("caf\u00E9 na\u00EFve \u4E2D\u6587 text\r\n", repeat)));

        private static byte[] Concat(byte[] first, byte[] second)
        {
            byte[] all = new byte[first.Length + second.Length];
            first.CopyTo(all, 0);
            second.CopyTo(all, first.Length);
            return all;
        }

        [Fact]
        public void ConfidenceThresholdDefaultsTo60Percent()
        {
            FieldInfo field = typeof(GrepSettings.Key).GetField(nameof(GrepSettings.Key.EncodingDetectionConfidenceThreshold))!;

            Assert.Equal(60, field.GetCustomAttribute<DefaultValueAttribute>()?.Value);
        }

        [Theory]
        [InlineData(1251)]
        [InlineData(1252)]
        public void ConfidenceThresholdControlsDetectedEncoding(int codePage)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            string text = codePage == 1251 ?
                "\u041f\u0440\u0438\u0432\u0435\u0442 \u043c\u0438\u0440, \u044d\u0442\u043e \u0442\u0435\u0441\u0442 \u0440\u0443\u0441\u0441\u043a\u043e\u0433\u043e \u0442\u0435\u043a\u0441\u0442\u0430.\r\n" :
                "C'est un texte fran\u00e7ais avec des caract\u00e8res accentu\u00e9s et des mots vari\u00e9s.\r\n";
            byte[] bytes = Encoding.GetEncoding(codePage).GetBytes(string.Concat(System.Linq.Enumerable.Repeat(text, 50)));
            using MemoryStream detectorStream = new(bytes);
            var detected = CharsetDetector.DetectFromStream(detectorStream).Detected;
            Assert.NotNull(detected);
            Assert.Equal(codePage == 1252 ? 28591 : codePage, detected.Encoding.CodePage);
            Assert.InRange(detected.Confidence, 0.01f, 0.999f);

            int belowConfidence = (int)(detected.Confidence * 100);
            int aboveConfidence = belowConfidence + 1;
            GrepSettings.Instance.Set(GrepSettings.Key.EncodingDetectionConfidenceThreshold, belowConfidence);
            using MemoryStream acceptedStream = new(bytes);
            Assert.Equal(detected.Encoding.CodePage, Utils.GetFileEncoding(acceptedStream).CodePage);
            Assert.Equal(0, acceptedStream.Position);

            GrepSettings.Instance.Set(GrepSettings.Key.EncodingDetectionConfidenceThreshold, aboveConfidence);
            using MemoryStream rejectedStream = new(bytes);
            Assert.Equal(NativeMethods.GetSystemAnsiEncoding().CodePage, Utils.GetFileEncoding(rejectedStream).CodePage);
            Assert.Equal(0, rejectedStream.Position);

            GrepSettings.Instance.Set(GrepSettings.Key.EncodingDetectionConfidenceThreshold, 0);
            using MemoryStream minimumStream = new(bytes);
            Assert.Equal(detected.Encoding.CodePage, Utils.GetFileEncoding(minimumStream).CodePage);

            GrepSettings.Instance.Set(GrepSettings.Key.EncodingDetectionConfidenceThreshold, 100);
            using MemoryStream maximumStream = new(bytes);
            Assert.Equal(NativeMethods.GetSystemAnsiEncoding().CodePage, Utils.GetFileEncoding(maximumStream).CodePage);
        }

        [Fact]
        public void FallbackSettingsDefaultToWindowsEncoding()
        {
            FieldInfo mode = typeof(GrepSettings.Key).GetField(nameof(GrepSettings.Key.EncodingDetectionFallbackToWindowsDefault))!;
            FieldInfo codePage = typeof(GrepSettings.Key).GetField(nameof(GrepSettings.Key.EncodingDetectionFallbackCodePage))!;

            Assert.Equal(true, mode.GetCustomAttribute<DefaultValueAttribute>()?.Value);
            Assert.Equal(-1, codePage.GetCustomAttribute<DefaultValueAttribute>()?.Value);
        }

        [Theory]
        [InlineData(65001)]
        [InlineData(1200)]
        [InlineData(37)]
        [InlineData(1252)]
        public void LowConfidenceAndNoDetectionUseSelectedFallback(int codePage)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            byte[] bytes = Encoding.GetEncoding(1251).GetBytes(string.Concat(System.Linq.Enumerable.Repeat(
                "\u041f\u0440\u0438\u0432\u0435\u0442 \u043c\u0438\u0440, \u044d\u0442\u043e \u0442\u0435\u0441\u0442 \u0440\u0443\u0441\u0441\u043a\u043e\u0433\u043e \u0442\u0435\u043a\u0441\u0442\u0430.\r\n", 50)));
            using MemoryStream detectorStream = new(bytes);
            var detected = CharsetDetector.DetectFromStream(detectorStream).Detected;
            Assert.NotNull(detected);
            Assert.InRange(detected.Confidence, 0.01f, 0.999f);
            GrepSettings.Instance.Set(GrepSettings.Key.EncodingDetectionConfidenceThreshold, 100);
            GrepSettings.Instance.Set(GrepSettings.Key.EncodingDetectionFallbackToWindowsDefault, false);
            GrepSettings.Instance.Set(GrepSettings.Key.EncodingDetectionFallbackCodePage, codePage);

            using MemoryStream lowConfidenceStream = new(bytes);
            Assert.Equal(codePage, Utils.GetFileEncoding(lowConfidenceStream).CodePage);
            Assert.Equal(0, lowConfidenceStream.Position);
            Assert.Equal(codePage, Utils.GetFileEncoding(WriteFile(bytes)).CodePage);
            using MemoryStream emptyStream = new();
            Assert.Equal(codePage, Utils.GetFileEncoding(emptyStream).CodePage);

            GrepSettings.Instance.Set(GrepSettings.Key.EncodingDetectionConfidenceThreshold, 0);
            using MemoryStream acceptedStream = new(bytes);
            Assert.Equal(detected.Encoding.CodePage, Utils.GetFileEncoding(acceptedStream).CodePage);

            GrepSettings.Instance.Set(GrepSettings.Key.EncodingDetectionConfidenceThreshold, 100);
            GrepSettings.Instance.Set(GrepSettings.Key.EncodingDetectionFallbackToWindowsDefault, true);
            GrepSettings.Instance.Set(GrepSettings.Key.EncodingDetectionFallbackCodePage, -1);
            using MemoryStream windowsDefaultStream = new(bytes);
            Assert.Equal(NativeMethods.GetSystemAnsiEncoding().CodePage, Utils.GetFileEncoding(windowsDefaultStream).CodePage);
        }

        [Fact]
        public void InvalidCustomFallbackCodePageIsReported()
        {
            GrepSettings.Instance.Set(GrepSettings.Key.EncodingDetectionFallbackToWindowsDefault, false);
            GrepSettings.Instance.Set(GrepSettings.Key.EncodingDetectionFallbackCodePage, -1);
            using MemoryStream stream = new();

            Assert.Throws<ArgumentOutOfRangeException>(() => Utils.GetFileEncoding(stream));
        }

        [Fact]
        public void FallbackOptionsLoadAndSwitchModes()
        {
            GrepSettings.Instance.Set(GrepSettings.Key.EncodingDetectionFallbackToWindowsDefault, false);
            GrepSettings.Instance.Set(GrepSettings.Key.EncodingDetectionFallbackCodePage, 37);
            Exception? error = null;
            Thread thread = new(() =>
            {
                try
                {
                    OptionsViewModel options = new();
                    Assert.False(options.EncodingDetectionFallbackToWindowsDefault);
                    Assert.Equal(37, options.EncodingDetectionFallbackCodePage);
                    Assert.Contains(options.EncodingDetectionFallbackCodePages, item => item.Value == -1);
                    Assert.Contains(options.EncodingDetectionFallbackCodePages, item => item.Value == 65001);
                    Assert.Contains(options.EncodingDetectionFallbackCodePages, item => item.Value == 1200);
                    Assert.Contains(options.EncodingDetectionFallbackCodePages, item => item.Value == 37);

                    options.EncodingDetectionFallbackToWindowsDefault = true;
                    Assert.Equal(-1, options.EncodingDetectionFallbackCodePage);
                    options.EncodingDetectionFallbackToWindowsDefault = false;
                    Assert.Equal(Encoding.UTF8.CodePage, options.EncodingDetectionFallbackCodePage);
                }
                catch (Exception ex)
                {
                    error = ex;
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            if (error != null)
                ExceptionDispatchInfo.Capture(error).Throw();
        }

        [Fact]
        public void ConfidenceEqualToThresholdIsAccepted()
        {
            byte[] bytes = AsciiBytes(10_000);
            using MemoryStream detectorStream = new(bytes);
            var detected = CharsetDetector.DetectFromStream(detectorStream).Detected;
            Assert.NotNull(detected);
            Assert.Equal(1f, detected.Confidence);
            GrepSettings.Instance.Set(GrepSettings.Key.EncodingDetectionConfidenceThreshold, 100);

            using MemoryStream stream = new(bytes);
            Assert.Equal(Encoding.ASCII.CodePage, Utils.GetFileEncoding(stream).CodePage);
        }

        [Fact]
        public void SmallAsciiFileIsAscii()
        {
            Encoding encoding = Utils.GetFileEncoding(WriteFile(AsciiBytes(10_000)));

            Assert.Equal(Encoding.ASCII.CodePage, encoding.CodePage);
        }

        [Fact]
        public void LargeAsciiFileDoesNotUseAscii()
        {
            Encoding encoding = Utils.GetFileEncoding(WriteFile(AsciiBytes(LargeSize)));

            Assert.Equal(Encoding.UTF8, encoding);
        }

        [Fact]
        public void LargeFileWithUtf8AfterTheInspectedBytesIsUtf8()
        {
            byte[] bytes = Concat(AsciiBytes(LargeSize), Utf8Text(500));

            Assert.Equal(Encoding.UTF8, Utils.GetFileEncoding(WriteFile(bytes)));
        }

        [Fact]
        public void LargeFileWithUtf8AtTheStartIsUtf8()
        {
            byte[] bytes = Concat(Utf8Text(500), AsciiBytes(LargeSize));

            Assert.Equal(Encoding.UTF8, Utils.GetFileEncoding(WriteFile(bytes)));
        }

        [Fact]
        public void LargeFileWithUtf8ByteOrderMarkIsUtf8()
        {
            byte[] bytes = Concat([0xEF, 0xBB, 0xBF], AsciiBytes(LargeSize));

            Assert.Equal(Encoding.UTF8, Utils.GetFileEncoding(WriteFile(bytes)));
        }

        [Fact]
        public void LargeUtf16WithoutByteOrderMarkIsUtf16()
        {
            byte[] bytes = Encoding.Unicode.GetBytes(Encoding.ASCII.GetString(AsciiBytes(LargeSize / 2)));

            Assert.Equal(Encoding.Unicode, Utils.GetFileEncoding(WriteFile(bytes)));
        }

        [Fact]
        public void LargeUtf16WithByteOrderMarkIsUtf16()
        {
            byte[] bytes = Concat(Encoding.Unicode.GetPreamble(),
                Encoding.Unicode.GetBytes(Encoding.ASCII.GetString(AsciiBytes(LargeSize / 2))));

            Assert.Equal(Encoding.Unicode.CodePage, Utils.GetFileEncoding(WriteFile(bytes)).CodePage);
        }

        [Fact]
        public void StreamOverloadResetsThePosition()
        {
            using MemoryStream stream = new(AsciiBytes(LargeSize));

            Encoding encoding = Utils.GetFileEncoding(stream);

            Assert.Equal(Encoding.UTF8, encoding);
            Assert.Equal(0, stream.Position);
        }

        [Fact]
        public void LargeFileIsDetectedWithoutReadingEverything()
        {
            using CountingStream stream = new(AsciiBytes(8 * 1024 * 1024));

            Utils.GetFileEncoding(stream);

            // the detector plus the 1 KB unicode check; far less than the 8 MB of the file
            Assert.True(stream.BytesRead < 2 * 1024 * 1024, $"read {stream.BytesRead} bytes");
        }

        private sealed class CountingStream(byte[] data) : MemoryStream(data)
        {
            public long BytesRead { get; private set; }

            public override int Read(byte[] buffer, int offset, int count)
            {
                int n = base.Read(buffer, offset, count);
                BytesRead += n;
                return n;
            }

            public override int Read(Span<byte> buffer)
            {
                int n = base.Read(buffer);
                BytesRead += n;
                return n;
            }
        }
    }
}
