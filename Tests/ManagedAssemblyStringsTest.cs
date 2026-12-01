using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Resources;
using System.Text;
using dnGREP.Engines;
using Xunit;

namespace Tests
{
    public class ManagedAssemblyStringsTest
    {
        private const int SectionRaw = 0x200;
        private const int SectionRva = 0x1000;
        private const int SectionSize = 0x2000;
        private const int ResourcesStart = 0x100;
        private const int MetadataStart = 0x1000;

        private static byte[] MakeResources(Action<ResourceWriter> add)
        {
            using MemoryStream ms = new();
            using (ResourceWriter writer = new(ms))
            {
                add(writer);
                writer.Generate();
            }
            return ms.ToArray();
        }

        private static byte[] UserStringHeap(params string[] strings)
        {
            using MemoryStream ms = new();
            ms.WriteByte(0);
            foreach (string s in strings)
            {
                byte[] chars = Encoding.Unicode.GetBytes(s);
                int size = chars.Length + 1;
                if (size < 0x80)
                {
                    ms.WriteByte((byte)size);
                }
                else
                {
                    ms.WriteByte((byte)(0x80 | (size >> 8)));
                    ms.WriteByte((byte)size);
                }
                ms.Write(chars);
                ms.WriteByte(s.Any(c => c > 0x7F) ? (byte)1 : (byte)0);
            }
            while ((ms.Length & 3) != 0)
            {
                ms.WriteByte(0);
            }
            return ms.ToArray();
        }

        /// <summary>Builds a minimal PE32+ file with a CLR header, the managed resources and a #US heap.</summary>
        private static byte[] BuildAssembly(byte[][] resources, byte[] userStringHeap)
        {
            byte[] file = new byte[SectionRaw + SectionSize];
            void Write16(int position, int value) => BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(position), (ushort)value);
            void Write32(int position, int value) => BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(position), (uint)value);

            file[0] = (byte)'M';
            file[1] = (byte)'Z';
            Write32(0x3C, 0x40);
            file[0x40] = (byte)'P';
            file[0x41] = (byte)'E';
            Write16(0x46, 1);
            Write16(0x54, 240);

            int optional = 0x58;
            Write16(optional, 0x20B);
            int directories = optional + 112;
            Write32(directories - 4, 16);
            Write32(directories + 14 * 8, SectionRva);
            Write32(directories + 14 * 8 + 4, 72);

            int section = optional + 240;
            Encoding.ASCII.GetBytes(".text").CopyTo(file, section);
            Write32(section + 8, SectionSize);
            Write32(section + 12, SectionRva);
            Write32(section + 16, SectionSize);
            Write32(section + 20, SectionRaw);

            int resourcesSize = 0;
            foreach (byte[] blob in resources)
            {
                int blobPosition = SectionRaw + ResourcesStart + resourcesSize;
                Write32(blobPosition, blob.Length);
                blob.CopyTo(file, blobPosition + 4);
                resourcesSize = (resourcesSize + 4 + blob.Length + 7) & ~7;
            }

            // stream headers: #~ and #US
            int rootSize = 16 + 12 + 4 + (8 + 4) + (8 + 4);
            int usOffset = rootSize;
            int tablesOffset = usOffset + userStringHeap.Length;
            int metadata = SectionRaw + MetadataStart;
            Encoding.ASCII.GetBytes("BSJB").CopyTo(file, metadata);
            Write16(metadata + 4, 1);
            Write16(metadata + 6, 1);
            Write32(metadata + 12, 12);
            Encoding.ASCII.GetBytes("v4.0.30319").CopyTo(file, metadata + 16);
            Write16(metadata + 28 + 2, 2);
            int header = metadata + 32;
            Write32(header, tablesOffset);
            Write32(header + 4, 4);
            Encoding.ASCII.GetBytes("#~").CopyTo(file, header + 8);
            header += 12;
            Write32(header, usOffset);
            Write32(header + 4, userStringHeap.Length);
            Encoding.ASCII.GetBytes("#US").CopyTo(file, header + 8);
            userStringHeap.CopyTo(file, metadata + usOffset);

