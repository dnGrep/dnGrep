using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using dnGREP.Engines;
using Xunit;

namespace Tests
{
    public class PeResourceReaderTest
    {
        private const int ResourceFileOffset = 0x200;
        private const int ResourceRva = 0x1000;
        private const int ResourceDataStart = 0xA0;
        private const int FileSize = 0x800;

        private static readonly string Short = "Cannot open the file";
        private static readonly string Long = "This operation is not supported by the current document";
        private static readonly string Multiline = "Save changes?\r\nThe document has been modified.";

        private sealed class PeBuilder
        {
            private readonly byte[] file = new byte[FileSize];
            private readonly bool pe32Plus;
            private int dataPosition = ResourceDataStart;

            public PeBuilder(bool pe32Plus = true)
            {
                this.pe32Plus = pe32Plus;
                file[0] = (byte)'M';
                file[1] = (byte)'Z';
                Write32(0x3C, 0x40);
                file[0x40] = (byte)'P';
                file[0x41] = (byte)'E';

                int optionalSize = pe32Plus ? 240 : 224;
                Write16(0x46, 1);
                Write16(0x54, optionalSize);

                int optional = 0x58;
                Write16(optional, pe32Plus ? 0x20B : 0x10B);
                int directories = optional + (pe32Plus ? 112 : 96);
                Write32(directories - 4, 16);
                Write32(directories + 16, ResourceRva);
                Write32(directories + 20, 0x200);

                int section = optional + optionalSize;
                Encoding.ASCII.GetBytes(".rsrc").CopyTo(file, section);
                Write32(section + 8, 0x200);
                Write32(section + 12, ResourceRva);
                Write32(section + 16, 0x200);
                Write32(section + 20, ResourceFileOffset);

                // root: string and message table types
                Directory(0, [(6, 0x20, true), (11, 0x60, true)]);
                Directory(0x20, [(1, 0x38, true)]);
                Directory(0x38, [(0x409, 0x50, false)]);
                Directory(0x60, [(1, 0x78, true)]);
                Directory(0x78, [(0x409, 0x90, false)]);
            }

            public byte[] File => file;

            public int StringTableOffset { get; private set; }
            public int MessageTableOffset { get; private set; }

            public PeBuilder StringTable(params string?[] strings)
            {
                using MemoryStream ms = new();
                for (int i = 0; i < 16; i++)
                {
                    string text = i < strings.Length ? strings[i] ?? string.Empty : string.Empty;
                    ms.Write(BitConverter.GetBytes((ushort)text.Length));
                    ms.Write(Encoding.Unicode.GetBytes(text));
                }
                StringTableOffset = ResourceFileOffset + dataPosition;
                DataEntry(0x50, ms.ToArray());
                return this;
            }

            /// <summary>Each message is (flags, text bytes)</summary>
            public PeBuilder MessageTable(params (int flags, byte[] text)[] messages)
            {
                using MemoryStream ms = new();
                ms.Write(BitConverter.GetBytes(1u));
                ms.Write(BitConverter.GetBytes(100u));
                ms.Write(BitConverter.GetBytes((uint)(100 + messages.Length - 1)));
                ms.Write(BitConverter.GetBytes(16u));
                foreach (var (flags, text) in messages)
                {
                    int padded = (text.Length + 3) & ~3;
                    ms.Write(BitConverter.GetBytes((ushort)(4 + padded)));
                    ms.Write(BitConverter.GetBytes((ushort)flags));
                    ms.Write(text);
                    ms.Write(new byte[padded - text.Length]);
                }
                MessageTableOffset = ResourceFileOffset + dataPosition;
                DataEntry(0x90, ms.ToArray());
                return this;
            }

            public PeBuilder Place(int offset, string asciiText)
            {
                Encoding.ASCII.GetBytes(asciiText).CopyTo(file, offset);
                return this;
            }

            private void DataEntry(int entryOffset, byte[] data)
            {
                Write32(ResourceFileOffset + entryOffset, ResourceRva + dataPosition);
                Write32(ResourceFileOffset + entryOffset + 4, data.Length);
                data.CopyTo(file, ResourceFileOffset + dataPosition);
                dataPosition = (dataPosition + data.Length + 7) & ~7;
            }

