using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using dnGREP.Common;
using dnGREP.Engines;
using dnGREP.Localization;
using dnGREP.Localization.Properties;
using ICSharpCode.AvalonEdit.Highlighting;
using NetDiff;

namespace dnGREP.WPF
{
    /// <summary>
    /// View model for the replace dialog
    /// </summary>
    public partial class ReplaceViewModel : CultureAwareViewModel
    {
        public event EventHandler? LoadFile;
        public event EventHandler? ReplaceMatch;
        public event EventHandler? CloseTrue;

        private int fileIndex = -1;
        private int matchIndex = -1;
        private static bool beenInitialized;

        static ReplaceViewModel()
        {
            Initialize();
        }

        public static void Initialize()
        {
            if (beenInitialized) return;

            beenInitialized = true;
            KeyBindingManager.RegisterCommand(KeyCategory.Replace, nameof(ReplaceAllCommand), "Replace_ReplaceInAllFiles", "F10");
            KeyBindingManager.RegisterCommand(KeyCategory.Replace, nameof(ReplaceRemainingCommand), "Replace_Remaining", string.Empty);            
            KeyBindingManager.RegisterCommand(KeyCategory.Replace, nameof(PrevFileCommand), "Replace_PreviousFile", "Control+PageUp");
            KeyBindingManager.RegisterCommand(KeyCategory.Replace, nameof(NextFileCommand), "Replace_NextFile", "Control+PageDown");
            KeyBindingManager.RegisterCommand(KeyCategory.Replace, nameof(ReplaceAllInFileCommand), "Replace_ReplaceInFile", "Control+A");
            KeyBindingManager.RegisterCommand(KeyCategory.Replace, nameof(UndoFileCommand), "Replace_UndoFile", "Control+T");
            KeyBindingManager.RegisterCommand(KeyCategory.Replace, nameof(PrevMatchCommand), "Replace_Previous", "Control+Left");
            KeyBindingManager.RegisterCommand(KeyCategory.Replace, nameof(NextMatchCommand), "Replace_Next", "Control+Right");
            KeyBindingManager.RegisterCommand(KeyCategory.Replace, nameof(ReplaceMatchCommand), "Replace_ReplaceButton", "Control+R");
            KeyBindingManager.RegisterCommand(KeyCategory.Replace, nameof(UndoMatchCommand), "Replace_Undo", "Control+U");
            KeyBindingManager.RegisterCommand(KeyCategory.Replace, nameof(ExternalDiffCommand), "Replace_OpenFileCompare", string.Empty);
        }

        public ReplaceViewModel()
        {
            var items = ThemedHighlightingManager.Instance.HighlightingNames;
            var grouping = items.OrderBy(s => s)
                .GroupBy(s => s[0])
                .Select(g => new { g.Key, Items = g.ToArray() });

            string noneItem = Resources.Replace_SyntaxNone;
            SyntaxItems.Add(new MenuItemViewModel(noneItem, true,
                new RelayCommand(p => CurrentSyntax = noneItem)));

            foreach (var group in grouping)
            {
                var parent = new MenuItemViewModel(group.Key.ToString(), null);
                SyntaxItems.Add(parent);

                foreach (var child in group.Items)
                {
                    parent.Children.Add(new MenuItemViewModel(child, true,
                        new RelayCommand(p => CurrentSyntax = child)));
                }
            }

            CurrentSyntax = Resources.Replace_SyntaxNone;
            ApplicationFontFamily = GrepSettings.Instance.Get<string>(GrepSettings.Key.ApplicationFontFamily);
            ReplaceFormFontSize = GrepSettings.Instance.Get<double>(GrepSettings.Key.ReplaceFormFontSize);
            ResultsFontFamily = GrepSettings.Instance.Get<string>(GrepSettings.Key.ResultsFontFamily);

            IsFullDialog = GrepSettings.Instance.Get<bool>(GrepSettings.Key.ShowFullReplaceDialog);

            PreviewShowingReplacements = GrepSettings.Instance.Get<bool>(GrepSettings.Key.PreviewShowingReplacements);
            RestoreLastModifiedDate = GrepSettings.Instance.Get<bool>(GrepSettings.Key.RestoreLastModifiedDate);

            foreach (KeyBindingInfo kbi in KeyBindingManager.GetCommandGestures(KeyCategory.Replace))
            {
                PropertyInfo? pi = GetType().GetProperty(kbi.CommandName, BindingFlags.Instance | BindingFlags.Public);
                if (pi != null && pi.GetValue(this) is RelayCommand cmd)
                {
                    InputBindings.Add(KeyBindingManager.CreateKeyBinding(cmd, kbi.KeyGesture));
                }
            }
        }

