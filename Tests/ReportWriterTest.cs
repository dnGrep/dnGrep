using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using dnGREP.Common;
using Xunit;

namespace Tests
{
    public class ReportWriterTest
    {
        private static GrepSearchResult Result(string? capture)
        {
            string text = capture + "bar";
            GrepMatch match = new(capture == "" ? "(f*)bar" : "(foo)?bar", 1, 0, text.Length, text);
            if (capture != null)
                match.AddGroup(new GrepCaptureGroup("1", 0, capture.Length, capture));

            return new GrepSearchResult { SearchResults = [new GrepLine(1, text, false, [match])] };
        }

        private static string WriteGroups(bool csv, List<GrepSearchResult> results, string separator, int limit = -1)
        {
            ReportOptions options = new(SearchType.Regex, ReportMode.Groups, includeFileInformation: false,
                trimWhitespace: false, filterUniqueValues: false, uniqueScope: UniqueScope.PerFile,
                outputOnSeparateLines: false, listItemSeparator: separator);

            return csv ? ReportWriter.GetResultsAsCSV(results, options, limit) :
                ReportWriter.GetResultsAsText(results, options, limit);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void GroupPreviewSkipsUnmatchedFilesWithoutLoadingTheirLines(bool csv)
        {
            string path = Path.GetTempFileName();
            try
            {
                File.WriteAllText(path, "bar");
                const string pattern = "(foo)?bar";
                GrepSearchResult unmatched = new(path, pattern, [new GrepMatch(pattern, 1, 0, 3, "bar")], Encoding.UTF8);

                string output = WriteGroups(csv, [Result("foo"), unmatched, Result(""), Result("foo")], ",", limit: 16);

                Assert.False(unmatched.HasSearchResults);
                Assert.Equal("foo" + Environment.NewLine + Environment.NewLine + "foo" + Environment.NewLine, output);
            }
            finally
            {
                File.Delete(path);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void UnmatchedGroupProducesNoOutput(bool csv)
        {
            Assert.Empty(WriteGroups(csv, [Result(null)], ","));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void UnmatchedGroupDoesNotTruncatePreviousFile(bool csv)
        {
            Assert.Equal("foo" + Environment.NewLine, WriteGroups(csv, [Result("foo"), Result(null)], "----"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void GroupsAcrossLinesKeepTheirSeparator(bool csv)
        {
            var result = Result("foo");
            result.SearchResults.AddRange(Result(null).SearchResults);
            result.SearchResults.AddRange(Result("foo").SearchResults);
            Assert.Equal("foo----foo" + Environment.NewLine, WriteGroups(csv, [result], "----"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void EmptyCaptureStillProducesAnEmptyLine(bool csv)
        {
            Assert.Equal(Environment.NewLine, WriteGroups(csv, [Result("")], ""));
        }
    }
}
