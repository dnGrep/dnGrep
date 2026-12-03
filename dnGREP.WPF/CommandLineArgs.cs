using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using dnGREP.Common;
using dnGREP.Localization;
using NLog;
using Resources = dnGREP.Localization.Properties.Resources;

namespace dnGREP.WPF
{
    public partial class CommandLineArgs
    {
        private const string appName = "dnGREP.exe";
        private static readonly Logger logger = LogManager.GetCurrentClassLogger();

        public CommandLineArgs(string commandLine)
        {
            CommandLine = commandLine;

            if (!string.IsNullOrEmpty(commandLine) &&
                !commandLine.TrimEnd(' ', '\"').EndsWith(appName, StringComparison.OrdinalIgnoreCase))
            {
                logger.Info("Command line arguments: " + commandLine);
            }

            // Getting the arguments from Environment.GetCommandLineArgs() or StartupEventArgs 
            // does strange things with quoted strings, so parse them here:
            string[] args = SplitCommandLine(commandLine);
            Count = 0;
            if (args.Length > 0)
            {
                EvaluateArgs(args);
            }
        }

        public string CommandLine { get; private set; }

        public int Count { get; private set; }

        private static string[] SplitCommandLine(string line)
        {
            List<string> result = [];
            foreach (string arg in ParseLine(line))
            {
                string token = arg.Trim();
                if (!string.IsNullOrEmpty(token))
                {
                    result.Add(token);
                }
            }
            return result.Skip(1).ToArray(); // skip the app and return array of all strings
        }

        internal static IEnumerable<string> ParseLine(string input)
        {
            int startPosition = 0;
            bool isInQuotes = false;
            char prevChar = '\0';
            for (int currentPosition = 0; currentPosition < input.Length; currentPosition++)
            {
                // checking prevChar for quote allows this pattern:
                // -folder ""c:\folder 1";"c:\folder 2""

                if (input[currentPosition] == '\"' && prevChar != '\"')
                {
                    isInQuotes = !isInQuotes;
                }
                else if (input[currentPosition] == ' ' && !isInQuotes)
                {
                    yield return input[startPosition..currentPosition];
                    startPosition = currentPosition + 1;
                }

                prevChar = input[currentPosition];
            }

            string lastToken = input[startPosition..];
            if (!string.IsNullOrWhiteSpace(lastToken))
            {
                yield return lastToken;
            }
            else
            {
                yield break;
            }
        }

        private static readonly List<char> separators = [',', ';', '|'];

        public static string FormatPathArgs(string input)
        {
            if (input.IndexOfAny([.. separators]) > -1)
            {
                var parts = PathParser(input);
                for (int idx = 0; idx < parts.Count; idx++)
                {
                    var token = parts[idx];
                    string path = token.Path.StripQuotes();
                    path = QuoteIfNeeded(path);
                    parts[idx] = new(path, token.Separator);
                }

                StringBuilder sb = new();
                foreach (var part in parts)
                {
                    sb.Append(part.Path);
                    if (part.Separator != null)
                    {
                        if (part.Separator == '|')
                            sb.Append(' ').Append(part.Separator).Append(' ');
                        else
                            sb.Append(part.Separator);
                    }
                }
                return sb.ToString();
            }
            else
            {
                string path = input.StripQuotes();
                path = QuoteIfNeeded(path);
                return path;
            }
        }

        private static string QuoteIfNeeded(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return string.Empty;

            if (path.StartsWith('"', StringComparison.Ordinal) && path.EndsWith('"', StringComparison.Ordinal))
            {
                return path;
            }

            if (path.Contains(' ', StringComparison.Ordinal) ||
                path.Contains(',', StringComparison.Ordinal) ||
                path.Contains(';', StringComparison.Ordinal))
            {
                return "\"" + path + "\"";
            }

            return path;
        }