        // matches the user moved past without marking; compared by reference because matches compare by position
        private readonly HashSet<GrepMatch> skippedMatches = new(ReferenceEqualityComparer.Instance);
        private GrepMatch? lastSelectedMatch;

        private void SkipUnmarkedInCurrentFile()
        {
            if (SelectedSearchResult != null)
            {
                foreach (var m in SelectedSearchResult.Matches)
                {
                    if (!m.ReplaceMatch)
                        skippedMatches.Add(m);
                }
            }
        }

        public void SelectNextFile()
        {
            if (SearchResults != null && fileIndex < SearchResults.Count - 1)
            {
                SkipUnmarkedInCurrentFile();
                fileIndex++;
                FileNumber++;

                SelectedSearchResult = SearchResults[fileIndex];

                FormatFileStatus();
                FormatFileReplaceStatus();

                matchIndex = -1;
                if (IsFullDialog)
                {
                    SelectNextMatch();
                }
            }
        }

        private void SelectPrevFile()
        {
            if (SearchResults != null && fileIndex > 0)
            {
                SkipUnmarkedInCurrentFile();
                fileIndex--;
                FileNumber--;

                SelectedSearchResult = SearchResults[fileIndex];

                FormatFileStatus();
                FormatFileReplaceStatus();

                matchIndex = -1;
                if (IsFullDialog)
                {
                    SelectNextMatch();
                }
            }
        }

        private void FormatFileStatus()
        {
            var item = SelectedSearchResult;
            if (item != null)
            {
                string matchStr = string.Empty;
                string lineStr = string.Empty;
                int matchCount = item.Matches.Count;
                if (matchCount > 0)
                {
                    var lineCount = item.Matches.Where(r => r.LineNumber > 0)
                       .Select(r => r.LineNumber).Distinct().Count();

                    matchStr = matchCount.ToString("N0", CultureInfo.CurrentCulture);
                    lineStr = lineCount.ToString("N0", CultureInfo.CurrentCulture);
                }

                string formattedText = TranslationSource.Format(Resources.Replace_FileNumberOfCountName,
                   FileNumber, FileCount, item.FileNameReal, matchStr, lineStr);

                if (item.IsReadOnly)
                {
                    formattedText += " " + Resources.Replace_ReadOnly;
                }

                FileStatus = formattedText;
            }
            else
            {
                FileStatus = string.Empty;
            }
        }

        private void FormatFileReplaceStatus()
        {
            var item = SelectedSearchResult;
            if (item != null)
            {
                string matchStr = string.Empty;
                string replaceStr = string.Empty;
                int matchCount = item.Matches.Count;
                int replaceCount = 0;
                if (matchCount > 0)
                {
                    replaceCount = item.Matches.Count(r => r.ReplaceMatch);
                }

                matchStr = matchCount.ToString("N0", CultureInfo.CurrentCulture);
                replaceStr = replaceCount.ToString("N0", CultureInfo.CurrentCulture);

                string formattedText = TranslationSource.Format(Resources.Replace_NumberOfMatchesMarkedForReplacement,
                   replaceStr, matchStr);

                if (item.IsReadOnly)
                {
                    formattedText += " " + Resources.Replace_ReadOnly;
                }

                FileReplaceStatus = formattedText;
            }
            else
            {
                FileReplaceStatus = string.Empty;
            }
        }

        /// <summary>
        /// Moves to the next match, going on to the first match of the next file after the last
        /// match of a file.  When there is no next match anywhere, the review is complete: the
        /// current (last) match stays selected, <see cref="ReviewComplete"/> is set so the window
        /// can say so, and ReplaceMatch is raised so the replacement log counts that last match
        /// as decided (it would not otherwise, since the selection does not change).
        /// </summary>
        private void SelectNextMatch()
        {
            if (SelectedSearchResult != null && IndividualReplaceEnabled)
            {
                if (matchIndex < SelectedSearchResult.Matches.Count - 1)
                {
                    matchIndex++;
                    SelectedGrepMatch = SelectedSearchResult.Matches[matchIndex];
                }
                else if (SearchResults != null && fileIndex < SearchResults.Count - 1)
                {
                    SelectNextFile();
                }
                else
                {
                    ReviewComplete = true;
                    ReplaceMatch?.Invoke(this, EventArgs.Empty);
                }
            }
        }

        private void SelectPrevMatch()
        {
            if (SelectedSearchResult != null && IndividualReplaceEnabled)
            {
                if (matchIndex > 0)
                {
                    matchIndex--;
                    SelectedGrepMatch = SelectedSearchResult.Matches[matchIndex];
                }
                else
                {
                    SelectPrevFile();
                }
            }
        }

