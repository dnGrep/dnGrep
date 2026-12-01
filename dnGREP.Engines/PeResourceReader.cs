using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Unicode;
using dnGREP.Common;

namespace dnGREP.Engines
{
    /// <summary>
    /// The strings read from the string table and message table resources of a PE file (exe, dll, sys...).
    /// The strings are sorted by offset and do not overlap.
    /// </summary>
    internal sealed class PeResourceStrings
    {
        public PeResourceStrings(List<ExtractedString> strings)
        {
            Strings = strings;
        }

        public List<ExtractedString> Strings { get; }

        /// <summary>
        /// Merges strings found by scanning the data into the resource strings. A scanned string that overlaps a
        /// resource string is dropped, because the length words and padding of the resource tables make a
        /// scan join strings together or add stray characters.
        /// </summary>
        public IEnumerable<ExtractedString> Merge(IEnumerable<ExtractedString> scanned)
        {
            int next = 0;
            foreach (ExtractedString s in scanned)
            {
                while (next < Strings.Count && Strings[next].Offset < s.Offset)
                {
                    yield return Strings[next++];
                }

                if (!Overlaps(s.Offset, s.EndOffset))
                {
                    yield return s;
                }
            }

            while (next < Strings.Count)
            {
                yield return Strings[next++];
            }
        }

