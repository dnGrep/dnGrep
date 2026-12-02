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
    /// Reads the text with a known structure from a PE file: the string table (RT_STRING) and message table
    /// (RT_MESSAGETABLE) resources of Windows programs, and the embedded .resources and the string literals
    /// of .NET assemblies. These hold the user visible text of most programs, and unlike a scan for strings, the
    /// structure gives the exact start and end of every string, including strings that contain
    /// line breaks.
    /// </summary>
    /// <remarks>
    /// The file is untrusted, so every offset and size is checked against the length of the stream.
    /// </remarks>
    internal sealed class PeResourceReader
    {
        private const int ResourceDirectory = 2;
        private const int ClrDirectory = 14;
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
        private const int MaxManagedBlobs = 4096;
        private const int MaxManagedEntries = 500000;
        private const int MaxResourceTypes = 10000;
        private const int MaxResourceHeaderBytes = 16 * 1024 * 1024;
        private const int MaxHeapBytes = 32 * 1024 * 1024;
        private const int MaxMetadataStreams = 32;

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

            if (directories < 0)
            {
                return null;
            }

            uint resourceRva = GetDirectoryRva(optional, directories, ResourceDirectory);
            uint clrRva = GetDirectoryRva(optional, directories, ClrDirectory);
            if (resourceRva == 0 && clrRva == 0)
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

            if (resourceRva != 0 && TryGetFileOffset(resourceRva, out resourceOffset))
            {
                WalkDirectory(resourceOffset, 0, 0);
            }

            if (clrRva != 0 && TryGetFileOffset(clrRva, out long clrOffset))
            {
                ReadManagedAssembly(clrOffset);
            }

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

        /// <summary>Gets the RVA of a data directory, or 0 if the file does not have that directory.</summary>
        private static uint GetDirectoryRva(byte[] optional, int directories, int index)
        {
            int entry = directories + index * 8;
            if (optional.Length < entry + 8 ||
                BinaryPrimitives.ReadUInt32LittleEndian(optional.AsSpan(directories - 4)) <= index)
            {
                return 0;
            }

            return BinaryPrimitives.ReadUInt32LittleEndian(optional.AsSpan(entry));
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

        /// <summary>
        /// Reads the text of a .NET assembly: the names and string values of the embedded .resources files,
        /// and the string literals in the #US (user strings) metadata heap.
        /// </summary>
        /// <remarks>
        /// Both have a length in front of each string, which a scan for strings reads as a stray character,
        /// and the length of a UTF-16 string combines with the byte before it to form a valid character,
        /// so the scan loses or adds characters at the ends of these strings.
        /// </remarks>
        private void ReadManagedAssembly(long clrOffset)
        {
            Span<byte> header = stackalloc byte[32];
            if (!ReadAt(clrOffset, header) || BinaryPrimitives.ReadUInt32LittleEndian(header) < 32)
            {
                return;
            }

            // IMAGE_COR20_HEADER: MetaData at 8, Resources at 24
            uint metadataRva = BinaryPrimitives.ReadUInt32LittleEndian(header[8..]);
            uint resourcesRva = BinaryPrimitives.ReadUInt32LittleEndian(header[24..]);
            uint resourcesSize = BinaryPrimitives.ReadUInt32LittleEndian(header[28..]);

            if (resourcesRva != 0 && resourcesSize >= 8 && TryGetFileOffset(resourcesRva, out long resourcesOffset))
            {
                ReadManagedResources(resourcesOffset, Math.Min(resourcesSize, length - resourcesOffset));
            }

            if (metadataRva != 0 && TryGetFileOffset(metadataRva, out long metadataOffset))
            {
                ReadUserStringHeap(metadataOffset);
            }
        }

        /// <summary>
        /// The managed resources are a sequence of blobs, each a 32-bit length followed by the data and padded to
        /// 8 bytes. Only blobs that are in the .resources format are read.
        /// </summary>
        private void ReadManagedResources(long start, long size)
        {
            long end = start + size;
            long position = start;
            Span<byte> prefix = stackalloc byte[4];

            for (int blobs = 0; blobs < MaxManagedBlobs && position + 4 <= end; blobs++)
            {
                pauseCancelToken.WaitWhilePausedOrThrowIfCancellationRequested();

                if (!ReadAt(position, prefix))
                {
                    return;
                }

                uint blobSize = BinaryPrimitives.ReadUInt32LittleEndian(prefix);
                long blobStart = position + 4;
                if (blobSize == 0 || blobStart + blobSize > end)
                {
                    return;
                }

                try
                {
                    ReadResourcesBlob(blobStart, blobSize);
                }
                catch (FormatException)
                {
                    // not a .resources file, or a damaged one
                }

                position = blobStart + blobSize;
                position = start + ((position - start + 7) & ~7L);
            }
        }

        /// <summary>
        /// Reads a .resources file: a header, the table of type names, the hash and offset tables, the table of
        /// names (each a length in bytes, the UTF-16 name and the offset of its value), then the values.
        /// </summary>
        private void ReadResourcesBlob(long blobStart, uint blobSize)
        {
            const uint ResourcesMagic = 0xBEEFCACE;

            Span<byte> magic = stackalloc byte[4];
            if (blobSize < 32 || !ReadAt(blobStart, magic) || BinaryPrimitives.ReadUInt32LittleEndian(magic) != ResourcesMagic)
            {
                return;
            }

            int headerBytes = (int)Math.Min(blobSize, MaxResourceHeaderBytes);
            if (totalBytes + headerBytes > MaxTotalBytes)
            {
                return;
            }
            totalBytes += headerBytes;

            byte[] data = new byte[headerBytes];
            if (!ReadAt(blobStart, data))
            {
                return;
            }

            ByteCursor cursor = new(data, 4);
            cursor.ReadInt32();                 // version of the header
            cursor.Skip(cursor.ReadInt32());    // the reader and resource set type names
            int version = cursor.ReadInt32();
            int count = cursor.ReadInt32();
            int typeCount = cursor.ReadInt32();
            if (version is not (1 or 2) || count < 0 || count > MaxManagedEntries || typeCount < 0 || typeCount > MaxResourceTypes)
            {
                return;
            }

            List<string> typeNames = [];
            for (int i = 0; i < typeCount; i++)
            {
                int nameLength = cursor.Read7BitInt();
                int namePosition = cursor.Position;
                cursor.Skip(nameLength);
                typeNames.Add(Encoding.UTF8.GetString(data, namePosition, nameLength));
            }

            // the hash and offset tables start on an 8 byte boundary
            cursor.Skip((8 - (cursor.Position & 7)) & 7);
            cursor.Skip(count * 8L);
            int dataSection = cursor.ReadInt32();
            if (dataSection < 0 || dataSection > blobSize)
            {
                return;
            }

            long blobEnd = blobStart + blobSize;
            for (int i = 0; i < count; i++)
            {
                if ((i & 0xFF) == 0)
                {
                    pauseCancelToken.WaitWhilePausedOrThrowIfCancellationRequested();
                }

                int nameBytes = cursor.Read7BitInt();
                if ((nameBytes & 1) != 0)
                {
                    return;
                }

                int namePosition = cursor.Position;
                cursor.Skip(nameBytes);
                string name = Encoding.Unicode.GetString(data, namePosition, nameBytes);
                int valueOffset = cursor.ReadInt32();

                AddText(blobStart + namePosition, BinaryStringEncoding.Utf16LE, name);

                if (valueOffset >= 0 && blobStart + dataSection + valueOffset < blobEnd)
                {
                    ReadResourceString(blobStart + dataSection + valueOffset, blobEnd, version, typeNames);
                }
            }
        }

        /// <summary>
        /// Reads the value of a resource if it is a string: a type, then a UTF-8 string with its length in bytes in front.
        /// Other types of resource (images, streams, serialized objects) are not text and are skipped.
        /// </summary>
        private void ReadResourceString(long position, long blobEnd, int version, List<string> typeNames)
        {
            const int StringTypeCode = 1;

            Span<byte> header = stackalloc byte[10];
            int available = (int)Math.Min(header.Length, blobEnd - position);
            if (available < 2 || !ReadAt(position, header[..available]))
            {
                return;
            }

            int offset = 0;
            if (!TryRead7BitInt(header[..available], ref offset, out int type))
            {
                return;
            }

            bool isString = version == 2 ? type == StringTypeCode :
                type >= 0 && type < typeNames.Count && typeNames[type].StartsWith("System.String", StringComparison.Ordinal);
            if (!isString || !TryRead7BitInt(header[..available], ref offset, out int byteCount) ||
                byteCount <= 0 || byteCount > MaxResourceBytes || position + offset + byteCount > blobEnd)
            {
                return;
            }

            byte[] bytes = new byte[byteCount];
            if (!ReadAt(position + offset, bytes) || !Utf8.IsValid(bytes))
            {
                return;
            }

            AddText(position + offset, BinaryStringEncoding.Utf8, Encoding.UTF8.GetString(bytes));
        }

        /// <summary>
        /// Finds the #US heap in the metadata, which holds the string literals of the code. Each is a compressed length
        /// in bytes, the UTF-16 characters, and a final byte that is 1 if any character is not plain Latin text.
        /// </summary>
        private void ReadUserStringHeap(long metadataOffset)
        {
            const uint MetadataSignature = 0x424A5342;
            const int NameBufferLength = 32;

            Span<byte> root = stackalloc byte[16];
            if (!ReadAt(metadataOffset, root) || BinaryPrimitives.ReadUInt32LittleEndian(root) != MetadataSignature)
            {
                return;
            }

            uint versionLength = BinaryPrimitives.ReadUInt32LittleEndian(root[12..]);
            long position = metadataOffset + 16 + versionLength;
            Span<byte> streamCount = stackalloc byte[4];
            if (versionLength > 1024 || !ReadAt(position, streamCount))
            {
                return;
            }

            int streams = BinaryPrimitives.ReadUInt16LittleEndian(streamCount[2..]);
            position += 4;

            Span<byte> entry = stackalloc byte[8 + NameBufferLength];
            for (int i = 0; i < streams && i < MaxMetadataStreams; i++)
            {
                int available = (int)Math.Min(entry.Length, length - position);
                if (available < 9 || !ReadAt(position, entry[..available]))
                {
                    return;
                }

                // the name is null terminated and padded to a multiple of 4 bytes
                ReadOnlySpan<byte> nameBytes = entry[8..available];
                int nameLength = nameBytes.IndexOf((byte)0);
                if (nameLength < 0)
                {
                    return;
                }

                if (nameBytes[..nameLength].SequenceEqual("#US"u8))
                {
                    uint heapOffset = BinaryPrimitives.ReadUInt32LittleEndian(entry);
                    uint heapSize = BinaryPrimitives.ReadUInt32LittleEndian(entry[4..]);
                    ParseUserStringHeap(metadataOffset + heapOffset, heapSize);
                    return;
                }

                position += 8 + ((nameLength + 4) & ~3);
            }
        }

        private void ParseUserStringHeap(long heapStart, uint heapSize)
        {
            if (heapSize < 2 || heapSize > MaxHeapBytes || heapStart + heapSize > length || totalBytes + heapSize > MaxTotalBytes)
            {
                return;
            }
            totalBytes += heapSize;

            byte[] heap = new byte[heapSize];
            if (!ReadAt(heapStart, heap))
            {
                return;
            }

            // the first entry is the empty string
            int position = 1;
            int entries = 0;
            while (position < heap.Length)
            {
                if ((++entries & 0xFFF) == 0)
                {
                    pauseCancelToken.WaitWhilePausedOrThrowIfCancellationRequested();
                }

                int first = heap[position];
                int size;
                if ((first & 0x80) == 0)
                {
                    size = first;
                    position += 1;
                }
                else if ((first & 0xC0) == 0x80 && position + 2 <= heap.Length)
                {
                    size = ((first & 0x3F) << 8) | heap[position + 1];
                    position += 2;
                }
                else if ((first & 0xE0) == 0xC0 && position + 4 <= heap.Length)
                {
                    size = ((first & 0x1F) << 24) | (heap[position + 1] << 16) | (heap[position + 2] << 8) | heap[position + 3];
                    position += 4;
                }
                else
                {
                    return;
                }

                if (size == 0)
                {
                    continue;
                }
                if (position + size > heap.Length)
                {
                    return;
                }

                int charBytes = (size - 1) & ~1;
                if (charBytes >= 2 * minLength)
                {
                    AddText(heapStart + position, BinaryStringEncoding.Utf16LE, Encoding.Unicode.GetString(heap, position, charBytes));
                }
                position += size;
            }
        }

        private static bool TryRead7BitInt(ReadOnlySpan<byte> data, ref int position, out int value)
        {
            value = 0;
            for (int shift = 0; shift < 35; shift += 7)
            {
                if (position >= data.Length)
                {
                    return false;
                }

                byte b = data[position++];
                value |= (b & 0x7F) << shift;
                if ((b & 0x80) == 0)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>A position in a byte array that throws <see cref="FormatException"/> instead of reading past the end.</summary>
        private sealed class ByteCursor(byte[] data, int position)
        {
            public int Position { get; private set; } = position;

            public int ReadInt32()
            {
                if (data.Length - Position < 4)
                {
                    throw new FormatException();
                }

                int value = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(Position));
                Position += 4;
                return value;
            }

            public int Read7BitInt()
            {
                int next = Position;
                if (!TryRead7BitInt(data, ref next, out int value) || value < 0)
                {
                    throw new FormatException();
                }

                Position = next;
                return value;
            }

            public void Skip(long count)
            {
                if (count < 0 || count > data.Length - Position)
                {
                    throw new FormatException();
                }

                Position += (int)count;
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