        internal void MoveToMatch(int line, int column)
        {
            if (SelectedSearchResult != null && IndividualReplaceEnabled)
            {
                var lineMatch = SelectedSearchResult.SearchResults.Where(sr => sr.LineNumber == line)
                    .SelectMany(sr => sr.Matches)
                    .FirstOrDefault(m => m.DisplayStartLocation <= column && column <= m.EndPosition);

                if (lineMatch != null)
                {
                    var match = SelectedSearchResult.Matches.FirstOrDefault(m => m.FileMatchId == lineMatch.FileMatchId);
                    if (match != null)
                    {
                        matchIndex = SelectedSearchResult.Matches.IndexOf(match);
                        SelectedGrepMatch = match;
                    }
                }
            }
        }

        public ObservableCollectionEx<InputBinding> InputBindings { get; } = [];

        public IHighlightingDefinition? HighlightingDefinition =>
            ThemedHighlightingManager.Instance.GetDefinition(CurrentSyntax);

        public ObservableCollection<MenuItemViewModel> SyntaxItems { get; } = [];

        public Encoding Encoding { get; private set; } = Encoding.UTF8;

        public List<int> LineNumbers { get; } = [];

        public string FileText { get; private set; } = string.Empty;

        public DiffModel? DiffModel { get; private set; }

        [ObservableProperty]
        private bool previewShowingReplacements = false;

        partial void OnPreviewShowingReplacementsChanged(bool value)
        {
            GrepSettings.Instance.Set(GrepSettings.Key.PreviewShowingReplacements, PreviewShowingReplacements);
            OnSelectedSearchResultChanged(SelectedSearchResult);
        }

        [ObservableProperty]
        private List<GrepSearchResult>? searchResults = null;
        partial void OnSearchResultsChanged(List<GrepSearchResult>? value)
        {
            FileNumber = 0;
            FileCount = SearchResults?.Count ?? 0;
            fileIndex = -1;
        }

