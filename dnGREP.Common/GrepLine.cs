using System;
using System.Collections.Generic;
using System.Globalization;

namespace dnGREP.Common
{
    public class GrepLine : IComparable<GrepLine>, IComparable
    {
        public GrepLine(int number, string text, bool context, List<GrepMatch>? matches)
        {
            LineNumber = number;
            LineText = text;
            IsContext = context;
            if (matches == null)
                Matches = [];
            else
                Matches = matches;
        }

        public int PageNumber { get; set; } = -1;

        public int LineNumber { get; set; }

        public string LineText { get; }

        public bool IsContext { get; } = false;
        public bool IsHexFile { get; set; }

        /// <summary>
        /// Byte offset in a binary file of the first character of the line, for text found by
        /// extracting the strings from the file; -1 for all other lines. When set, it is shown
        /// in place of the line number.
        /// </summary>
        public long ByteOffset { get; set; } = -1;

        public bool HasByteOffset => ByteOffset >= 0;

        /// <summary>
        /// The <see cref="ByteOffset"/> as hexadecimal: 8 digits, or 16 for offsets above 4 GB
        /// </summary>
        public string FormattedByteOffset => ByteOffset > uint.MaxValue ?
            ByteOffset.ToString("X16", CultureInfo.InvariantCulture) :
            ByteOffset.ToString("X8", CultureInfo.InvariantCulture);

        /// <summary>
        /// Set only for lines of a replacement log (old line, new line, note); None for search results
        /// </summary>
        public ReplaceLogLineKind LogKind { get; set; } = ReplaceLogLineKind.None;

        /// <summary>
        /// Highlighted ranges for replacement log lines; null for search results
        /// </summary>
        public IReadOnlyList<ReplaceLogSpan>? LogSpans { get; set; }

        public List<GrepMatch> Matches { get; }


        /// <summary>
        /// Gets or sets the line number from a display view of the file
        /// clipped to show only matched lines and context lines, or
        /// expanded to show lines inserted above in a diff view
        /// Returns the normal line number if not set
        /// </summary>
        public int DisplayFileLineNumber
        {
            get { return _displayFileLineNumber > -1 ? _displayFileLineNumber : LineNumber; }
            set { _displayFileLineNumber = value; }
        }
        private int _displayFileLineNumber = -1;

        public override string ToString()
        {
            return string.Format("{0}. {1} ({2})", LineNumber, LineText, IsContext);
        }

        #region IComparable<GrepLine> Members

        public int CompareTo(GrepLine? other)
        {
            if (other == null)
                return 1;
            else
                return LineNumber.CompareTo(other.LineNumber);
        }

        #endregion

        #region IComparable Members

        public int CompareTo(object? obj)
        {
            if (obj == null)
                return 1;
            if (obj is GrepLine line)
                return LineNumber.CompareTo(line.LineNumber);
            else
                return 1;
        }

        #endregion
    }
}
