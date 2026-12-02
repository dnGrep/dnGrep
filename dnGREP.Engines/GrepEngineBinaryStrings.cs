using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using dnGREP.Common;
using NLog;

namespace dnGREP.Engines
{
    /// <summary>
    /// Searches binary files, such as dll and exe files, for text when the encoding is not known.
    /// The strings in the file are extracted and saved to a cache text file with <see cref="BinaryStringCache"/>,
    /// the text file is searched with the plain text search, and each result line is given the byte offset of
    /// the text in the binary file.
    /// </summary>
    /// <remarks>
    /// Not for hex searches. A hex search of a binary file uses <see cref="GrepEngineHex"/>.
    /// </remarks>
    public class GrepEngineBinaryStrings : GrepEngineBase, IGrepPluginEngine
    {
        private static readonly Logger logger = LogManager.GetCurrentClassLogger();

        private const string CacheFolderName = "dnGREP-BinaryStrings";

        private readonly BinaryStringExtractorOptions extractorOptions;
        private readonly GrepEnginePlainText plainTextEngine = new();

        public GrepEngineBinaryStrings() : this(new BinaryStringExtractorOptions())
        {
        }

        public GrepEngineBinaryStrings(BinaryStringExtractorOptions extractorOptions)
        {
            ArgumentNullException.ThrowIfNull(extractorOptions);
            this.extractorOptions = extractorOptions;
        }

        public List<string> DefaultFileExtensions => [];

        public bool IsSearchOnly => true;

        /// <summary>
        /// When true, the preview window shows the cache text file with the extracted strings.
        /// </summary>
        public bool PreviewPlainText { get; set; } = true;

        public bool ApplyStringMap { get; set; }

        public override bool Initialize(GrepEngineInitParams param, FileFilter filter, IPassword? passwordService)
        {
            plainTextEngine.Initialize(param, filter, passwordService);
            return base.Initialize(param, filter, passwordService);
        }

        public List<GrepSearchResult> Search(string filePath, string searchPattern, SearchType searchType,
            GrepSearchOption searchOptions, Encoding encoding, PauseCancelToken pauseCancelToken)
        {
            try
            {
                HashOption hashOption = GrepSettings.Instance.Get<HashOption>(GrepSettings.Key.CacheFileHashType);
                string cacheFileName = hashOption == HashOption.SizeTimestamp ?
                    Utils.GetTempTextFileName(new FileData(filePath)) :
                    Utils.GetTempTextFileName(filePath);

                using FileStream input = new(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, FileOptions.SequentialScan);
                return SearchStrings(input, filePath, GetCacheFilePath(cacheFileName),
                    searchPattern, searchType, searchOptions, pauseCancelToken);
            }
            catch (OperationCanceledException)
            {
                // expected exception
                return [];
            }
            catch (Exception ex)
            {
                logger.Error(ex, $"Failed to search inside the file: '{filePath}'");
                return [new(filePath, searchPattern, ex.Message, false)];
            }
        }

        // the stream version will get called if the file is in an archive
        public List<GrepSearchResult> Search(Stream input, FileData fileData, string searchPattern,
            SearchType searchType, GrepSearchOption searchOptions, Encoding encoding, PauseCancelToken pauseCancelToken)
        {
            try
            {
                string fileName = Path.GetFileName(fileData.FullName);

                HashOption hashOption = GrepSettings.Instance.Get<HashOption>(GrepSettings.Key.CacheFileHashType);
                string cacheFileName = hashOption == HashOption.SizeTimestamp ?
                    Utils.GetTempTextFileName(fileData) :
                    Utils.GetTempTextFileName(input, fileName);

                if (input.CanSeek)
                {
                    input.Seek(0, SeekOrigin.Begin);
                }

                List<GrepSearchResult> results = SearchStrings(input, fileData.FullName, GetCacheFilePath(cacheFileName),
                    searchPattern, searchType, searchOptions, pauseCancelToken);

                bool isInArchive = fileData.FullName.Contains(ArchiveDirectory.ArchiveSeparator, StringComparison.Ordinal);
                if (isInArchive)
                {
                    foreach (GrepSearchResult result in results)
                    {
                        result.FileNameDisplayed = fileData.FullName;
                    }
                }
                return results;
            }
            catch (OperationCanceledException)
            {
                // expected exception
                return [];
            }
            catch (Exception ex)
            {
                logger.Error(ex, $"Failed to search inside the file: '{fileData.FullName}'");
                return [new(fileData.FullName, searchPattern, ex.Message, false)];
            }
        }

        private static string GetCacheFilePath(string cacheFileName)
        {
            string cacheFolder = Path.Combine(Utils.GetCacheFolder(), CacheFolderName);
            Directory.CreateDirectory(cacheFolder);
            return Path.Combine(cacheFolder, cacheFileName);
        }

        private List<GrepSearchResult> SearchStrings(Stream input, string filePath, string cacheFilePath,
            string searchPattern, SearchType searchType, GrepSearchOption searchOptions, PauseCancelToken pauseCancelToken)
        {
            BinaryStringIndex index = BinaryStringCache.TryOpen(cacheFilePath, extractorOptions) ??
                BinaryStringCache.Create(input, cacheFilePath, extractorOptions, pauseCancelToken);

            pauseCancelToken.WaitWhilePausedOrThrowIfCancellationRequested();

            if (index.LineCount == 0)
            {
                // a file that has no text is not an error
                return [];
            }

            // the cache file is UTF-8, whatever the encoding of the strings in the binary file
            Encoding encoding = Encoding.UTF8;

            using FileStream textStream = new(cacheFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, FileOptions.SequentialScan);
            List<GrepSearchResult> results = plainTextEngine.Search(textStream, new FileData(cacheFilePath),
                searchPattern, searchType, searchOptions, encoding, pauseCancelToken);

            if (results.Count > 0)
            {
                textStream.Seek(0, SeekOrigin.Begin);
                using StreamReader streamReader = new(textStream, encoding, false, 4096, true);
                foreach (GrepSearchResult result in results)
                {
                    List<GrepLine> lines = Utils.GetLinesEx(streamReader, result.Matches, LinesBefore, LinesAfter, false);
                    SetByteOffsets(lines, index);
                    result.SearchResults = lines;

                    result.FileInfo = new(filePath);
                    result.IsReadOnlyFileType = true;
                    result.FileNameDisplayed = filePath;
                    result.FileNameReal = filePath;
                    if (PreviewPlainText)
                    {
                        result.FileInfo.TempFile = cacheFilePath;
                    }
                }
            }

            return results;
        }

        private static void SetByteOffsets(List<GrepLine> lines, BinaryStringIndex index)
        {
            foreach (GrepLine line in lines)
            {
                // the line numbers of the cache text file start at 1
                int lineIndex = line.LineNumber - 1;
                if (lineIndex >= 0 && lineIndex < index.LineCount)
                {
                    line.ByteOffset = index.GetOffset(lineIndex);
                }
            }
        }

        public bool Replace(string sourceFile, string destinationFile, string searchPattern, string replacePattern, SearchType searchType,
            GrepSearchOption searchOptions, Encoding encoding, IEnumerable<GrepMatch> replaceItems, PauseCancelToken pauseCancelToken)
        {
            throw new NotSupportedException("Replace is not supported for binary files.");
        }

        public Version? FrameworkVersion => Assembly.GetAssembly(typeof(IGrepEngine))?.GetName()?.Version;

        public void Unload()
        {
            // Do nothing
        }
    }
}
