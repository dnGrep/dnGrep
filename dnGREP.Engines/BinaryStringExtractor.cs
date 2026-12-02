using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Unicode;
using dnGREP.Common;

namespace dnGREP.Engines
{
    /// <summary>
    /// The encoding that was used to decode a string found in binary data.
    /// The numeric order is the tie-break priority, lowest first.
    /// </summary>
    public enum BinaryStringEncoding
    {
        /// <summary>UTF-8, which includes plain ASCII</summary>
        Utf8 = 0,
        Utf16LE = 1,
        Utf16BE = 2,
        /// <summary>A single-byte code page chosen by the caller</summary>
        CodePage = 3,
    }

    /// <summary>
    /// A text string found in binary data.
    /// </summary>
    /// <param name="Offset">Byte offset of the first byte of the string in the source data</param>
    /// <param name="ByteLength">Number of source bytes used by the string</param>
    /// <param name="TextEncoding">The encoding the string was decoded with</param>
    /// <param name="Text">The decoded text, without leading or trailing whitespace. May contain line breaks.</param>
    public readonly record struct ExtractedString(long Offset, int ByteLength, BinaryStringEncoding TextEncoding, string Text)
    {
        public long EndOffset => Offset + ByteLength;

        /// <summary>
        /// Gets the byte offset in the source data of the character at <paramref name="charIndex"/> of <see cref="Text"/>.
        /// </summary>
        public long GetByteOffset(int charIndex)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(charIndex);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(charIndex, Text.Length);

            return TextEncoding switch
            {
                BinaryStringEncoding.Utf8 => Offset + Encoding.UTF8.GetByteCount(Text.AsSpan(0, charIndex)),
                BinaryStringEncoding.Utf16LE or BinaryStringEncoding.Utf16BE => Offset + (long)charIndex * 2,
                _ => Offset + charIndex,
            };
        }
    }

    public sealed class BinaryStringExtractorOptions
    {
        /// <summary>
        /// Minimum number of non-whitespace characters in a string. Default 5.
        /// </summary>
        public int MinLength { get; init; } = 5;

        /// <summary>
        /// Minimum number of non-whitespace characters for a UTF-16 string that is mostly not Latin.
        /// Random binary data often decodes to valid CJK characters, so these need to be longer. Default 10.
        /// </summary>
        public int MinNonLatinLength { get; init; } = 10;

        /// <summary>
        /// Maximum number of characters in a string. Longer runs are split. Default 4096.
        /// </summary>
        public int MaxLength { get; init; } = 4096;

        /// <summary>
        /// Look for UTF-16 little endian and big endian strings. Default true.
        /// </summary>
        public bool IncludeUtf16 { get; init; } = true;

        /// <summary>
        /// Optional single-byte code page, such as 1252, to look for strings that are neither ASCII nor UTF-8.
        /// Null (the default) disables the search.
        /// </summary>
        public int? CodePage { get; init; }

        /// <summary>
        /// Read the string table and message table resources of exe and dll files, and the resources and string
        /// literals of .NET assemblies, which gives exact string boundaries. Needs a seekable stream positioned at
        /// the start of the file. Default true.
        /// </summary>
        public bool ReadPeResources { get; init; } = true;

        /// <summary>
        /// Number of bytes read from the stream at a time. Default 1 MB.
        /// </summary>
        public int ChunkSize { get; init; } = 1 << 20;
    }

    /// <summary>
    /// Finds text strings in binary data when the encoding is not known, much like the Sysinternals
    /// strings tool. The data is scanned as UTF-8 (and ASCII), UTF-16 LE and BE, and optionally a
    /// single-byte code page. Where strings found with different encodings overlap, the best one is
    /// kept. Strings are returned in order of increasing byte offset.
    /// </summary>
    public sealed class BinaryStringExtractor
    {
        // safety net only: normally the bytes carried to the next window are bounded by the maximum string length
        private const int MaxCarryBytes = 64 * 1024;

        private readonly int minLength;
        private readonly int minNonLatinLength;
        private readonly int maxLength;
        private readonly int chunkSize;
        private readonly bool includeUtf16;
        private readonly bool readPeResources;
        private readonly char[]? codePageTable;

        public BinaryStringExtractor() : this(new BinaryStringExtractorOptions())
        {
        }

        public BinaryStringExtractor(BinaryStringExtractorOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);

            minLength = Math.Max(options.MinLength, 1);
            minNonLatinLength = Math.Max(options.MinNonLatinLength, minLength);
            maxLength = Math.Max(options.MaxLength, minNonLatinLength * 2);
            chunkSize = Math.Max(options.ChunkSize, 16);
            includeUtf16 = options.IncludeUtf16;
            readPeResources = options.ReadPeResources;

            if (options.CodePage.HasValue)
            {
                codePageTable = BuildCodePageTable(options.CodePage.Value);
            }
        }

        /// <summary>
        /// Extracts the strings from the stream, starting at its current position. Offsets are positions in
        /// the stream (counted from zero at the current position if the stream is not seekable).
        /// </summary>
        public IEnumerable<ExtractedString> Extract(Stream stream, PauseCancelToken pauseCancelToken = default)
        {
            ArgumentNullException.ThrowIfNull(stream);

            PeResourceStrings? resources = readPeResources ?
                PeResourceReader.TryRead(stream, minLength, maxLength, pauseCancelToken) : null;

            IEnumerable<ExtractedString> scanned = Scan(stream, pauseCancelToken);
            return resources == null ? scanned : resources.Merge(scanned);
        }

        private IEnumerable<ExtractedString> Scan(Stream stream, PauseCancelToken pauseCancelToken)
        {
            long baseOffset = stream.CanSeek ? stream.Position : 0;
            byte[] buffer = new byte[chunkSize];
            int carryLength = 0;
            ScanState state = new(baseOffset);

            while (true)
            {
                pauseCancelToken.WaitWhilePausedOrThrowIfCancellationRequested();

                if (buffer.Length < carryLength + chunkSize)
                {
                    Array.Resize(ref buffer, carryLength + chunkSize);
                }

                int read = stream.ReadAtLeast(buffer.AsSpan(carryLength, chunkSize), chunkSize, throwOnEndOfStream: false);
                bool isFinal = read < chunkSize;
                int length = carryLength + read;

                List<ExtractedString> windowResults = ProcessWindow(buffer, length, baseOffset, isFinal, state, out int carryStart);
                foreach (ExtractedString result in windowResults)
                {
                    yield return result;
                }

                if (isFinal)
                {
                    yield break;
                }

                // keep the bytes of any string that might continue into the next chunk
                carryLength = length - carryStart;
                Buffer.BlockCopy(buffer, carryStart, buffer, 0, carryLength);
                baseOffset += carryStart;
            }
        }

        /// <summary>
        /// Extracts the strings from a block of bytes. Offsets are relative to the start of the block.
        /// </summary>
        public List<ExtractedString> Extract(ReadOnlySpan<byte> data)
        {
            byte[] buffer = data.ToArray();
            List<ExtractedString> scanned = ProcessWindow(buffer, buffer.Length, 0, true, new ScanState(0), out _);

            if (readPeResources && buffer.Length >= 0x40 && buffer[0] == 'M' && buffer[1] == 'Z')
            {
                using MemoryStream stream = new(buffer, false);
                PeResourceStrings? resources = PeResourceReader.TryRead(stream, minLength, maxLength);
                if (resources != null)
                {
                    return [.. resources.Merge(scanned)];
                }
            }
            return scanned;
        }

        /// <summary>
        /// Where each scanner resumes in the next window, and the candidates that are not yet final
        /// </summary>
        private sealed class ScanState
        {
            private const int ScannerCount = 6;
            public const int Utf8 = 0;
            public const int Utf16LEEven = 1;
            public const int Utf16LEOdd = 2;
            public const int Utf16BEEven = 3;
            public const int Utf16BEOdd = 4;
            public const int CodePage = 5;

            /// <summary>Absolute offsets. Each scanner keeps its own position so no completed run is scanned again.</summary>
            public long[] Resume { get; } = new long[ScannerCount];

            /// <summary>Candidates that may still be replaced by a better overlapping candidate</summary>
            public List<Candidate> Pending { get; set; } = [];

            public ScanState(long baseOffset)
            {
                Resume[Utf8] = baseOffset;
                Resume[Utf16LEEven] = baseOffset;
                Resume[Utf16LEOdd] = baseOffset + 1;
                Resume[Utf16BEEven] = baseOffset;
                Resume[Utf16BEOdd] = baseOffset + 1;
                Resume[CodePage] = baseOffset;
            }
        }

        private List<ExtractedString> ProcessWindow(byte[] buffer, int length, long baseOffset, bool isFinal, ScanState state, out int carryStart)
        {
            ReadOnlySpan<byte> data = buffer.AsSpan(0, length);
            List<Candidate> fresh = [];
            long[] resume = state.Resume;

            // The scanners stop near the end of a window that is not the last, and report where they
            // need to resume. The bytes from the earliest resume point on are kept for the next window.
            int carry = length;
            void Scanned(int slot, int resumeIndex)
            {
                resume[slot] = baseOffset + resumeIndex;
                carry = Math.Min(carry, resumeIndex);
            }

            int Start(int slot) => (int)(resume[slot] - baseOffset);

            Scanned(ScanState.Utf8, ScanUtf8(data, Start(ScanState.Utf8), isFinal, fresh));

            if (includeUtf16)
            {
                Scanned(ScanState.Utf16LEEven, ScanUtf16(data, Start(ScanState.Utf16LEEven), true, isFinal, fresh));
                Scanned(ScanState.Utf16LEOdd, ScanUtf16(data, Start(ScanState.Utf16LEOdd), true, isFinal, fresh));
                Scanned(ScanState.Utf16BEEven, ScanUtf16(data, Start(ScanState.Utf16BEEven), false, isFinal, fresh));
                Scanned(ScanState.Utf16BEOdd, ScanUtf16(data, Start(ScanState.Utf16BEOdd), false, isFinal, fresh));
            }

            if (codePageTable != null)
            {
                Scanned(ScanState.CodePage, ScanCodePage(data, Start(ScanState.CodePage), codePageTable, isFinal, fresh));
            }

            List<Candidate> candidates = state.Pending;
            foreach (Candidate c in fresh)
            {
                candidates.Add(c with { Start = c.Start + baseOffset });
            }

            // Candidates that start before the boundary are final. A candidate that straddles the boundary
            // could still be replaced by a better overlapping candidate found later, so it stays pending.
            long boundary = long.MaxValue;
            if (!isFinal)
            {
                carry = Math.Max(carry, length - MaxCarryBytes);
                boundary = baseOffset + carry;

                bool changed = true;
                while (changed)
                {
                    changed = false;
                    foreach (Candidate c in candidates)
                    {
                        if (c.Start < boundary && c.End > boundary)
                        {
                            boundary = c.Start;
                            changed = true;
                        }
                    }
                }

                for (int slot = 0; slot < resume.Length; slot++)
                {
                    resume[slot] = Math.Max(resume[slot], baseOffset + carry);
                }
            }
            else
            {
                carry = length;
            }

            carryStart = carry;

            List<Candidate> ready = [];
            List<Candidate> pending = [];
            foreach (Candidate c in candidates)
            {
                if (c.Start < boundary)
                    ready.Add(c);
                else
                    pending.Add(c);
            }
            state.Pending = pending;

            List<ExtractedString> results = [];
            foreach (Candidate c in Resolve(ready))
            {
                results.Add(new ExtractedString(c.Start, c.ByteLength, c.TextEncoding, c.Text));
            }
            return results;
        }

        /// <summary>
        /// Keeps the best candidates, discarding any that overlap a better one. Returns them sorted by offset.
        /// </summary>
        private static List<Candidate> Resolve(List<Candidate> candidates)
        {
            candidates.Sort(static (a, b) =>
            {
                int result = b.Score.CompareTo(a.Score);
                if (result != 0) return result;
                result = a.TextEncoding.CompareTo(b.TextEncoding);
                if (result != 0) return result;
                return a.Start.CompareTo(b.Start);
            });

            List<Candidate> accepted = [];
            foreach (Candidate c in candidates)
            {
                // accepted candidates do not overlap, so only the neighbors need checking
                int lo = 0, hi = accepted.Count;
                while (lo < hi)
                {
                    int mid = (lo + hi) / 2;
                    if (accepted[mid].Start < c.Start)
                        lo = mid + 1;
                    else
                        hi = mid;
                }

                if (lo > 0 && accepted[lo - 1].End > c.Start)
                    continue;
                if (lo < accepted.Count && accepted[lo].Start < c.End)
                    continue;

                accepted.Insert(lo, c);
            }
            return accepted;
        }

        #region Scanners

        private int ScanUtf8(ReadOnlySpan<byte> data, int start, bool isFinal, List<Candidate> output)
        {
            Run run = default;
            int i = start;
            while (i < data.Length)
            {
                if (!isFinal && i + 4 > data.Length)
                {
                    return run.Active ? run.Start : i;
                }

                byte b = data[i];
                Rune rune;
                int size;
                bool ok;
                if (b < 0x80)
                {
                    rune = new Rune(b);
                    size = 1;
                    ok = IsTextAscii(b);
                }
                else
                {
                    ok = Rune.DecodeFromUtf8(data[i..], out rune, out size) == OperationStatus.Done && IsTextRune(rune);
                }

                if (ok)
                {
                    if (run.Active && run.Chars + rune.Utf16SequenceLength > maxLength)
                    {
                        Flush(ref run, i, data, BinaryStringEncoding.Utf8, output);
                    }
                    if (!run.Active)
                    {
                        run.Begin(i);
                    }
                    run.Add(rune, false);
                    i += size;
                }
                else
                {
                    Flush(ref run, i, data, BinaryStringEncoding.Utf8, output);
                    i++;
                }
            }

            if (!isFinal)
            {
                return run.Active ? run.Start : i;
            }

            Flush(ref run, data.Length, data, BinaryStringEncoding.Utf8, output);
            return data.Length;
        }

        private int ScanUtf16(ReadOnlySpan<byte> data, int start, bool littleEndian, bool isFinal, List<Candidate> output)
        {
            BinaryStringEncoding encoding = littleEndian ? BinaryStringEncoding.Utf16LE : BinaryStringEncoding.Utf16BE;
            Run run = default;
            int i = start;
            while (i + 2 <= data.Length)
            {
                if (!isFinal && i + 4 > data.Length)
                {
                    return run.Active ? run.Start : i;
                }

                int unit = ReadUnit(data, i, littleEndian);
                Rune rune = default;
                int size = 2;
                bool ok;
                bool suspicious = false;

                if (char.IsHighSurrogate((char)unit))
                {
                    ok = false;
                    if (i + 4 <= data.Length)
                    {
                        int low = ReadUnit(data, i + 2, littleEndian);
                        if (char.IsLowSurrogate((char)low))
                        {
                            rune = new Rune((char)unit, (char)low);
                            size = 4;
                            ok = IsTextRune(rune) && !IsRareScript(rune.Value);
                        }
                    }
                }
                else if (char.IsLowSurrogate((char)unit))
                {
                    ok = false;
                }
                else
                {
                    rune = new Rune(unit);
                    ok = IsTextRune(rune) && !IsRareScript(unit);

                    suspicious = IsSuspiciousUnit(unit);
                }

                if (ok)
                {
                    if (run.Active && run.Chars + rune.Utf16SequenceLength > maxLength)
                    {
                        Flush(ref run, i, data, encoding, output);
                    }
                    if (!run.Active)
                    {
                        run.Begin(i);
                    }
                    run.Add(rune, suspicious);
                    i += size;
                }
                else
                {
                    Flush(ref run, i, data, encoding, output);
                    i += 2;
                }
            }

            if (!isFinal)
            {
                return run.Active ? run.Start : i;
            }

            Flush(ref run, i, data, encoding, output);
            return data.Length;
        }

        private int ScanCodePage(ReadOnlySpan<byte> data, int start, char[] table, bool isFinal, List<Candidate> output)
        {
            Run run = default;
            int i = start;
            while (i < data.Length)
            {
                if (!isFinal && i + 4 > data.Length)
                {
                    return run.Active ? run.Start : i;
                }

                char ch = table[data[i]];
                if (ch != 0)
                {
                    if (run.Active && run.Chars + 1 > maxLength)
                    {
                        Flush(ref run, i, data, BinaryStringEncoding.CodePage, output);
                    }
                    if (!run.Active)
                    {
                        run.Begin(i);
                    }
                    run.Add(new Rune(ch), false);
                }
                else
                {
                    Flush(ref run, i, data, BinaryStringEncoding.CodePage, output);
                }
                i++;
            }

            if (!isFinal)
            {
                return run.Active ? run.Start : i;
            }

            Flush(ref run, data.Length, data, BinaryStringEncoding.CodePage, output);
            return data.Length;
        }

        #endregion

        /// <summary>
        /// Ends the active run at byte index <paramref name="end"/> and keeps it as a candidate if it looks like text.
        /// </summary>
        private void Flush(ref Run run, int end, ReadOnlySpan<byte> data, BinaryStringEncoding encoding, List<Candidate> output)
        {
            if (!run.Active)
            {
                return;
            }

            Run r = run;
            run = default;

            if (r.NonWhitespace < minLength || r.LetterOrDigit == 0)
            {
                return;
            }

            ReadOnlySpan<byte> bytes = data[r.Start..end];

            bool isUtf16 = encoding is BinaryStringEncoding.Utf16LE or BinaryStringEncoding.Utf16BE;
            int required = 0;

            switch (encoding)
            {
                case BinaryStringEncoding.Utf16LE:
                case BinaryStringEncoding.Utf16BE:
                    required = r.Low * 2 >= r.Runes ? minLength : minNonLatinLength;
                    if (r.NonWhitespace < required || r.Suspicious * 2 >= r.Runes || r.PlainWeight < r.Runes * 0.8)
                    {
                        return;
                    }
                    break;

                case BinaryStringEncoding.CodePage:
                    // runs with no high bytes are found as ASCII, and valid UTF-8 is found by the UTF-8 scan
                    if (r.NonAscii == 0 || Utf8.IsValid(bytes))
                    {
                        return;
                    }
                    if (r.NonAscii * 4 > r.Runes)
                    {
                        // Text in a Cyrillic, Greek or similar code page is mostly high bytes, but random data read
                        // with that code page is not made of mostly letters in a consistent case
                        bool nonLatin = r.NonLatinLetters * 2 > r.NonAscii;
                        if (r.NonWhitespace < (nonLatin ? minNonLatinLength : minLength) ||
                            r.NonAsciiLetters * 5 < r.NonAscii * 4 ||
                            Math.Min(r.UpperCase, r.LowerCase) * 4 > r.UpperCase + r.LowerCase ||
                            r.LowerToUpper * 20 > r.UpperCase + r.LowerCase)
                        {
                            return;
                        }
                    }
                    break;
            }

            string text = Decode(bytes, encoding);

            // Non-Latin text read one byte off picks up a stray Latin-1 character or ideographic space from
            // the zero padding at its ends, so those are not kept at the ends of a non-Latin UTF-16 string.
            bool trimEdges = isUtf16 && r.Low * 2 < r.Runes;
            bool IsTrimmable(char c) => IsTrimChar(c) || (trimEdges && (char.IsWhiteSpace(c) || (c >= 0x80 && c <= 0xFF)));

            double score = r.Weight;
            int lead = 0;
            while (lead < text.Length && IsTrimmable(text[lead]))
            {
                score -= TrimmedWeight(text[lead], isUtf16);
                lead++;
            }
            int tail = text.Length;
            while (tail > lead && IsTrimmable(text[tail - 1]))
            {
                score -= TrimmedWeight(text[tail - 1], isUtf16);
                tail--;
            }

            if (isUtf16)
            {
                // Control bytes next to a string can pair up into a valid character of some other script
                while (tail - lead >= MinLengthForStrayTrim && IsStrayEdge(text.AsSpan(lead, tail - lead), true))
                {
                    score -= CharWeight(text[lead]);
                    lead++;
                }
                while (tail - lead >= MinLengthForStrayTrim && IsStrayEdge(text.AsSpan(lead, tail - lead), false))
                {
                    tail--;
                    score -= CharWeight(text[tail]);
                }
            }

            if (tail <= lead || (trimEdges && tail - lead < required))
            {
                return;
            }

            ReadOnlySpan<char> trimmed = text.AsSpan(lead, tail - lead);
            int start = r.Start + GetByteCount(text.AsSpan(0, lead), encoding);
            int byteLength = GetByteCount(trimmed, encoding);

            output.Add(new Candidate(start, byteLength, encoding, trimmed.ToString(), score));
        }

        private const int MinLengthForStrayTrim = 8;

        /// <summary>
        /// True if the first (or last) character is the only one of its non-Latin script in the text, and
        /// its neighbor is of a different script.
        /// </summary>
        private static bool IsStrayEdge(ReadOnlySpan<char> text, bool leading)
        {
            char edge = leading ? text[0] : text[^1];
            char neighbor = leading ? text[1] : text[^2];
            int group = ScriptGroup(edge);
            if (group == 0 || char.IsSurrogate(edge) || char.IsSurrogate(neighbor) || group == ScriptGroup(neighbor))
            {
                return false;
            }

            int count = 0;
            foreach (char c in text)
            {
                if (ScriptGroup(c) == group)
                {
                    count++;
                }
            }
            return count == 1;
        }

        /// <summary>Zero for Latin script and common punctuation, which can sit next to any script</summary>
        private static int ScriptGroup(int v)
        {
            if (IsLatin(v)) return 0;
            if (v >= 0x370 && v <= 0x52F) return 1;
            if (v >= 0x590 && v <= 0x6FF) return 2;
            if (v >= 0x900 && v <= 0x97F) return 3;
            if (v >= 0xE00 && v <= 0xE7F) return 4;
            if ((v >= 0x3000 && v <= 0x30FF) || (v >= 0x4E00 && v <= 0x9FFF) || (v >= 0xFF00 && v <= 0xFFEF)) return 5;
            if (v >= 0xAC00 && v <= 0xD7AF) return 6;
            return 7;
        }

        private static double TrimmedWeight(char c, bool isUtf16) =>
            isUtf16 && IsSuspiciousUnit(c) ? SuspiciousWeightOf(c) : CharWeight(c);

        private string Decode(ReadOnlySpan<byte> bytes, BinaryStringEncoding encoding)
        {
            switch (encoding)
            {
                case BinaryStringEncoding.Utf8:
                    return Encoding.UTF8.GetString(bytes);
                case BinaryStringEncoding.Utf16LE:
                    return Encoding.Unicode.GetString(bytes);
                case BinaryStringEncoding.Utf16BE:
                    return Encoding.BigEndianUnicode.GetString(bytes);
                default:
                    char[] table = codePageTable!;
                    return string.Create(bytes.Length, (bytes.ToArray(), table), static (span, state) =>
                    {
                        for (int idx = 0; idx < span.Length; idx++)
                        {
                            span[idx] = state.Item2[state.Item1[idx]];
                        }
                    });
            }
        }

        private static int GetByteCount(ReadOnlySpan<char> text, BinaryStringEncoding encoding)
        {
            return encoding switch
            {
                BinaryStringEncoding.Utf8 => Encoding.UTF8.GetByteCount(text),
                BinaryStringEncoding.Utf16LE or BinaryStringEncoding.Utf16BE => text.Length * 2,
                _ => text.Length,
            };
        }

        /// <summary>
        /// True for single-byte code pages in which the ASCII letters, digits and space keep their ASCII
        /// values. EBCDIC code pages are not supported.
        /// </summary>
        public static bool IsSupportedCodePage(Encoding encoding)
        {
            ArgumentNullException.ThrowIfNull(encoding);

            if (!encoding.IsSingleByte)
            {
                return false;
            }

            Span<byte> one = stackalloc byte[1];
            for (byte b = 0x20; b < 0x7F; b++)
            {
                bool alphanumeric = b == 0x20 || char.IsAsciiLetterOrDigit((char)b);
                if (!alphanumeric)
                {
                    continue;
                }

                one[0] = b;
                string s = encoding.GetString(one);
                if (s.Length != 1 || s[0] != (char)b)
                {
                    return false;
                }
            }
            return true;
        }

        private static char[] BuildCodePageTable(int codePage)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

            Encoding encoding;
            try
            {
                encoding = Encoding.GetEncoding(codePage);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
            {
                throw new ArgumentException($"Code page {codePage} is not available.", nameof(codePage), ex);
            }

            if (!IsSupportedCodePage(encoding))
            {
                throw new ArgumentException($"Code page {codePage} is not an ASCII-compatible single-byte encoding.", nameof(codePage));
            }

            char[] table = new char[256];
            Span<byte> one = stackalloc byte[1];
            for (int b = 0; b < 256; b++)
            {
                one[0] = (byte)b;
                string s = encoding.GetString(one);
                if (s.Length == 1 && !char.IsSurrogate(s[0]) && IsTextRune(new Rune(s[0])))
                {
                    table[b] = s[0];
                }
            }
            return table;
        }

        #region Character classification

        private static int ReadUnit(ReadOnlySpan<byte> data, int index, bool littleEndian)
        {
            return littleEndian ?
                data[index] | (data[index + 1] << 8) :
                (data[index] << 8) | data[index + 1];
        }

        private static bool IsPrintableAsciiByte(byte b) => b >= 0x20 && b < 0x7F;

        private static bool IsTextAscii(byte b) => IsPrintableAsciiByte(b) || b == '\t' || b == '\n' || b == '\r';

        internal static bool IsTrimChar(char c) => c is ' ' or '\t' or '\r' or '\n';

        /// <summary>
        /// Text characters are letters, marks, numbers, punctuation, symbols and spaces, plus tab, CR and LF.
        /// Other control characters, surrogates, private use, unassigned and the replacement character are binary.
        /// </summary>
        internal static bool IsTextRune(Rune rune)
        {
            int v = rune.Value;
            if (v < 0x80)
            {
                return v >= 0x20 && v < 0x7F || v == '\t' || v == '\n' || v == '\r';
            }

            if (v == 0xFFFD)
            {
                return false;
            }

            switch (Rune.GetUnicodeCategory(rune))
            {
                case System.Globalization.UnicodeCategory.Control:
                case System.Globalization.UnicodeCategory.Surrogate:
                case System.Globalization.UnicodeCategory.PrivateUse:
                case System.Globalization.UnicodeCategory.OtherNotAssigned:
                case System.Globalization.UnicodeCategory.LineSeparator:
                case System.Globalization.UnicodeCategory.ParagraphSeparator:
                    return false;
                default:
                    return true;
            }
        }

        /// <summary>
        /// A character above U+00FF with a zero low byte is what Latin UTF-16 text looks like when read with the
        /// wrong alignment or byte order, and a character whose two bytes are both printable ASCII is what ASCII
        /// data looks like when read as UTF-16 (kana excepted, as their low bytes are often ASCII letters).
        /// Genuine text only rarely has either.
        /// </summary>
        private static bool IsSuspiciousUnit(int unit)
        {
            if (unit < 0x100)
            {
                return false;
            }

            int high = unit >> 8;
            int low = unit & 0xFF;
            if (low == 0)
            {
                return true;
            }

            return high >= 0x22 && high < 0x7F && low >= 0x20 && low < 0x7F && !(unit >= 0x3000 && unit <= 0x30FF);
        }

        private static bool IsLatin(int v)
        {
            return v < 0x250 ||
                (v >= 0x1E00 && v <= 0x1EFF) ||
                (v >= 0x2000 && v <= 0x206F) ||
                (v >= 0x20A0 && v <= 0x20CF);
        }

        /// <summary>
        /// Characters of widely used scripts count for more than those of rare scripts, which is what
        /// data read with the wrong byte order tends to produce.
        /// </summary>
        private static double CharWeight(int v)
        {
            bool common = IsLatin(v) ||
                (v >= 0x370 && v <= 0x52F) ||    // Greek, Cyrillic
                (v >= 0x590 && v <= 0x6FF) ||    // Hebrew, Arabic
                (v >= 0x900 && v <= 0x97F) ||    // Devanagari
                (v >= 0xE00 && v <= 0xE7F) ||    // Thai
                (v >= 0x3000 && v <= 0x30FF) ||  // CJK symbols, Hiragana, Katakana
                (v >= 0x4E00 && v <= 0x9FFF) ||  // CJK unified ideographs
                (v >= 0xAC00 && v <= 0xD7AF) ||  // Hangul
                (v >= 0xFF00 && v <= 0xFFEF);    // Half and full width forms
            if (common)
                return 1.0;

            // rare in real text, but common in data read with the wrong byte order: the swapped
            // bytes of lower case Cyrillic are CJK extension A
            if ((v >= 0x3400 && v <= 0x4DBF) || (v >= 0x1F300 && v <= 0x1FAFF))
                return 0.5;

            return 0.3;
        }

        /// <summary>
        /// Binary data read as UTF-16 is mostly characters of rare scripts, so these end a UTF-16 string. That
        /// keeps control bytes next to a real string, which also pair up into valid characters, out of it.
        /// </summary>
        private static bool IsRareScript(int v) => CharWeight(v) < 0.5;

        #endregion

        // a unit with a zero low byte counts against a string; one with two ASCII bytes just does not count for it
        private static double SuspiciousWeightOf(int unit) => (unit & 0xFF) == 0 ? -1.0 : 0.0;

        private const double MixedScriptPenalty = 2.0;

        private struct Run
        {
            public bool Active;
            public int Start;
            /// <summary>Length in UTF-16 characters</summary>
            public int Chars;
            public int Runes;
            public int NonWhitespace;
            public int LetterOrDigit;
            /// <summary>Characters below U+0100, which is nearly all of Latin script text in UTF-16</summary>
            public int Low;
            public int NonAscii;
            /// <summary>Letters outside the Latin script</summary>
            public int NonLatinLetters;
            public int NonAsciiLetters;
            /// <summary>Upper and lower case letters: real text is consistently one case, apart from capitals that start words</summary>
            public int UpperCase;
            public int LowerCase;
            /// <summary>A lower case letter followed by an upper case one, which is rare in real text</summary>
            public int LowerToUpper;
            public int Suspicious;
            public double Weight;
            /// <summary>The weight without penalties, for judging whether the characters are from common scripts</summary>
            public double PlainWeight;
            private int previous;
            private bool previousLower;

            public void Begin(int start)
            {
                this = default;
                Active = true;
                Start = start;
            }

            public void Add(Rune rune, bool suspicious)
            {
                int v = rune.Value;
                Runes++;
                Chars += rune.Utf16SequenceLength;
                if (!Rune.IsWhiteSpace(rune)) NonWhitespace++;
                if (Rune.IsLetterOrDigit(rune)) LetterOrDigit++;
                if (v < 0x100) Low++;
                if (v >= 0x80)
                {
                    NonAscii++;
                    if (Rune.IsLetter(rune))
                    {
                        NonAsciiLetters++;
                        if (!IsLatin(v)) NonLatinLetters++;
                    }
                }

                bool upper = Rune.IsUpper(rune);
                bool lower = !upper && Rune.IsLower(rune);
                if (upper)
                {
                    UpperCase++;
                    if (previousLower) LowerToUpper++;
                }
                else if (lower)
                {
                    LowerCase++;
                }
                previousLower = lower;
                if (suspicious) Suspicious++;
                PlainWeight += CharWeight(v);
                Weight += suspicious ? SuspiciousWeightOf(v) : CharWeight(v);

                // an ASCII letter right next to a Greek, Cyrillic, Hebrew or Arabic letter is not a real word
                if (IsMixedScriptPair(previous, v))
                {
                    Weight -= MixedScriptPenalty;
                }
                previous = v;
            }

            private static bool IsMixedScriptPair(int a, int b)
            {
                return (IsForeignToMiddleScript(a) && IsMiddleScriptLetter(b)) || (IsMiddleScriptLetter(a) && IsForeignToMiddleScript(b));
            }

            private static bool IsForeignToMiddleScript(int v) =>
                (v >= 'A' && v <= 'Z') || (v >= 'a' && v <= 'z') || (v >= '0' && v <= '9') || (v < 0x80 && "@#$%^&*+=<>~|`{}".Contains((char)v, StringComparison.Ordinal));

            private static bool IsMiddleScriptLetter(int v) =>
                v >= 0x370 && v <= 0x6FF && Rune.IsLetter(new Rune(v));
        }

        private readonly record struct Candidate(long Start, int ByteLength, BinaryStringEncoding TextEncoding, string Text, double Score)
        {
            public long End => Start + ByteLength;
        }
    }
}