        [ObservableProperty]
        private GrepSearchResult? selectedSearchResult = null;
        partial void OnSelectedSearchResultChanged(GrepSearchResult? value)
        {
            IndividualReplaceEnabled = false;

            if (IsFullDialog && SelectedSearchResult != null)
            {
                CurrentSyntax = Resources.Replace_SyntaxNone; // by default, turn off syntax highlighting (easier to see the match highlights)
                Encoding = SelectedSearchResult.Encoding;
                LineNumbers.Clear();
                FileText = string.Empty;
                DiffModel = null;
                IndividualReplaceEnabled = true;
                string newLine = !string.IsNullOrEmpty(SelectedSearchResult.EOL) ? SelectedSearchResult.EOL : "\n";

                FileInfo fileInfo = new(SelectedSearchResult.FileNameReal);
                if (Utils.IsBinary(SelectedSearchResult.FileNameReal))
                {
                    FileText = Resources.Replace_ErrorThisIsABinaryFile;
                    IndividualReplaceEnabled = false;
                }
                else if (SelectedSearchResult.Matches.Count > 5000)
                {
                    FileText = Resources.Replace_ThisFileContainsTooManyMatchesForIndividualReplace;
                    IndividualReplaceEnabled = false;
                }
                else if (PreviewShowingReplacements)
                {
                    StringBuilder sb = new();
                    using (FileStream inputStream = File.Open(SelectedSearchResult.FileNameReal, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    {
                        using StreamReader readStream = new(inputStream, Encoding, false, 4096, true);
                        using EolReader eolReader = new(readStream);

                        string? lineText;
                        while (!eolReader.EndOfStream)
                        {
                            lineText = eolReader.ReadLine();
                            if (lineText != null)
                            {
                                sb.Append(lineText);
                            }
                        }
                    }

                    GenerateDiffPreview(sb.ToString());

                    if (DiffModel != null)
                    {
                        sb.Clear();
                        int lineNumber = 0;
                        int lineCount = 0;
                        for (int idx = 0; idx < DiffModel.Lines.Count; idx++)
                        {
                            DiffPiece piece = DiffModel.Lines[idx];
                            string? line = piece.Text;
                            lineCount++;

                            if (piece.Position == null) // Deleted line
                                lineNumber++;
                            else
                                lineNumber = piece.Position.Value;

                            GrepLine? grepLine = SelectedSearchResult.SearchResults
                                .FirstOrDefault(sr => sr.LineNumber == lineNumber);
                            if (grepLine != null)
                            {
                                // this adjusts the location of the grep line in the newText 
                                // and accounting for all the inserted lines above it.
                                grepLine.DisplayFileLineNumber = lineCount;
                            }

                            if (line != null && line.Length > 7990 && grepLine != null)
                            {
                                sb.Append(ChopLongLines(line, grepLine, piece)).Append(newLine);
                                if (++idx < DiffModel.Lines.Count)
                                {
                                    piece = DiffModel.Lines[idx];
                                    line = piece.Text;
                                    if (line != null)
                                    {
                                        // for the replace line, fix up the grepLine
                                        // data to show the replacement text
                                        List<GrepMatch> matches = [];
                                        int offset = 0;
                                        foreach (var m in grepLine.Matches)
                                        {
                                            string replaceText = ReplaceWith;
                                            string matchText = m.RegexMatchValue;
                                            if (TypeOfSearch == SearchType.Regex &&
                                                !string.IsNullOrEmpty(matchText) &&
                                                !string.IsNullOrEmpty(replaceText))
                                            {
                                                // if the replace text contains captures,
                                                // need to generate the replace text to get
                                                // the correct length
                                                replaceText = Regex.Replace(matchText, SearchFor, ReplaceWith);
                                            }

                                            matches.Add(new(m.SearchPattern, m.LineNumber,
                                                m.StartLocation + offset, replaceText.Length));

                                            // adjust for the different lengths of the
                                            // original and replacement text
                                            offset -= m.Length - replaceText.Length;
                                        }
                                        var replaceLine = new GrepLine(grepLine.LineNumber,
                                            line, false, matches);

                                        sb.Append(ChopLongLines(line, replaceLine, piece)).Append(newLine);
                                    }
                                }
                            }
                            else
                            {
                                sb.Append(line).Append(newLine);
                            }
                        }
                    }

                    FileText = sb.ToString().TrimEndOfLine();
                }
                else
                {
                    if (fileInfo.Length > 50000)
                    {
                        // Large files:  
                        // Use the already parsed matches and context lines only
                        // and map the original line numbers to clipped file

                        StringBuilder sb = new();
                        int tempLineNum = 1;
                        foreach (var line in SelectedSearchResult.SearchResults)
                        {
                            line.DisplayFileLineNumber = tempLineNum;

                            string lineText = line.LineText;
                            if (lineText.Length > 7990)
                            {
                                lineText = ChopLongLines(line.LineText, line, null);
                            }

                            sb.Append(lineText).Append(newLine);
                            LineNumbers.Add(line.LineNumber);

                            tempLineNum++;
                        }
                        FileText = sb.ToString();
                    }
                    else
                    {
                        StringBuilder sb = new();
                        using (FileStream inputStream = File.Open(SelectedSearchResult.FileNameReal, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                        {
                            using StreamReader readStream = new(inputStream, Encoding, false, 4096, true);
                            using EolReader eolReader = new(readStream);
                            string? lineText;
                            int lineNum = 1;
                            while (!eolReader.EndOfStream)
                            {
                                lineText = eolReader.ReadLine();
                                if (lineText != null)
                                {
                                    if (lineText.Length > 7990)
                                    {
                                        GrepLine? grepLine = SelectedSearchResult.SearchResults
                                            .FirstOrDefault(sr => sr.LineNumber == lineNum);

                                        if (grepLine != null)
                                        {
                                            lineText = ChopLongLines(lineText, grepLine, null);
                                        }
                                    }

                                    sb.Append(lineText);
                                }
                            }
                        }

                        FileText = sb.ToString();
                    }
                }

                LoadFile?.Invoke(this, EventArgs.Empty);
            }
        }

        private string ChopLongLines(string lineText, GrepLine grepLine, DiffPiece? piece)
        {
            if (grepLine.Matches.Count == 0)
            {
                return lineText;
            }

            // initial implementation, remove the sub-piece coloring
            // past where the line is chopped
            List<DiffPiece> pieces = [];
            if (piece != null)
            {
                pieces = piece.SubPieces;
            }

            StringBuilder sb = new();
            int maxLineLength = 8000 - 10;
            int matchCount = grepLine.Matches.Count;
            int matchCharacters = grepLine.Matches.Sum(m => m.Length);
            int ellipsisCharacters = BigEllipsisColorizer.ellipsis.Length * (matchCount + 1);
            int startContext = 40;
            int contextChars = Math.Min(100,
                (maxLineLength - matchCharacters - ellipsisCharacters - startContext) / matchCount / 2);

            // position of the last character captured from the lineText
            int position = 0;

            GrepMatch first = grepLine.Matches[0];
            if (first.StartLocation > contextChars)
            {
                sb.Append(lineText.AsSpan(0, startContext));
                sb.Append(BigEllipsisColorizer.ellipsis);
                position = startContext;

                RemoveSubPieces(pieces, position);
            }

            for (int idx = 0; idx < grepLine.Matches.Count; idx++)
            {
                GrepMatch match = grepLine.Matches[idx];
                GrepMatch? nextMatch = null;
                if (idx < grepLine.Matches.Count - 1)
                {
                    nextMatch = grepLine.Matches[idx + 1];
                }

                // context before
                int ctxStart = Math.Max(position, match.StartLocation - contextChars);
                sb.Append(lineText.AsSpan(ctxStart, match.StartLocation - ctxStart));
                position = match.StartLocation;

                // the match itself
                match.DisplayStartLocation = sb.Length;
                sb.Append(lineText.AsSpan(match.StartLocation, match.Length));
                position += match.Length;

                // context after
                if (nextMatch != null && nextMatch.StartLocation < position + contextChars)
                {
                    // the context between will be added by the next match
                }
                else if (nextMatch != null && nextMatch.StartLocation < position + 2 * contextChars)
                {
                    // add trailing context, but no ellipsis
                    // the rest of the context will be added by the next match
                    sb.Append(lineText.AsSpan(position, contextChars));
                    position += contextChars;
                }
                else if (position + contextChars < lineText.Length)
                {
                    sb.Append(lineText.AsSpan(position, contextChars));
                    sb.Append(BigEllipsisColorizer.ellipsis);
                    position += contextChars;

                    RemoveSubPieces(pieces, position);
                }
                else // at end of line
                {
                    sb.Append(lineText.AsSpan(position, lineText.Length - position));
                    position = lineText.Length;
                }
            }

            if (position < lineText.Length)
            {
                position = Math.Max(position, lineText.Length - 10);
                sb.Append(lineText.AsSpan(position, lineText.Length - position));
            }

            return sb.ToString();
        }

        private void RemoveSubPieces(List<DiffPiece> pieces, int position)
        {
            int last = -1;
            int endOffset = 0;
            foreach (var piece in pieces)
            {
                endOffset += string.IsNullOrEmpty(piece.Text) ? 0 : piece.Text.Length;
                if (endOffset > position && piece.Position != null)
                {
                    last = piece.Position.Value;
                    break;
                }
            }
            if (last > 0)
            {
                pieces.RemoveAll(p => p.Position >= last);
            }
        }

        public SearchType TypeOfSearch { get; set; }

        public GrepSearchOption SearchOptions { get; set; }

        /// <summary>
        /// True after the user has moved past the last match of the last file.  Cleared when the
        /// selection moves to another match, or the last match's mark is undone.
        /// </summary>
        [ObservableProperty]
        private bool reviewComplete;

        private GrepMatch? selectedGrepMatch = null;
        // matches compare by position, so identical files would look unchanged: compare by reference
        public GrepMatch? SelectedGrepMatch
        {
            get => selectedGrepMatch;
            set
            {
                if (!ReferenceEquals(selectedGrepMatch, value))
                {
                    OnPropertyChanging();
                    selectedGrepMatch = value;
                    OnSelectedGrepMatchChanged(value);
                    OnPropertyChanged();
                }
            }
        }

        private void OnSelectedGrepMatchChanged(GrepMatch? value)
        {
            ReviewComplete = false;

            if (lastSelectedMatch != null && !ReferenceEquals(lastSelectedMatch, value) && !lastSelectedMatch.ReplaceMatch)
            {
                skippedMatches.Add(lastSelectedMatch);
            }
            lastSelectedMatch = value;

            if (SelectedGrepMatch != null && SelectedSearchResult != null)
            {
                var lineMatch = SelectedSearchResult.SearchResults
                    .FirstOrDefault(sr => sr.Matches.Any(m => m.FileMatchId == SelectedGrepMatch.FileMatchId));

                if (lineMatch != null)
                {
                    LineNumber = lineMatch.DisplayFileLineNumber;

                    ColNumber = lineMatch.Matches
                        .Where(m => m.FileMatchId == SelectedGrepMatch.FileMatchId)
                        .Select(m => m.DisplayStartLocation).FirstOrDefault();
                }
            }
        }

        [ObservableProperty]
        private bool isFullDialog = true;
        partial void OnIsFullDialogChanged(bool value)
        {
            DialogSize = IsFullDialog ? new Size(980, 800) : new Size(680, 360);
        }

        [ObservableProperty]
        private Size dialogSize = new(980, 800);

        [ObservableProperty]
        private string searchFor = string.Empty;

        [ObservableProperty]
        private string replaceWith = string.Empty;

        [ObservableProperty]
        private string fileStatus = string.Empty;

        [ObservableProperty]
        private string fileReplaceStatus = string.Empty;

        [ObservableProperty]
        private int fileCount = 0;
        partial void OnFileCountChanged(int value)
        {
            FormatFileStatus();
        }

        [ObservableProperty]
        private int fileNumber = 0;
        partial void OnFileNumberChanged(int value)
        {
            FormatFileStatus();
        }

        [ObservableProperty]
        private string currentSyntax = string.Empty;
        partial void OnCurrentSyntaxChanged(string value)
        {
            SelectCurrentSyntax(value);
        }

        [ObservableProperty]
        private int lineNumber;

        [ObservableProperty]
        private int colNumber;

        [ObservableProperty]
        private bool individualReplaceEnabled;

        [ObservableProperty]
        private bool restoreLastModifiedDate = false;
        partial void OnRestoreLastModifiedDateChanged(bool value)
        {
            GrepSettings.Instance.Set(GrepSettings.Key.RestoreLastModifiedDate, RestoreLastModifiedDate);
        }

        [ObservableProperty]
        private string applicationFontFamily = SystemFonts.MessageFontFamily.Source;

        [ObservableProperty]
        private double replaceFormFontSize;

        [ObservableProperty]
        private string resultsFontFamily = GrepSettings.DefaultMonospaceFontFamily;

        private void SelectCurrentSyntax(string syntaxName)
        {
            // creates a radio group for all the syntax context menu items
            foreach (var item in SyntaxItems)
            {
                if (item.IsCheckable)
                {
                    item.IsChecked = item.Header.Equals(syntaxName, StringComparison.Ordinal);
                }

                foreach (var child in item.Children)
                {
                    child.IsChecked = child.Header.Equals(syntaxName, StringComparison.Ordinal);
                }
            }
        }

        #region Commands

        private void ReplaceAll()
        {
            if (SearchResults != null)
            {
                foreach (GrepSearchResult gsr in SearchResults)
                {
                    foreach (var m in gsr.Matches)
                        m.ReplaceMatch = true;
                }
                FormatFileReplaceStatus();

                ReplaceMatch?.Invoke(this, EventArgs.Empty);
            }

            CloseTrue?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>
        /// The Remaining button: marks the match under the cursor and every match after it
        /// (rest of this file, then all later files) for replacement and closes with OK.
        /// Decisions already made on earlier matches, and on matches before the cursor in this file,
        /// are left alone. With no match selected it starts at the beginning of the current file.
        /// </summary>
        private void ReplaceRemaining()
        {
            if (SearchResults != null)
            {
                int startFile = Math.Max(fileIndex, 0);
                for (int i = startFile; i < SearchResults.Count; i++)
                {
                    GrepSearchResult gsr = SearchResults[i];
                    int first = 0;
                    if (i == fileIndex && SelectedGrepMatch != null)
                    {
                        first = Math.Max(gsr.Matches.FindIndex(m => ReferenceEquals(m, SelectedGrepMatch)), 0);
                    }
                    for (int j = first; j < gsr.Matches.Count; j++)
                    {
                        var match = gsr.Matches[j];
                        // the selected match is always replaced; matches already skipped stay skipped
                        if (ReferenceEquals(match, SelectedGrepMatch) || !skippedMatches.Contains(match))
                            match.ReplaceMatch = true;
                    }
                }
                FormatFileReplaceStatus();

                ReplaceMatch?.Invoke(this, EventArgs.Empty);
            }

            CloseTrue?.Invoke(this, EventArgs.Empty);
        }

        private void MarkAllInFile()
        {
            if (SelectedSearchResult != null)
            {
                foreach (var match in SelectedSearchResult.Matches)
                {
                    match.ReplaceMatch = true;
                }
                FormatFileReplaceStatus();

                ReplaceMatch?.Invoke(this, EventArgs.Empty);

                SelectNextFile();
            }
        }

        private void UndoAllMarksInFile()
        {
            if (SelectedSearchResult != null)
            {
                foreach (var match in SelectedSearchResult.Matches)
                {
                    match.ReplaceMatch = false;
                }
                FormatFileReplaceStatus();

                ReplaceMatch?.Invoke(this, EventArgs.Empty);
            }
        }

        private void MarkMatchForReplace()
        {
            if (SelectedGrepMatch != null)
            {
                SelectedGrepMatch.ReplaceMatch = true;
                FormatFileReplaceStatus();
                ReplaceMatch?.Invoke(this, EventArgs.Empty);
            }

            SelectNextMatch();
        }

        private void UndoMarkMatchForReplace()
        {
            ReviewComplete = false;
            if (SelectedGrepMatch != null)
            {
                SelectedGrepMatch.ReplaceMatch = false;
                skippedMatches.Remove(SelectedGrepMatch);
                FormatFileReplaceStatus();
                ReplaceMatch?.Invoke(this, EventArgs.Empty);
            }
        }

        private RelayCommand? replaceAllCommand;
        public RelayCommand ReplaceAllCommand => replaceAllCommand ??= new RelayCommand(
            p => ReplaceAll(),
            q => SearchResults != null);


        private RelayCommand? replaceRemainingCommand;
        public RelayCommand ReplaceRemainingCommand => replaceRemainingCommand ??= new RelayCommand(
            p => ReplaceRemaining(),
            q => SearchResults != null);


        private RelayCommand? nextFileCommand;
        public RelayCommand NextFileCommand => nextFileCommand ??= new RelayCommand(
            p => SelectNextFile(),
            q => SearchResults != null && SearchResults.Count > 1 && fileIndex < SearchResults.Count - 1);

        private RelayCommand? prevFileCommand;
        public RelayCommand PrevFileCommand => prevFileCommand ??= new RelayCommand(
            p => SelectPrevFile(),
            q => SearchResults != null && SearchResults.Count > 1 && fileIndex > 0);

        private RelayCommand? prevMatchCommand;
        public RelayCommand PrevMatchCommand => prevMatchCommand ??= new RelayCommand(
            p => SelectPrevMatch(),
            q => SelectedSearchResult != null && SelectedSearchResult.Matches.Count > 1 && IndividualReplaceEnabled);

        private RelayCommand? nextMatchCommand;
        public RelayCommand NextMatchCommand => nextMatchCommand ??= new RelayCommand(
            p => SelectNextMatch(),
            q => SelectedSearchResult != null && IndividualReplaceEnabled && !ReviewComplete);

        private RelayCommand? replaceAllInFileCommand;
        public RelayCommand ReplaceAllInFileCommand => replaceAllInFileCommand ??= new RelayCommand(
            p => MarkAllInFile(),
            q => SelectedSearchResult != null && !SelectedSearchResult.Matches.All(m => m.ReplaceMatch));

        private RelayCommand? undoFileCommand;
        public RelayCommand UndoFileCommand => undoFileCommand ??= new RelayCommand(
            p => UndoAllMarksInFile(),
            q => SelectedSearchResult != null && SelectedSearchResult.Matches.Any(m => m.ReplaceMatch));

        private RelayCommand? replaceMatchCommand;
        public RelayCommand ReplaceMatchCommand => replaceMatchCommand ??= new RelayCommand(
            p => MarkMatchForReplace(),
            q => SelectedGrepMatch != null && !SelectedGrepMatch.ReplaceMatch);

        private RelayCommand? undoMatchCommand;
        public RelayCommand UndoMatchCommand => undoMatchCommand ??= new RelayCommand(
            p => UndoMarkMatchForReplace(),
            q => SelectedGrepMatch != null && SelectedGrepMatch.ReplaceMatch);

        private RelayCommand? externalDiffCommand;
        public RelayCommand ExternalDiffCommand => externalDiffCommand ??= new RelayCommand(
            p => ExternalDiff(),
            q => SelectedSearchResult != null && CompareApplicationConfigured);

        private static bool CompareApplicationConfigured => GrepSettings.Instance.IsSet(GrepSettings.Key.CompareApplication);


        public string ReplaceAllInFileCommandToolTip
        {
            get
            {
                if (!string.IsNullOrEmpty(ReplaceAllInFileCommand.KeyGestureText))
                {
                    return $"{Resources.Replace_MarkAllMatchesInThisFileForReplacement} ({ReplaceAllInFileCommand.KeyGestureText})";
                }
                return Resources.Replace_MarkAllMatchesInThisFileForReplacement;
            }
        }

        public string ReplaceMatchCommandToolTip
        {
            get
            {
                if (!string.IsNullOrEmpty(ReplaceMatchCommand.KeyGestureText))
                {
                    return $"{Resources.Replace_MarkMatchForReplacement} ({ReplaceMatchCommand.KeyGestureText})";
                }
                return Resources.Replace_MarkMatchForReplacement;
            }
        }

        public string PrevMatchCommandToolTip
        {
            get
            {
                if (!string.IsNullOrEmpty(PrevMatchCommand.KeyGestureText))
                {
                    return $"{Resources.Replace_MoveToTheNextMatchInThisFile} ({PrevMatchCommand.KeyGestureText})";
                }
                return Resources.Replace_MoveToTheNextMatchInThisFile;
            }
        }

        public string NextMatchCommandToolTip
        {
            get
            {
                if (!string.IsNullOrEmpty(NextMatchCommand.KeyGestureText))
                {
                    return $"{Resources.Replace_MoveToTheNextMatchInThisFile} ({NextMatchCommand.KeyGestureText})";
                }
                return Resources.Replace_MoveToTheNextMatchInThisFile;
            }
        }

        public string ReplaceAllCommandToolTip
        {
            get
            {
                if (!string.IsNullOrEmpty(ReplaceAllCommand.KeyGestureText))
                {
                    return $"{Resources.Replace_ReplaceAllMatchesInAllFilesAndApply} ({ReplaceAllCommand.KeyGestureText})";
                }
                return Resources.Replace_ReplaceAllMatchesInAllFilesAndApply;
            }
        }

        public string ReplaceRemainingCommandToolTip
        {
            get
            {
                if (!string.IsNullOrEmpty(ReplaceRemainingCommand.KeyGestureText))
                {
                    return $"{Resources.Replace_RemainingToolTip} ({ReplaceRemainingCommand.KeyGestureText})";
                }
                return Resources.Replace_RemainingToolTip;
            }
        }

        public string UndoFileCommandToolTip
        {
            get
            {
                if (!string.IsNullOrEmpty(UndoFileCommand.KeyGestureText))
                {
                    return $"{Resources.Replace_ResetAndSkipAllMatchesInThisFile} ({UndoFileCommand.KeyGestureText})";
                }
                return Resources.Replace_ResetAndSkipAllMatchesInThisFile;
            }
        }

        public string NextFileCommandToolTip
        {
            get
            {
                if (!string.IsNullOrEmpty(NextFileCommand.KeyGestureText))
                {
                    return $"{Resources.Replace_ShowTheNextFile} ({NextFileCommand.KeyGestureText})";
                }
                return Resources.Replace_ShowTheNextFile;
            }
        }

        public string PrevFileCommandToolTip
        {
            get
            {
                if (!string.IsNullOrEmpty(PrevFileCommand.KeyGestureText))
                {
                    return $"{Resources.Replace_ShowThePreviousFile} ({PrevFileCommand.KeyGestureText})";
                }
                return Resources.Replace_ShowThePreviousFile;
            }
        }

        public string UndoMatchCommandToolTip
        {
            get
            {
                if (!string.IsNullOrEmpty(UndoMatchCommand.KeyGestureText))
                {
                    return $"{Resources.Replace_UndoMarkReplaceOnThisMatch} ({UndoMatchCommand.KeyGestureText})";
                }
                return Resources.Replace_UndoMarkReplaceOnThisMatch;
            }
        }

        #endregion

        #region Replace Diff 

        private static GrepEngineInitParams? _initParams;
        private static GrepEngineInitParams InitParameters
        {
            get
            {
                _initParams ??= new GrepEngineInitParams(
                        GrepSettings.Instance.Get<int>(GrepSettings.Key.ContextLinesBefore),
                        GrepSettings.Instance.Get<int>(GrepSettings.Key.ContextLinesAfter),
                        GrepSettings.Instance.Get<double>(GrepSettings.Key.FuzzyMatchThreshold),
                        GrepSettings.Instance.Get<bool>(GrepSettings.Key.ShowVerboseMatchCount),
                    false);
                return _initParams;
            }
        }

        private void GenerateDiffPreview(string oldText)
        {
            if (SelectedSearchResult != null)
            {
                GrepEnginePlainText engine = new();
                engine.Initialize(InitParameters, FileFilter.Default, null);

                var replaceItems = SelectedSearchResult.Matches.Select(m => m.Copy(replaceMatch: true)).ToList();

                using Stream inputStream = new MemoryStream(Encoding.GetBytes(oldText));
                using Stream writeStream = new MemoryStream();
                engine.Replace(inputStream, writeStream, SearchFor, ReplaceWith, TypeOfSearch,
                    SearchOptions, Encoding, replaceItems);
                writeStream.Position = 0;
                using StreamReader reader = new(writeStream, Encoding, false);
                string newText = reader.ReadToEnd();

                bool isMultiline = SearchOptions.HasFlag(GrepSearchOption.Multiline) ||
                    TypeOfSearch == SearchType.XPath;

                DiffModel = FileDifference.GetFileDifferences(oldText, newText, isMultiline);

                int index = 1;
                foreach (var line in DiffModel.Lines)
                {
                    if (line.Operation == DiffStatus.Inserted)
                    {
                        LineNumbers.Add(-1);
                    }
                    else
                    {
                        LineNumbers.Add(index++);
                    }
                }
            }
        }

        private void ExternalDiff()
        {
            if (SelectedSearchResult != null)
            {
                string originalFile = SelectedSearchResult.FileNameReal;
                string newFileName = Path.GetFileNameWithoutExtension(originalFile) + "_" + Path.GetFileNameWithoutExtension(Path.GetRandomFileName()) + Path.GetExtension(originalFile);
                string destinationFile = Path.Combine(Utils.GetTempFolder(), newFileName);

                GrepEnginePlainText engine = new();
                engine.Initialize(InitParameters, FileFilter.Default, null);

                var replaceItems = SelectedSearchResult.Matches.Select(m => m.Copy(replaceMatch: true)).ToList();

                using FileStream readStream = File.Open(originalFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using FileStream writeStream = File.OpenWrite(destinationFile);
                engine.Replace(readStream, writeStream, SearchFor, ReplaceWith, TypeOfSearch,
                    SearchOptions, Encoding, replaceItems);

                Utils.CompareFiles([SelectedSearchResult.FileNameReal, destinationFile]);
            }
        }

        #endregion
    }
}