        private bool Overlaps(long start, long end)
        {
            // the first string that ends after the start
            int lo = 0, hi = Strings.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (Strings[mid].EndOffset <= start)
                    lo = mid + 1;
                else
                    hi = mid;
            }
            return lo < Strings.Count && Strings[lo].Offset < end;
        }
    }

    /// <summary>
    /// Reads the string table (RT_STRING) and message table (RT_MESSAGETABLE) resources of a PE file.
    /// These hold the user visible text of most Windows programs, and unlike a scan for strings, the
    /// resource structure gives the exact start and end of every string, including strings that contain
    /// line breaks.
    /// </summary>
    /// <remarks>
    /// The file is untrusted, so every offset and size is checked against the length of the stream.
    /// </remarks>
    internal sealed class PeResourceReader
    {
        private const int RtString = 6;
        private const int RtMessageTable = 11;
        private const uint DirectoryFlag = 0x80000000;

        private const int MaxSections = 96;
        private const int MaxDirectoryEntries = 4096;
        private const int MaxDataEntries = 20000;
        private const int MaxResourceBytes = 4 * 1024 * 1024;
        private const long MaxTotalBytes = 64L * 1024 * 1024;
        private const int MaxMessageBlocks = 4096;
        private const int MaxMessagesPerBlock = 65536;

        private readonly Stream stream;
        private readonly long length;
        private readonly int minLength;
        private readonly int maxLength;
        private readonly PauseCancelToken pauseCancelToken;
        private readonly List<ExtractedString> strings = [];
        private readonly List<Section> sections = [];

        private long resourceOffset;
        private int dataEntries;
        private long totalBytes;

        private readonly record struct Section(uint VirtualAddress, uint VirtualSize, uint RawPointer, uint RawSize);

        private PeResourceReader(Stream stream, int minLength, int maxLength, PauseCancelToken pauseCancelToken)
        {
            this.stream = stream;
            length = stream.Length;
            this.minLength = minLength;
            this.maxLength = maxLength;
            this.pauseCancelToken = pauseCancelToken;
        }

        /// <summary>
        /// Reads the strings from the resources of a PE file. Returns null if the stream is not a PE file
        /// with string resources. The stream position is restored.
        /// </summary>
        /// <param name="stream">A seekable stream, positioned at the start of the file</param>
        public static PeResourceStrings? TryRead(Stream stream, int minLength, int maxLength, PauseCancelToken pauseCancelToken = default)
        {
            ArgumentNullException.ThrowIfNull(stream);

            if (!stream.CanSeek)
            {
                return null;
            }

            long original = stream.Position;
            try
            {
                if (original != 0 || stream.Length < 0x40)
                {
                    return null;
                }

                return new PeResourceReader(stream, minLength, maxLength, pauseCancelToken).Read();
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or OverflowException or InvalidOperationException)
            {
                // a damaged file: use the strings found by scanning
                return null;
            }
            finally
            {
                stream.Position = original;
            }
        }

        private PeResourceStrings? Read()
        {
            Span<byte> dos = stackalloc byte[0x40];
            if (!ReadAt(0, dos) || dos[0] != 'M' || dos[1] != 'Z')
            {
                return null;
            }

            long peOffset = BinaryPrimitives.ReadUInt32LittleEndian(dos[0x3C..]);
            Span<byte> coff = stackalloc byte[24];
            if (!ReadAt(peOffset, coff) || coff[0] != 'P' || coff[1] != 'E' || coff[2] != 0 || coff[3] != 0)
            {
                return null;
            }

            int sectionCount = BinaryPrimitives.ReadUInt16LittleEndian(coff[6..]);
            int optionalSize = BinaryPrimitives.ReadUInt16LittleEndian(coff[20..]);
            if (sectionCount == 0 || sectionCount > MaxSections || optionalSize < 96)
            {
                return null;
            }

            byte[] optional = new byte[Math.Min(optionalSize, 256)];
            if (!ReadAt(peOffset + 24, optional))
            {
                return null;
            }

            int magic = BinaryPrimitives.ReadUInt16LittleEndian(optional);
            int directories = magic switch
            {
                0x10B => 96,
                0x20B => 112,
                _ => -1,
            };

            // the resource table is the third data directory
            const int ResourceDirectory = 2;
            int entry = directories + ResourceDirectory * 8;
            if (directories < 0 || optional.Length < entry + 8 ||
                BinaryPrimitives.ReadUInt32LittleEndian(optional.AsSpan(directories - 4)) <= ResourceDirectory)
            {
                return null;
            }

            uint resourceRva = BinaryPrimitives.ReadUInt32LittleEndian(optional.AsSpan(entry));
            if (resourceRva == 0)
            {
                return null;
            }

            byte[] table = new byte[sectionCount * 40];
            if (!ReadAt(peOffset + 24 + optionalSize, table))
            {
                return null;
            }

            for (int i = 0; i < sectionCount; i++)
            {
                ReadOnlySpan<byte> s = table.AsSpan(i * 40, 40);
                sections.Add(new Section(
                    VirtualAddress: BinaryPrimitives.ReadUInt32LittleEndian(s[12..]),
                    VirtualSize: BinaryPrimitives.ReadUInt32LittleEndian(s[8..]),
                    RawPointer: BinaryPrimitives.ReadUInt32LittleEndian(s[20..]),
                    RawSize: BinaryPrimitives.ReadUInt32LittleEndian(s[16..])));
            }

            if (!TryGetFileOffset(resourceRva, out resourceOffset))
            {
                return null;
            }

            WalkDirectory(resourceOffset, 0, 0);

            if (strings.Count == 0)
            {
                return null;
            }

            strings.Sort(static (a, b) => a.Offset.CompareTo(b.Offset));

            // the same resource can be listed for more than one language
            List<ExtractedString> unique = [];
            foreach (ExtractedString s in strings)
            {
                if (unique.Count == 0 || s.Offset >= unique[^1].EndOffset)
                {
                    unique.Add(s);
                }
            }
            return new PeResourceStrings(unique);
        }

        private bool ReadAt(long position, Span<byte> buffer)
        {
            if (position < 0 || position + buffer.Length > length)
            {
                return false;
            }

            stream.Position = position;
            return stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false) == buffer.Length;
        }

        private bool TryGetFileOffset(uint rva, out long offset)
        {
            foreach (Section s in sections)
            {
                if (rva >= s.VirtualAddress && rva - s.VirtualAddress < s.RawSize)
                {
                    offset = (long)s.RawPointer + (rva - s.VirtualAddress);
                    return offset < length;
                }
            }

            offset = 0;
            return false;
        }

        /// <summary>
        /// The resource tree has three levels of directory: type, name and language. Only the string
        /// and message table types are followed.
        /// </summary>
        private void WalkDirectory(long directoryOffset, int level, int type)
        {
            Span<byte> header = stackalloc byte[16];
            if (!ReadAt(directoryOffset, header))
            {
                return;
            }

            int count = BinaryPrimitives.ReadUInt16LittleEndian(header[12..]) + BinaryPrimitives.ReadUInt16LittleEndian(header[14..]);
            if (count == 0 || count > MaxDirectoryEntries)
            {
                return;
            }

            byte[] entries = new byte[count * 8];
            if (!ReadAt(directoryOffset + 16, entries))
            {
                return;
            }

            for (int i = 0; i < count; i++)
            {
                pauseCancelToken.WaitWhilePausedOrThrowIfCancellationRequested();

                uint name = BinaryPrimitives.ReadUInt32LittleEndian(entries.AsSpan(i * 8));
                uint target = BinaryPrimitives.ReadUInt32LittleEndian(entries.AsSpan(i * 8 + 4));
                bool isDirectory = (target & DirectoryFlag) != 0;
                long targetOffset = resourceOffset + (target & ~DirectoryFlag);

                if (level == 0)
                {
                    if ((name == RtString || name == RtMessageTable) && isDirectory)
                    {
                        WalkDirectory(targetOffset, 1, (int)name);
                    }
                }
                else if (isDirectory)
                {
                    if (level < 2)
                    {
                        WalkDirectory(targetOffset, level + 1, type);
                    }
                }
                else
                {
                    ReadDataEntry(targetOffset, type);
                }
            }
        }

        private void ReadDataEntry(long entryOffset, int type)
        {
            Span<byte> entry = stackalloc byte[16];
            if (!ReadAt(entryOffset, entry))
            {
                return;
            }

            uint rva = BinaryPrimitives.ReadUInt32LittleEndian(entry);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(entry[4..]);
            if (size == 0 || size > MaxResourceBytes || dataEntries >= MaxDataEntries || totalBytes + size > MaxTotalBytes)
            {
                return;
            }

            dataEntries++;
            totalBytes += size;

            byte[] data = new byte[size];
            if (!TryGetFileOffset(rva, out long fileOffset) || !ReadAt(fileOffset, data))
            {
                return;
            }

            if (type == RtString)
                ParseStringTable(fileOffset, data);
            else
                ParseMessageTable(fileOffset, data);
        }

        /// <summary>
        /// A string table is a block of 16 strings, each a 16-bit length followed by that many UTF-16 characters,
        /// with no terminator. A length of zero is an unused string id.
        /// </summary>
        private void ParseStringTable(long baseOffset, byte[] data)
        {
            int position = 0;
            for (int i = 0; i < 16 && position + 2 <= data.Length; i++)
            {
                int chars = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(position));
                position += 2;
                if (chars == 0)
                {
                    continue;
                }

                int byteCount = chars * 2;
                if (position + byteCount > data.Length)
                {
                    return;
                }

                AddText(baseOffset + position, BinaryStringEncoding.Utf16LE,
                    Encoding.Unicode.GetString(data, position, byteCount));
                position += byteCount;
            }
        }

        /// <summary>
        /// A message table is a list of blocks of message ids. Each message has a length that includes
        /// its 4 byte header, a flag for ANSI (0), UTF-16 (1) or UTF-8 (2) text, and the text padded with zeros.
        /// </summary>
        private void ParseMessageTable(long baseOffset, byte[] data)
        {
            if (data.Length < 4)
            {
                return;
            }

            uint blocks = BinaryPrimitives.ReadUInt32LittleEndian(data);
            if (blocks == 0 || blocks > MaxMessageBlocks || 4 + blocks * 12 > data.Length)
            {
                return;
            }

            for (int b = 0; b < blocks; b++)
            {
                ReadOnlySpan<byte> block = data.AsSpan(4 + b * 12, 12);
                uint low = BinaryPrimitives.ReadUInt32LittleEndian(block);
                uint high = BinaryPrimitives.ReadUInt32LittleEndian(block[4..]);
                long position = BinaryPrimitives.ReadUInt32LittleEndian(block[8..]);
                long count = high >= low ? Math.Min((long)high - low + 1, MaxMessagesPerBlock) : 0;

                for (long k = 0; k < count && position + 4 <= data.Length; k++)
                {
                    int size = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan((int)position));
                    int flags = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan((int)position + 2));
                    if (size < 4 || position + size > data.Length)
                    {
                        break;
                    }

                    ReadOnlySpan<byte> body = data.AsSpan((int)position + 4, size - 4);
                    long bodyOffset = baseOffset + position + 4;
                    if (flags == 1)
                    {
                        AddText(bodyOffset, BinaryStringEncoding.Utf16LE, Encoding.Unicode.GetString(body[..(body.Length & ~1)]));
                    }
                    else if (Utf8.IsValid(body))
                    {
                        // ANSI text is nearly always ASCII; text with other characters has an unknown code page
                        AddText(bodyOffset, BinaryStringEncoding.Utf8, Encoding.UTF8.GetString(body));
                    }

                    position += size;
                }
            }
        }

        private void AddText(long offset, BinaryStringEncoding encoding, string text)
        {
            int start = 0;
            int end = text.Length;
            while (end > start && (text[end - 1] == '\0' || BinaryStringExtractor.IsTrimChar(text[end - 1])))
            {
                end--;
            }
            while (start < end && BinaryStringExtractor.IsTrimChar(text[start]))
            {
                start++;
            }

            ReadOnlySpan<char> trimmed = text.AsSpan(start, end - start);
            int nonWhitespace = 0;
            int letters = 0;
            foreach (Rune rune in trimmed.EnumerateRunes())
            {
                if (!BinaryStringExtractor.IsTextRune(rune))
                {
                    return;
                }
                if (!Rune.IsWhiteSpace(rune)) nonWhitespace++;
                if (Rune.IsLetterOrDigit(rune)) letters++;
            }

            if (nonWhitespace < minLength || letters == 0)
            {
                return;
            }

            int position = 0;
            while (position < trimmed.Length)
            {
                int count = Math.Min(maxLength, trimmed.Length - position);
                if (count < trimmed.Length - position && char.IsHighSurrogate(trimmed[position + count - 1]))
                {
                    count--;
                }

                string piece = trimmed.Slice(position, count).ToString();
                long pieceOffset = offset + GetByteCount(text.AsSpan(0, start + position), encoding);
                strings.Add(new ExtractedString(pieceOffset, GetByteCount(piece, encoding), encoding, piece));
                position += count;
            }
        }

        private static int GetByteCount(ReadOnlySpan<char> text, BinaryStringEncoding encoding) =>
            encoding == BinaryStringEncoding.Utf8 ? Encoding.UTF8.GetByteCount(text) : text.Length * 2;
    }
}