            private void Directory(int offset, (int id, int target, bool isDirectory)[] entries)
            {
                int position = ResourceFileOffset + offset;
                Write16(position + 14, entries.Length);
                for (int i = 0; i < entries.Length; i++)
                {
                    Write32(position + 16 + i * 8, entries[i].id);
                    uint target = (uint)entries[i].target | (entries[i].isDirectory ? 0x80000000u : 0);
                    BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(position + 20 + i * 8), target);
                }
            }

            private void Write16(int position, int value) =>
                BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(position), (ushort)value);

            private void Write32(int position, int value) =>
                BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(position), (uint)value);
        }

        private static List<ExtractedString> ExtractStream(byte[] data, BinaryStringExtractorOptions? options = null)
        {
            using MemoryStream stream = new(data);
            return new BinaryStringExtractor(options ?? new()).Extract(stream).ToList();
        }

        private static long OffsetOf(byte[] data, string text)
        {
            int index = data.AsSpan().IndexOf(Encoding.Unicode.GetBytes(text));
            Assert.True(index >= 0, $"'{text}' not in data");
            return index;
        }

        private static PeBuilder StringTablePe(bool pe32Plus = true) =>
            new PeBuilder(pe32Plus).StringTable(Short, Long, null, Multiline).Place(0x180, "plain ascii outside resources");

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void StringTableStringsHaveExactBoundariesAndOffsets(bool pe32Plus)
        {
            PeBuilder builder = StringTablePe(pe32Plus);
            var results = ExtractStream(builder.File);

            foreach (string text in new[] { Short, Long, Multiline })
            {
                var found = results.Where(s => s.Text == text).ToList();
                var match = Assert.Single(found);
                Assert.Equal(BinaryStringEncoding.Utf16LE, match.TextEncoding);
                Assert.Equal(OffsetOf(builder.File, text), match.Offset);
                Assert.Equal(text.Length * 2, match.ByteLength);
            }
        }

        [Fact]
        public void LengthWordIsNotPartOfTheString()
        {
            var results = ExtractStream(StringTablePe().File);

            string lengthChar = ((char)Long.Length).ToString();
            Assert.DoesNotContain(results, s => s.Text.Contains(Short + lengthChar, StringComparison.Ordinal));
            Assert.DoesNotContain(results, s => s.Text.Contains(lengthChar + Long, StringComparison.Ordinal));
            Assert.DoesNotContain(results, s => s.Text.Contains(Short + Long, StringComparison.Ordinal));
        }

        [Fact]
        public void WithoutResourceParsingAdjacentStringsAreGlued()
        {
            // the length of the long string is a printable character, so the generic scan joins it to the previous string
            Assert.True(Long.Length is >= 32 and < 127);
            var results = ExtractStream(StringTablePe().File, new BinaryStringExtractorOptions { ReadPeResources = false });

            Assert.DoesNotContain(results, s => s.Text == Long);
            Assert.Contains(results, s => s.Text.Contains(Short, StringComparison.Ordinal) && s.Text.Length > Short.Length);
        }

        [Fact]
        public void StringsOutsideTheResourcesAreKept()
        {
            var results = ExtractStream(StringTablePe().File);

            var plain = Assert.Single(results, s => s.Text == "plain ascii outside resources");
            Assert.Equal(0x180, plain.Offset);
            Assert.Equal(BinaryStringEncoding.Utf8, plain.TextEncoding);
        }

        [Fact]
        public void ResultsAreOrderedAndDoNotOverlap()
        {
            var results = ExtractStream(StringTablePe().File);

            for (int i = 1; i < results.Count; i++)
            {
                Assert.True(results[i].Offset >= results[i - 1].EndOffset,
                    $"'{results[i - 1].Text}' overlaps '{results[i].Text}'");
            }
        }

        [Fact]
        public void EmbeddedLineBreaksAreKeptInResourceStrings()
        {
            var results = ExtractStream(StringTablePe().File);

            var match = Assert.Single(results, s => s.Text == Multiline);
            int newline = Multiline.IndexOf('\n', StringComparison.Ordinal);
            Assert.Equal(match.Offset + newline * 2, match.GetByteOffset(newline));
        }

        [Fact]
        public void MessageTableEntriesAreTrimmed()
        {
            byte[] unicode = Encoding.Unicode.GetBytes("Access is denied.\r\n\0");
            byte[] ansi = Encoding.ASCII.GetBytes("The disk is full.\r\n\0");
            byte[] utf8 = Encoding.UTF8.GetBytes("Ünable to continue\0");
            PeBuilder builder = new PeBuilder().MessageTable((1, unicode), (0, ansi), (2, utf8));
            byte[] data = builder.File;

            var results = ExtractStream(data);

            var first = Assert.Single(results, s => s.Text == "Access is denied.");
            Assert.Equal(BinaryStringEncoding.Utf16LE, first.TextEncoding);
            Assert.Equal(builder.MessageTableOffset + 16 + 4, first.Offset);
            Assert.Equal("Access is denied.".Length * 2, first.ByteLength);

            var second = Assert.Single(results, s => s.Text == "The disk is full.");
            Assert.Equal(BinaryStringEncoding.Utf8, second.TextEncoding);
            Assert.Equal(17, second.ByteLength);
            Assert.Equal("The disk is full.", Encoding.UTF8.GetString(data, (int)second.Offset, second.ByteLength));

            var third = Assert.Single(results, s => s.Text == "Ünable to continue");
            Assert.Equal(Encoding.UTF8.GetByteCount("Ünable to continue"), third.ByteLength);
            Assert.Equal("Ünable to continue", Encoding.UTF8.GetString(data, (int)third.Offset, third.ByteLength));
        }

        [Fact]
        public void SpanAndStreamExtractionAgree()
        {
            PeBuilder builder = StringTablePe().MessageTable((1, Encoding.Unicode.GetBytes("Access is denied.\0")));
            var extractor = new BinaryStringExtractor();

            var fromSpan = extractor.Extract(builder.File);
            var fromStream = ExtractStream(builder.File);

            Assert.Equal(fromStream, fromSpan);
            Assert.Contains(fromSpan, s => s.Text == Long);
        }

        [Fact]
        public void NonPeDataIsUnaffected()
        {
            byte[] data = new byte[512];
            Encoding.ASCII.GetBytes("MZ not really a pe file").CopyTo(data, 0);
            Encoding.Unicode.GetBytes("Some utf16 text here").CopyTo(data, 100);

            var withPe = ExtractStream(data);
            var withoutPe = ExtractStream(data, new BinaryStringExtractorOptions { ReadPeResources = false });

            Assert.Equal(withoutPe, withPe);
            Assert.Contains(withPe, s => s.Text == "Some utf16 text here");
        }

        [Fact]
        public void PeWithoutStringResourcesIsUnaffected()
        {
            byte[] data = new PeBuilder().Place(0x180, "plain ascii outside resources").File;

            var withPe = ExtractStream(data);
            var withoutPe = ExtractStream(data, new BinaryStringExtractorOptions { ReadPeResources = false });

            Assert.Equal(withoutPe, withPe);
        }

        [Fact]
        public void ScannedStringsAreStillFoundAfterResourcesAreRead()
        {
            byte[] data = StringTablePe().File;
            using MemoryStream stream = new(data);

            var results = new BinaryStringExtractor().Extract(stream).ToList();

            Assert.Contains(results, s => s.Offset == 0x180 && s.Text == "plain ascii outside resources");
        }

        [Fact]
        public void TruncatedAndCorruptedFilesDoNotThrow()
        {
            byte[] original = StringTablePe().MessageTable((1, Encoding.Unicode.GetBytes("Access is denied.\0"))).File;

            for (int length = 0; length < original.Length; length += 13)
            {
                _ = ExtractStream(original[..length]);
            }

            Random random = new(1234);
            for (int i = 0; i < 300; i++)
            {
                byte[] data = (byte[])original.Clone();
                int changes = random.Next(1, 8);
                for (int c = 0; c < changes; c++)
                {
                    // concentrate on the headers and the resource directories
                    int position = random.Next(2) == 0 ? random.Next(0x300) : ResourceFileOffset + random.Next(0x100);
                    data[position] = (byte)random.Next(256);
                }

                var results = ExtractStream(data);
                for (int k = 1; k < results.Count; k++)
                {
                    Assert.True(results[k].Offset >= results[k - 1].EndOffset);
                }
            }
        }

        [Fact]
        public void ResourceParsingRequiresASeekableStream()
        {
            byte[] data = StringTablePe().File;
            using NonSeekableStream stream = new(data);

            var results = new BinaryStringExtractor().Extract(stream).ToList();

            Assert.Contains(results, s => s.Text.Contains(Short, StringComparison.Ordinal));
        }

        private sealed class NonSeekableStream(byte[] data) : Stream
        {
            private readonly MemoryStream inner = new(data);

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
