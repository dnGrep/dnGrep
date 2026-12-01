using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using dnGREP.Common;

namespace dnGREP.Engines
{
    /// <summary>
    /// Maps each line of a strings cache text file to the byte offset of that line's first character
    /// in the binary file the strings were extracted from.
    /// </summary>
    public sealed class BinaryStringIndex
    {
        private readonly long[] offsets;
        private readonly byte[] encodings;

        internal BinaryStringIndex(long[] offsets, byte[] encodings)
        {
            this.offsets = offsets;
            this.encodings = encodings;
        }

        public int LineCount => offsets.Length;

        /// <summary>
        /// Gets the byte offset in the binary file of the first character of a line.
        /// </summary>
        /// <param name="lineIndex">Zero-based line index in the cache text file</param>
        public long GetOffset(int lineIndex) => offsets[lineIndex];

        /// <summary>
        /// Gets the encoding the text of a line was found with.
        /// </summary>
        /// <param name="lineIndex">Zero-based line index in the cache text file</param>
        public BinaryStringEncoding GetEncoding(int lineIndex) => (BinaryStringEncoding)encodings[lineIndex];
    }

    /// <summary>
    /// Writes the strings extracted from a binary file to a UTF-8 text file, and the byte offset of every
    /// line to a companion index file, so the text file can be searched with the plain text search and the
    /// matches reported by their position in the binary file.
    /// </summary>
    /// <remarks>
    /// Each extracted string starts a new line. A string that contains line breaks is split so there is one
    /// cache line per physical line, and every line has its own byte offset. Lines end with CR LF.
    /// The index file is written last and records the length of the text file and the extraction settings,
    /// so a cache that is incomplete, was changed, or was made with other settings is not used.
    /// </remarks>
    public static class BinaryStringCache
    {
        private const int Magic = 0x53424744; // "DGBS"
        private const int FormatVersion = 1;
        // increment when a change to the extractor changes the strings it finds
        private const int ExtractorVersion = 4;
        private const int RecordSize = sizeof(long) + sizeof(byte);
        private const string IndexExtension = ".idx";
        private const string LineEnd = "\r\n";

        // with a byte order mark, so other tools detect the encoding of the text file
        private static readonly UTF8Encoding TextEncoding = new(true);

        /// <summary>
        /// Gets the path of the index file that goes with a cache text file.
        /// </summary>
        public static string GetIndexPath(string textPath) => Path.ChangeExtension(textPath, IndexExtension);

        /// <summary>
        /// Opens the index of an existing cache, or returns null if the cache does not exist or is not valid
        /// for the extraction options.
        /// </summary>
        public static BinaryStringIndex? TryOpen(string textPath, BinaryStringExtractorOptions options)
        {
            ArgumentException.ThrowIfNullOrEmpty(textPath);
            ArgumentNullException.ThrowIfNull(options);

            string indexPath = GetIndexPath(textPath);
            try
            {
                FileInfo textInfo = new(textPath);
                if (!textInfo.Exists || !File.Exists(indexPath))
                {
                    return null;
                }

                using FileStream stream = new(indexPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                using BinaryReader reader = new(stream, Encoding.UTF8);

                if (reader.ReadInt32() != Magic ||
                    reader.ReadInt32() != FormatVersion ||
                    reader.ReadString() != GetSettingsKey(options) ||
                    reader.ReadInt64() != textInfo.Length)
                {
                    return null;
                }

                int lineCount = reader.ReadInt32();
                if (lineCount < 0 || stream.Length - stream.Position != (long)lineCount * RecordSize)
                {
                    return null;
                }

                byte[] records = reader.ReadBytes(lineCount * RecordSize);
                if (records.Length != lineCount * RecordSize)
                {
                    return null;
                }

                long[] offsets = new long[lineCount];
                byte[] encodings = new byte[lineCount];
                for (int i = 0; i < lineCount; i++)
                {
                    ReadOnlySpan<byte> record = records.AsSpan(i * RecordSize, RecordSize);
                    offsets[i] = BinaryPrimitives.ReadInt64LittleEndian(record);
                    encodings[i] = record[sizeof(long)];
                }
                return new BinaryStringIndex(offsets, encodings);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return null;
            }
        }

        /// <summary>
        /// Extracts the strings from the stream and writes the cache text and index files, replacing any
        /// existing cache. Nothing is left behind if the operation is canceled or fails.
        /// </summary>
        /// <param name="source">The binary data, read from its current position</param>
        /// <param name="textPath">Path of the text file to create. The index file is created next to it.</param>
        public static BinaryStringIndex Create(Stream source, string textPath, BinaryStringExtractorOptions options,
            PauseCancelToken pauseCancelToken = default)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentException.ThrowIfNullOrEmpty(textPath);
            ArgumentNullException.ThrowIfNull(options);

            string? folder = Path.GetDirectoryName(textPath);
            if (!string.IsNullOrEmpty(folder))
            {
                Directory.CreateDirectory(folder);
            }

            string indexPath = GetIndexPath(textPath);
            string suffix = $".{Guid.NewGuid():N}.tmp";
            string tempTextPath = textPath + suffix;
            string tempIndexPath = indexPath + suffix;

            try
            {
                List<long> offsets = [];
                List<byte> encodings = [];
                WriteText(source, tempTextPath, options, offsets, encodings, pauseCancelToken);

                long textLength = new FileInfo(tempTextPath).Length;
                WriteIndex(tempIndexPath, GetSettingsKey(options), textLength, offsets, encodings);

                // the index is the last file moved: it makes the cache valid
                File.Move(tempTextPath, textPath, true);
                File.Move(tempIndexPath, indexPath, true);

                return new BinaryStringIndex([.. offsets], [.. encodings]);
            }
            catch (IOException)
            {
                // another search may have just created the same cache and still have it open
                BinaryStringIndex? existing = TryOpen(textPath, options);
                if (existing != null)
                {
                    return existing;
                }
                throw;
            }
            finally
            {
                TryDelete(tempTextPath);
                TryDelete(tempIndexPath);
            }
        }