        private static List<PathToken> PathParser(string csvText)
        {
            List<PathToken> tokens = [];

            if (csvText.StartsWith('"', StringComparison.Ordinal) && csvText.EndsWith('"', StringComparison.Ordinal) && csvText.CountChar('"') == 2)
            {
                csvText = csvText.StripQuotes();
            }

            int last = -1;
            int current = 0;
            bool inText = false;

            while (current < csvText.Length)
            {
                switch (csvText[current])
                {
                    case '"':
                        inText = !inText; break;
                    case ',':
                    case ';':
                        char separator = csvText[current];
                        if (!inText && IsPathBreak(csvText, current + 1))
                        {
                            tokens.Add(new(csvText.Substring(last + 1, current - last).Trim(' ', ',', ';', '|'), separator));
                            last = current;
                        }
                        break;
                    default:
                        break;
                }
                current++;
            }

            if (last != csvText.Length - 1)
            {
                tokens.Add(new(csvText.Substring(last + 1).Trim(), null));
            }

            return tokens;
        }

        private record PathToken(string Path, char? Separator) { }

        private static bool IsPathBreak(string csvText, int index)
        {
            if (index < csvText.Length)
            {
                string next = csvText[index..];
                next = next.TrimStart();

                // is the next non-whitespace character a quote?
                if (next.StartsWith('"', StringComparison.Ordinal))
                {
                    return true;
                }

                // does the next string start with a path root?
                string? root = Path.GetPathRoot(next);
                if (!string.IsNullOrEmpty(root))
                {
                    // case for C: or C:\
                    if (root.Length > 1 && IsDriveLetter(root[0]) && root[1] == ':')
                    {
                        return true;
                    }

                    // case for \\ComputerName\SharedFolder or \\?\C:
                    if (root.StartsWith("\\\\", StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
                return false;
            }
            return false;
        }

        private static bool IsDriveLetter(char c)
        {
            return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
        }

        private static readonly HashSet<string> pathFlags = ["/f", "-f", "-folder"];

        private void EvaluateArgs(string[] args)
        {
            TextInfo ti = CultureInfo.InvariantCulture.TextInfo;

            for (int idx = 0; idx < args.Length; idx++)
            {
                string arg = args[idx];

                if (!string.IsNullOrEmpty(arg))
                {
                    // old style command line args
                    if (idx < 2 && !(arg.StartsWith('/', StringComparison.Ordinal) || arg.StartsWith('-', StringComparison.Ordinal)))
                    {
                        if (idx == 0)
                        {
                            SearchPath = FormatPathArgs(arg);
                            Count++;
                        }
                        else if (idx == 1)
                        {
                            SearchFor = arg.StripQuotes();
                            TypeOfSearch = SearchType.Regex;
                            ExecuteSearch = true;
                            Count++;
                        }
                    }
                    else
                    {
                        string value = string.Empty;
                        if (idx + 1 < args.Length && !string.IsNullOrEmpty(args[idx + 1]))
                        {
                            value = args[idx + 1];

                            if (pathFlags.Contains(arg.ToLowerInvariant()))
                            {
                                value = FormatPathArgs(value);
                            }
                            else
                            {
                                value = value.StripQuotes();
                            }
                        }

                        switch (arg.ToLowerInvariant())
                        {
                            case "/warmup":
                                WarmUp = true;
                                Count++;
                                break;

                            case "/registercontextmenu":
                                RegisterContextMenu = true;
                                Count++;
                                break;

                            case "/removecontextmenu":
                                RemoveContextMenu = true;
                                Count++;
                                break;

                            case "/sc":
                            case "-sc":
                            case "-script":
                                if (!string.IsNullOrWhiteSpace(value))
                                {
                                    Script = value;
                                    idx++;
                                    Count += 2;
                                }
                                else
                                {
                                    InvalidArgument = true;
                                    ShowHelp = true;
                                }

                                break;

                            case "/e":
                            case "-e":
                            case "-everything":
                                if (!string.IsNullOrWhiteSpace(value))
                                {
                                    Everything = value;
                                    idx++;
                                    Count += 2;
                                }
                                else
                                {
                                    InvalidArgument = true;
                                    ShowHelp = true;
                                }

                                break;

                            case "/e*":
                            case "-e*":
                            case "-everything*":
                                if (!string.IsNullOrWhiteSpace(value))
                                {
                                    // must be the last option on the command line,
                                    // except possibly the -searchfor* arg
                                    // will copy the remainder of the line
                                    int pos = CommandLine.IndexOf(arg, StringComparison.OrdinalIgnoreCase);
                                    if (pos > -1)
                                    {
                                        pos += arg.Length + 1;
                                        if (pos < CommandLine.Length)
                                        {
                                            string remainder = CommandLine.Substring(pos);
                                            int pos2 = remainder.ToLowerInvariant().IndexOf(" -searchfor* ", StringComparison.Ordinal);
                                            if (pos2 > -1)
                                            {
                                                Everything = remainder[..pos2];
                                                while (idx + 1 < args.Length && !args[idx + 1].ToLowerInvariant().Equals("-searchfor*", StringComparison.OrdinalIgnoreCase))
                                                {
                                                    idx++;
                                                }
                                                Count += 2;
                                            }
                                            else
                                            {
                                                Everything = remainder;
                                                idx = args.Length;
                                                Count += 2;
                                            }
                                        }
                                        else
                                        {
                                            InvalidArgument = true;
                                            ShowHelp = true;
                                        }
                                    }
                                }
                                else
                                {
                                    InvalidArgument = true;
                                    ShowHelp = true;
                                }

                                break;


                            case "/f":
                            case "-f":
                            case "-folder":
                                if (!string.IsNullOrWhiteSpace(value))
                                {
                                    if (!string.IsNullOrEmpty(SearchPath))
                                        SearchPath += ";" + value;
                                    else
                                        SearchPath = value;
                                    idx++;
                                    Count += 2;
                                }
                                else
                                {
                                    InvalidArgument = true;
                                    ShowHelp = true;
                                }

                                break;

                            case "/pm":
                            case "-pm":
                            case "-pathtomatch":
                                if (!string.IsNullOrWhiteSpace(value))
                                {
                                    NamePatternToInclude = value;
                                    idx++;
                                    Count += 2;
                                }
                                else
                                {
                                    InvalidArgument = true;
                                    ShowHelp = true;
                                }

                                break;

                            case "/pi":
                            case "-pi":
                            case "-pathtoignore":
                                if (!string.IsNullOrWhiteSpace(value))
                                {
                                    NamePatternToExclude = value;
                                    idx++;
                                    Count += 2;
                                }
                                else
                                {
                                    InvalidArgument = true;
                                    ShowHelp = true;
                                }

                                break;

                            case "/pt":
                            case "-pt":
                            case "-patterntype":
                                if (!string.IsNullOrWhiteSpace(value) &&
                                    Enum.TryParse(value, out FileSearchType tofs) &&
                                    Enum.IsDefined(tofs))
                                {
                                    TypeOfFileSearch = tofs;
                                    idx++;
                                    Count += 2;
                                }
                                else
                                {
                                    InvalidArgument = true;
                                    ShowHelp = true;
                                }
                                break;


                            case "/s":
                            case "-s":
                            case "-searchfor":
                                if (!string.IsNullOrWhiteSpace(value))
                                {
                                    SearchFor = value;
                                    ExecuteSearch = true;
                                    idx++;
                                    Count += 2;
                                }
                                else
                                {
                                    InvalidArgument = true;
                                    ShowHelp = true;
                                }

                                break;

                            case "/s*":
                            case "-s*":
                            case "-searchfor*":
                                if (!string.IsNullOrWhiteSpace(value))
                                {
                                    // must be the last option on the command line,
                                    // except possibly the -everything arg
                                    // will copy the remainder of the line
                                    int pos = CommandLine.IndexOf(arg, StringComparison.OrdinalIgnoreCase);
                                    if (pos > -1)
                                    {
                                        pos += arg.Length + 1;
                                        if (pos < CommandLine.Length)
                                        {
                                            string remainder = CommandLine.Substring(pos);
                                            int pos2 = remainder.ToLowerInvariant().IndexOf(" -everything* ", StringComparison.Ordinal);
                                            if (pos2 > -1)
                                            {
                                                SearchFor = remainder[..pos2];
                                                ExecuteSearch = true;
                                                while (idx + 1 < args.Length && !args[idx + 1].ToLowerInvariant().Equals("-everything*", StringComparison.OrdinalIgnoreCase))
                                                {
                                                    idx++;
                                                }
                                                Count += 2;
                                            }
                                            else
                                            {
                                                SearchFor = remainder;
                                                ExecuteSearch = true;
                                                idx = args.Length;
                                                Count += 2;
                                            }
                                        }
                                        else
                                        {
                                            InvalidArgument = true;
                                            ShowHelp = true;
                                        }
                                    }
                                }
                                else
                                {
                                    InvalidArgument = true;
                                    ShowHelp = true;
                                }

                                break;

                            case "/st":
                            case "-st":
                            case "-searchtype":
                                if (value != null && value.Equals("Soundex", StringComparison.OrdinalIgnoreCase))
                                {
                                    logger.Warn($"Using deprecated argument {arg} {value}. Use {arg} Fuzzy.");
                                    value = "Fuzzy";
                                }
                                if (!string.IsNullOrWhiteSpace(value) &&
                                    Enum.TryParse(value, out SearchType tos) &&
                                    Enum.IsDefined(tos))
                                {
                                    TypeOfSearch = tos;
                                    idx++;
                                    Count += 2;
                                }
                                else
                                {
                                    InvalidArgument = true;
                                    ShowHelp = true;
                                }
                                break;

                            case "/cs":
                            case "-cs":
                            case "-casesensitive":
                                if (!string.IsNullOrWhiteSpace(value) && bool.TryParse(ti.ToTitleCase(value), out bool caseSensitive))
                                {
                                    CaseSensitive = caseSensitive;
                                    idx++;
                                    Count += 2;
                                }
                                else
                                {
                                    InvalidArgument = true;
                                    ShowHelp = true;
                                }
                                break;

                            case "/ww":
                            case "-ww":
                            case "-wholeword":
                                if (!string.IsNullOrWhiteSpace(value) && bool.TryParse(ti.ToTitleCase(value), out bool wholeWord))
                                {
                                    WholeWord = wholeWord;
                                    idx++;
                                    Count += 2;
                                }
                                else
                                {
                                    InvalidArgument = true;
                                    ShowHelp = true;
                                }
                                break;

                            case "/ml":
                            case "-ml":
                            case "-multiline":
                                if (!string.IsNullOrWhiteSpace(value) && bool.TryParse(ti.ToTitleCase(value), out bool multiline))
                                {
                                    Multiline = multiline;
                                    idx++;
                                    Count += 2;
                                }
                                else
                                {
                                    InvalidArgument = true;
                                    ShowHelp = true;
                                }
                                break;

                            case "/dn":
                            case "-dn":
                            case "-dotasnewline":
                                if (!string.IsNullOrWhiteSpace(value) && bool.TryParse(ti.ToTitleCase(value), out bool dotAsNewline))
                                {
                                    DotAsNewline = dotAsNewline;
                                    idx++;
                                    Count += 2;
                                }
                                else
                                {
                                    InvalidArgument = true;
                                    ShowHelp = true;
                                }
                                break;

                            case "/bo":
                            case "-bo":
                            case "-booleanoperators":
                                if (!string.IsNullOrWhiteSpace(value) && bool.TryParse(ti.ToTitleCase(value), out bool booleanOperators))
                                {
                                    BooleanOperators = booleanOperators;
                                    idx++;
                                    Count += 2;
                                }
                                else
                                {
                                    InvalidArgument = true;
                                    ShowHelp = true;
                                }
                                break;

                            case "/mode":
                            case "-mode":
                            case "-reportmode":
                                if (!string.IsNullOrWhiteSpace(value) &&
                                    Enum.TryParse(value, out ReportMode rm) &&
                                    Enum.IsDefined(rm))
                                {
                                    ReportMode = rm;
                                    idx++;
                                    Count += 2;
                                }
                                else
                                {
                                    InvalidArgument = true;
                                    ShowHelp = true;
                                }
                                break;

                            case "/fi":
                            case "-fi":
                            case "-fileinformation":
                                if (!string.IsNullOrWhiteSpace(value) && bool.TryParse(ti.ToTitleCase(value), out bool fileInformation))
                                {
                                    IncludeFileInformation = fileInformation;
                                    idx++;
                                    Count += 2;
                                }
                                else
                                {
                                    InvalidArgument = true;
                                    ShowHelp = true;
                                }
                                break;

                            case "/trim":
                            case "-trim":
                            case "-trimwhitespace":
                                if (!string.IsNullOrWhiteSpace(value) && bool.TryParse(ti.ToTitleCase(value), out bool trim))
                                {
                                    TrimWhitespace = trim;
                                    idx++;
                                    Count += 2;
                                }
                                else
                                {
                                    InvalidArgument = true;
                                    ShowHelp = true;
                                }
                                break;

                            case "/unique":
                            case "-unique":
                            case "-uniqueValues":
                                if (!string.IsNullOrWhiteSpace(value) && bool.TryParse(ti.ToTitleCase(value), out bool unique))
                                {
                                    FilterUniqueValues = unique;
                                    idx++;
                                    Count += 2;
                                }
                                else
                                {
                                    InvalidArgument = true;
                                    ShowHelp = true;
                                }
                                break;

                            case "/scope":
                            case "-scope":
                            case "-uniquescope":
                                if (!string.IsNullOrWhiteSpace(value) &&
                                    Enum.TryParse(value, out UniqueScope scope) &&
                                    Enum.IsDefined(scope))
                                {
                                    UniqueScope = scope;
                                    idx++;
                                    Count += 2;
                                }
                                else
                                {
                                    InvalidArgument = true;
                                    ShowHelp = true;
                                }
                                break;

                            case "/sl":
                            case "-sl":
                            case "-separatelines":
                                if (!string.IsNullOrWhiteSpace(value) && bool.TryParse(ti.ToTitleCase(value), out bool separatelines))
                                {
                                    OutputOnSeparateLines = separatelines;
                                    idx++;
                                    Count += 2;
                                }
                                else
                                {
                                    InvalidArgument = true;
                                    ShowHelp = true;
                                }
                                break;

                            case "/sep":
                            case "-sep":
                            case "-listitemseparator":
                                if (!string.IsNullOrEmpty(value))
                                {
                                    ListItemSeparator = value;
                                    idx++;
                                    Count += 2;
                                }
                                else
                                {
                                    InvalidArgument = true;
                                    ShowHelp = true;
                                }

                                break;

                            case "/rpt":
                            case "-rpt":
                            case "-report":
                                if (!string.IsNullOrWhiteSpace(value))
                                {
                                    ReportPath = value;
                                    idx++;
                                    Count += 2;
                                }
                                else
                                {
                                    InvalidArgument = true;
                                    ShowHelp = true;
                                }
                                break;

                            case "/txt":
                            case "-txt":
                            case "-text":
                                if (!string.IsNullOrWhiteSpace(value))
                                {
                                    TextPath = value;
                                    idx++;
                                    Count += 2;
                                }
                                else
                                {
                                    InvalidArgument = true;
                                    ShowHelp = true;
                                }
                                break;

                            case "/csv":
                            case "-csv":
                                if (!string.IsNullOrWhiteSpace(value))
                                {
                                    CsvPath = value;
                                    idx++;
                                    Count += 2;
                                }
                                else
                                {
                                    InvalidArgument = true;
                                    ShowHelp = true;
                                }
                                break;

                            case "/x":
                            case "-x":
                            case "-exit":
                                Exit = true;
                                Count++;
                                break;

                            case "/h":
                            case "-h":
                            case "-help":
                            case "/v":
                            case "-v":
                            case "-version":
                                ShowHelp = true;
                                Count++;
                                break;

                            default:
                                InvalidArgument = true;
                                ShowHelp = true;
                                break;
                        }
                    }
                }
                if (ShowHelp || WarmUp || RegisterContextMenu || RemoveContextMenu)
                    break;
            }
        }

        public bool InvalidArgument { get; private set; }
        public bool WarmUp { get; private set; }
        public bool RegisterContextMenu { get; private set; }
        public bool RemoveContextMenu { get; private set; }
        public bool ShowHelp { get; private set; }
        public string? SearchFor { get; private set; }
        public string? SearchPath { get; private set; }
        public string? Everything { get; private set; }
        public SearchType? TypeOfSearch { get; private set; }
        public string? NamePatternToInclude { get; private set; }
        public string? NamePatternToExclude { get; private set; }
        public FileSearchType? TypeOfFileSearch { get; private set; }
        public bool? CaseSensitive { get; private set; }
        public bool? WholeWord { get; private set; }
        public bool? Multiline { get; private set; }
        public bool? DotAsNewline { get; private set; }
        public bool? BooleanOperators { get; private set; }
        public bool ExecuteSearch { get; private set; }
        public string? Script { get; private set; }
        public string? ReportPath { get; private set; }
        public string? TextPath { get; private set; }
        public string? CsvPath { get; private set; }
        public ReportMode? ReportMode { get; private set; }
        public bool? IncludeFileInformation { get; private set; }
        public bool? TrimWhitespace { get; private set; }
        public bool? FilterUniqueValues { get; private set; }
        public UniqueScope? UniqueScope { get; private set; }
        public bool? OutputOnSeparateLines { get; private set; }
        public string? ListItemSeparator { get; private set; }

        public bool Exit { get; private set; }

        public void ApplyArgs()
        {
            if (!string.IsNullOrWhiteSpace(SearchPath))
            {
                GrepSettings.Instance.Set(GrepSettings.Key.SearchFolder, SearchPath);
            }

            if (!string.IsNullOrWhiteSpace(Everything))
            {
                GrepSettings.Instance.Set(GrepSettings.Key.TypeOfFileSearch, FileSearchType.Everything);
                GrepSettings.Instance.Set(GrepSettings.Key.SearchFolder, Everything);
            }

            if (!string.IsNullOrWhiteSpace(SearchFor))
            {
                GrepSettings.Instance.Set(GrepSettings.Key.SearchFor, SearchFor);
            }

            if (!string.IsNullOrWhiteSpace(NamePatternToInclude))
            {
                GrepSettings.Instance.Set(GrepSettings.Key.FilePattern, NamePatternToInclude);
            }

            if (!string.IsNullOrWhiteSpace(NamePatternToExclude))
            {
                GrepSettings.Instance.Set(GrepSettings.Key.FilePatternIgnore, NamePatternToExclude);
            }

            if (TypeOfSearch.HasValue)
            {
                GrepSettings.Instance.Set(GrepSettings.Key.TypeOfSearch, TypeOfSearch.Value);
            }

            if (TypeOfFileSearch.HasValue)
            {
                GrepSettings.Instance.Set(GrepSettings.Key.TypeOfFileSearch, TypeOfFileSearch.Value);
            }

            if (CaseSensitive.HasValue)
            {
                GrepSettings.Instance.Set(GrepSettings.Key.CaseSensitive, CaseSensitive.Value);
            }

            if (WholeWord.HasValue)
            {
                GrepSettings.Instance.Set(GrepSettings.Key.WholeWord, WholeWord.Value);
            }

            if (Multiline.HasValue)
            {
                GrepSettings.Instance.Set(GrepSettings.Key.Multiline, Multiline.Value);
            }

            if (DotAsNewline.HasValue)
            {
                GrepSettings.Instance.Set(GrepSettings.Key.Singleline, DotAsNewline.Value);
            }

            if (BooleanOperators.HasValue)
            {
                GrepSettings.Instance.Set(GrepSettings.Key.BooleanOperators, BooleanOperators.Value);
            }

            if (ReportMode.HasValue)
            {
                GrepSettings.Instance.Set(GrepSettings.Key.ReportMode, ReportMode);
            }

            if (IncludeFileInformation.HasValue)
            {
                GrepSettings.Instance.Set(GrepSettings.Key.IncludeFileInformation, IncludeFileInformation);
            }

            if (TrimWhitespace.HasValue)
            {
                GrepSettings.Instance.Set(GrepSettings.Key.TrimWhitespace, TrimWhitespace);
            }

            if (FilterUniqueValues.HasValue)
            {
                GrepSettings.Instance.Set(GrepSettings.Key.FilterUniqueValues, FilterUniqueValues);
            }

            if (UniqueScope.HasValue)
            {
                GrepSettings.Instance.Set(GrepSettings.Key.UniqueScope, UniqueScope);
            }

            if (OutputOnSeparateLines.HasValue)
            {
                GrepSettings.Instance.Set(GrepSettings.Key.OutputOnSeparateLines, OutputOnSeparateLines);
            }

            if (!string.IsNullOrEmpty(ListItemSeparator))
            {
                GrepSettings.Instance.Set(GrepSettings.Key.ListItemSeparator, ListItemSeparator);
            }
        }

        public static string GetHelpString()
        {
            string assemblyVersion = Assembly.GetExecutingAssembly()?.GetName()?.Version?.ToString() ?? string.Empty;
            string buildDate = AboutViewModel.AssemblyBuildDate?.ToString(CultureInfo.CurrentCulture) ?? string.Empty;

            StringBuilder sb = new();

            sb.AppendLine(Resources.Help_CmdLineHeader).AppendLine();
            sb.AppendLine(TranslationSource.Format(Resources.Help_CmdLineVersion, assemblyVersion, buildDate)).AppendLine();
            sb.AppendLine(Resources.Help_CmdLineUsage).AppendLine();
            sb.AppendLine(Resources.Help_CmdLineExample1).AppendLine();
            sb.AppendLine(Resources.Help_CmdLineExample2).AppendLine();
            sb.AppendLine(Resources.Help_CmdLineDefaultArguments).AppendLine();
            sb.AppendLine(Resources.Help_CmdLineArguments).AppendLine();
            sb.AppendLine(Resources.Help_CmdLineScript).AppendLine();
            sb.AppendLine(Resources.Help_CmdLineFolder).AppendLine();
            sb.AppendLine(Resources.Help_CmdLineEverything).AppendLine();
            sb.AppendLine(Resources.Help_CmdLineEverythingVerbatim).AppendLine();
            sb.AppendLine(Resources.Help_CmdLinePathToMatch).AppendLine();
            sb.AppendLine(Resources.Help_CmdLinePathToIgnore).AppendLine();
            sb.AppendLine(Resources.Help_CmdLinePatternType).AppendLine();
            sb.AppendLine(Resources.Help_CmdLineSearchFor).AppendLine();
            sb.AppendLine(Resources.Help_CmdLineSearchForVerbatim).AppendLine();
            sb.AppendLine(Resources.Help_CmdLineSearchType).AppendLine();
            sb.AppendLine(Resources.Help_CmdLineCaseSensitive).AppendLine();
            sb.AppendLine(Resources.Help_CmdLineWholeWord).AppendLine();
            sb.AppendLine(Resources.Help_CmdLineMultiline).AppendLine();
            sb.AppendLine(Resources.Help_CmdLineDotAsNewline).AppendLine();
            sb.AppendLine(Resources.Help_CmdLineBooleanOperators).AppendLine();
            sb.AppendLine(Resources.Help_CmdLineReportMode).AppendLine();
            sb.AppendLine(Resources.Help_CmdLineFileInformation).AppendLine();
            sb.AppendLine(Resources.Help_CmdLineTrimWhitespace).AppendLine();
            sb.AppendLine(Resources.Help_CmdLineUniqueValues).AppendLine();
            sb.AppendLine(Resources.Help_CmdLineUniqueScope).AppendLine();
            sb.AppendLine(Resources.Help_CmdLineSeparateLines).AppendLine();
            sb.AppendLine(Resources.Help_CmdLineListItemSeparator).AppendLine();
            sb.AppendLine(Resources.Help_CmdLineReport).AppendLine();
            sb.AppendLine(Resources.Help_CmdLineTextReport).AppendLine();
            sb.AppendLine(Resources.Help_CmdLineCSVReport).AppendLine();
            sb.AppendLine(Resources.Help_CmdLineExit);

            return sb.ToString();
        }
    }
}