            // the CLR header
            int cor = SectionRaw;
            Write32(cor, 72);
            Write16(cor + 4, 2);
            Write16(cor + 6, 5);
            Write32(cor + 8, SectionRva + MetadataStart);
            Write32(cor + 12, rootSize + userStringHeap.Length + 4);
            Write32(cor + 16, 1);
            Write32(cor + 24, SectionRva + ResourcesStart);
            Write32(cor + 28, resourcesSize);
            return file;
        }

        private static List<ExtractedString> ExtractStream(byte[] data, BinaryStringExtractorOptions? options = null)
        {
            using MemoryStream stream = new(data);
            return new BinaryStringExtractor(options ?? new()).Extract(stream).ToList();
        }

        private static long OffsetOf(byte[] data, byte[] text, int occurrence = 0)
        {
            int index = -1;
            for (int i = 0; i <= occurrence; i++)
            {
                int next = data.AsSpan(index + 1).IndexOf(text);
                Assert.True(next >= 0, "text not in data");
                index += 1 + next;
            }
            return index;
        }

        private static readonly byte[] Resources1 = MakeResources(w =>
        {
            w.AddResource("BookmarkDetails_Filter", "Filter bookmarks");
            w.AddResource("Keyboard_AltKey", "Alt key");
            w.AddResource("Message_Multiline", "Line one\r\nLine two");
            w.AddResource("Greeting_Cyrillic", "Привет мир!");
            w.AddResource("Answer_Number", 42);
            w.AddResource("Binary_Data_Blob", new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 0xFE, 0xFF });
        });

        private static readonly byte[] Resources2 = MakeResources(w => w.AddResource("Second_Resource_Name", "Value in the second blob"));

        [Fact]
        public void ResourceNamesAreExact()
        {
            byte[] data = BuildAssembly([Resources1], UserStringHeap());
            var results = ExtractStream(data);

            foreach (string name in new[] { "BookmarkDetails_Filter", "Keyboard_AltKey", "Message_Multiline", "Greeting_Cyrillic", "Answer_Number", "Binary_Data_Blob" })
            {
                var match = Assert.Single(results, s => s.Text == name);
                Assert.Equal(BinaryStringEncoding.Utf16LE, match.TextEncoding);
                Assert.Equal(OffsetOf(data, Encoding.Unicode.GetBytes(name)), match.Offset);
                Assert.Equal(name.Length * 2, match.ByteLength);
            }

            Assert.DoesNotContain(results, s => s.Text.StartsWith("ookmark", StringComparison.Ordinal));
            Assert.DoesNotContain(results, s => s.Text.StartsWith("eyboard", StringComparison.Ordinal));
        }

        [Fact]
        public void ResourceStringValuesAreExact()
        {
            byte[] data = BuildAssembly([Resources1], UserStringHeap());
            var results = ExtractStream(data);

            foreach (string value in new[] { "Filter bookmarks", "Alt key", "Line one\r\nLine two", "Привет мир!" })
            {
                var match = Assert.Single(results, s => s.Text == value);
                Assert.Equal(BinaryStringEncoding.Utf8, match.TextEncoding);
                Assert.Equal(OffsetOf(data, Encoding.UTF8.GetBytes(value)), match.Offset);
                Assert.Equal(Encoding.UTF8.GetByteCount(value), match.ByteLength);
            }
        }

        [Fact]
        public void ResourcesThatAreNotStringsAreNotReported()
        {
            byte[] data = BuildAssembly([Resources1], UserStringHeap());
            var results = ExtractStream(data);

            Assert.DoesNotContain(results, s => s.Text.Contains('\uFFFD', StringComparison.Ordinal));
            Assert.DoesNotContain(results, s => s.Text.Contains('\u0001', StringComparison.Ordinal));
        }

        [Fact]
        public void AllResourceBlobsAreRead()
        {
            byte[] data = BuildAssembly([Resources1, Resources2], UserStringHeap());
            var results = ExtractStream(data);

            Assert.Single(results, s => s.Text == "Second_Resource_Name");
            Assert.Single(results, s => s.Text == "Value in the second blob");
            Assert.Single(results, s => s.Text == "BookmarkDetails_Filter");
        }

        [Fact]
        public void UserStringsAreExact()
        {
            string longText = string.Join(' ', Enumerable.Repeat("This literal is longer than sixty three characters.", 3));
            string[] literals = ["Keyboard_AltKey", "BookmarkDetails_Filter", longText, "Привет мир!", "ab", "Bookmarks_DescriptionHeader"];
            byte[] data = BuildAssembly([], UserStringHeap(literals));
            var results = ExtractStream(data);

            foreach (string literal in literals.Where(l => l.Length >= 5))
            {
                var match = Assert.Single(results, s => s.Text == literal);
                Assert.Equal(BinaryStringEncoding.Utf16LE, match.TextEncoding);
                Assert.Equal(OffsetOf(data, Encoding.Unicode.GetBytes(literal)), match.Offset);
                Assert.Equal(literal.Length * 2, match.ByteLength);
            }

            Assert.DoesNotContain(results, s => s.Text.Contains("ookmarkDetails_Filter", StringComparison.Ordinal) && s.Text != "BookmarkDetails_Filter");
            Assert.DoesNotContain(results, s => s.Text.Contains("eyboard_AltKey", StringComparison.Ordinal) && s.Text != "Keyboard_AltKey");
            Assert.DoesNotContain(results, s => s.Text == "ab");
        }

        [Fact]
        public void ResourcesAndUserStringsAreReturnedInOrder()
        {
            byte[] data = BuildAssembly([Resources1, Resources2], UserStringHeap("Keyboard_AltKey", "BookmarkDetails_Filter"));
            var results = ExtractStream(data);

            for (int i = 1; i < results.Count; i++)
            {
                Assert.True(results[i].Offset >= results[i - 1].EndOffset, $"'{results[i - 1].Text}' overlaps '{results[i].Text}'");
            }
        }

        [Fact]
        public void SpanAndStreamExtractionAgree()
        {
            byte[] data = BuildAssembly([Resources1, Resources2], UserStringHeap("Keyboard_AltKey", "BookmarkDetails_Filter"));

            var fromSpan = new BinaryStringExtractor().Extract(data);
            var fromStream = ExtractStream(data);

            Assert.Equal(fromStream, fromSpan);
            Assert.Contains(fromSpan, s => s.Text == "Keyboard_AltKey" && s.TextEncoding == BinaryStringEncoding.Utf16LE);
        }

        [Fact]
        public void DisablingResourceParsingUsesTheScan()
        {
            byte[] data = BuildAssembly([Resources1], UserStringHeap("Keyboard_AltKey"));

            var results = ExtractStream(data, new BinaryStringExtractorOptions { ReadPeResources = false });

            Assert.Contains(results, s => s.Text.Contains("Keyboard_AltKey", StringComparison.Ordinal));
        }

        [Fact]
        public void TruncatedAndCorruptedFilesDoNotThrow()
        {
            byte[] original = BuildAssembly([Resources1, Resources2], UserStringHeap("Keyboard_AltKey", "BookmarkDetails_Filter"));

            for (int length = 0; length < original.Length; length += 37)
            {
                _ = ExtractStream(original[..length]);
            }

            Random random = new(4321);
            for (int i = 0; i < 400; i++)
            {
                byte[] data = (byte[])original.Clone();
                int changes = random.Next(1, 10);
                for (int c = 0; c < changes; c++)
                {
                    int position = random.Next(3) switch
                    {
                        0 => random.Next(0x300),
                        1 => SectionRaw + ResourcesStart + random.Next(0x100),
                        _ => SectionRaw + MetadataStart + random.Next(0x100),
                    };
                    data[position] = (byte)random.Next(256);
                }

                var results = ExtractStream(data);
                for (int k = 1; k < results.Count; k++)
                {
                    Assert.True(results[k].Offset >= results[k - 1].EndOffset);
                }
            }
        }
    }
}