        private static void WriteText(Stream source, string path, BinaryStringExtractorOptions options,
            List<long> offsets, List<byte> encodings, PauseCancelToken pauseCancelToken)
        {
            BinaryStringExtractor extractor = new(options);

            using StreamWriter writer = new(path, false, TextEncoding);
            foreach (ExtractedString extracted in extractor.Extract(source, pauseCancelToken))
            {
                ReadOnlySpan<char> text = extracted.Text;
                int start = 0;
                while (start < text.Length)
                {
                    int lineBreak = text[start..].IndexOfAny('\r', '\n');
                    int length = lineBreak < 0 ? text.Length - start : lineBreak;

                    writer.Write(text.Slice(start, length));
                    writer.Write(LineEnd);
                    offsets.Add(extracted.GetByteOffset(start));
                    encodings.Add((byte)extracted.TextEncoding);

                    if (lineBreak < 0)
                    {
                        break;
                    }

                    start += length;
                    start += text[start] == '\r' && start + 1 < text.Length && text[start + 1] == '\n' ? 2 : 1;
                }
            }
        }

        private static void WriteIndex(string path, string settingsKey, long textLength,
            List<long> offsets, List<byte> encodings)
        {
            byte[] records = new byte[offsets.Count * RecordSize];
            for (int i = 0; i < offsets.Count; i++)
            {
                Span<byte> record = records.AsSpan(i * RecordSize, RecordSize);
                BinaryPrimitives.WriteInt64LittleEndian(record, offsets[i]);
                record[sizeof(long)] = encodings[i];
            }

            using FileStream stream = new(path, FileMode.Create, FileAccess.Write, FileShare.None);
            using BinaryWriter writer = new(stream, Encoding.UTF8);
            writer.Write(Magic);
            writer.Write(FormatVersion);
            writer.Write(settingsKey);
            writer.Write(textLength);
            writer.Write(offsets.Count);
            writer.Write(records);
        }

        /// <summary>
        /// Identifies the extraction settings that change which strings are found
        /// </summary>
        private static string GetSettingsKey(BinaryStringExtractorOptions options)
        {
            return string.Create(CultureInfo.InvariantCulture,
                $"v{ExtractorVersion};min={options.MinLength};minNonLatin={options.MinNonLatinLength};max={options.MaxLength};utf16={options.IncludeUtf16};pe={options.ReadPeResources};cp={options.CodePage?.ToString(CultureInfo.InvariantCulture) ?? "-"}");
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // a leftover temp file is cleaned up with the rest of the cache
            }
        }
    }
}
