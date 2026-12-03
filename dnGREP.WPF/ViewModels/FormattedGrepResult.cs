using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using dnGREP.Common;
using dnGREP.Localization;
using dnGREP.Localization.Properties;
using dnGREP.WPF.MVHelpers;
using dnGREP.WPF.UserControls;

namespace dnGREP.WPF
{
    public partial class FormattedGrepResult : CultureAwareViewModel, ITreeItem
    {
        private static readonly string middot = char.ConvertFromUtf32(0X00B7);
        private static readonly string degree = char.ConvertFromUtf32(0X00B0);
        private static readonly string pathSeparator = Path.DirectorySeparatorChar.ToString();

        public GrepSearchResult GrepResult { get; private set; } = new();

        public string FileSize => GrepResult.FileSize;

        public string FileType => GrepResult.FileType;

        public string DateModified => GrepResult.FileInfo.LastWriteTimeString;

        public bool IsReadOnly => GrepResult.IsReadOnly;

        public int Matches
        {
            get { return GrepResult.Matches.Count; }
        }

        public string Style { get; private set; } = string.Empty;

        [ObservableProperty]
        private string filePath = string.Empty;

        [ObservableProperty]
        private string fileName = string.Empty;

        [ObservableProperty]
        private string fileInfo = string.Empty;

        [ObservableProperty]
        private string additionalInfo = string.Empty;

        [ObservableProperty]
        private string matchInfo = string.Empty;

        [ObservableProperty]
        private FontWeight fileNameFontWeight = FontWeights.Normal;

        private readonly List<Guid> matchIdx = [];

        /// <summary>
        /// Returns an ordinal based on the match id
        /// </summary>
        internal int GetMatchNumber(Guid id)
        {
            int index = matchIdx.IndexOf(id);
            if (index > -1)
                return index + 1;

            matchIdx.Add(id);
            return matchIdx.Count;
        }

        internal Dictionary<string, string> GroupColors { get; } = [];

        public static bool ShowFileInfoTooltips
        {
            get { return GrepSettings.Instance.Get<bool>(GrepSettings.Key.ShowFileInfoTooltips); }
        }

        public bool IsTreeListViewEnabled
        {
            get { return GrepSettings.Instance.Get<bool>(GrepSettings.Key.TreeListViewEnabled); }
        }

        // some settings have changed, raise property changed events to update the UI
        public void RaiseSettingsPropertiesChanged()
        {
            OnPropertyChanged(nameof(ShowFileInfoTooltips));
            OnPropertyChanged(nameof(IsTreeListViewEnabled));
        }

        public async Task ExpandTreeNode()
        {
            if (!FormattedLines.IsLoaded)
            {
                IsLoading = true;
                await FormattedLines.LoadAsync();
                IsLoading = false;
            }
            IsExpanded = true;
        }

        internal void CollapseTreeNode()
        {
            IsExpanded = false;
        }

        [ObservableProperty]
        private bool isExpanded = false;
        partial void OnIsExpandedChanged(bool value)
        {
            if (value) // IsExpanded
            {
                if (!FormattedLines.IsLoaded && !FormattedLines.IsLoading)
                {
                    IsLoading = true;
                    Task.Run(() => FormattedLines.LoadAsync());
                }
                else
                {
                    GrepSearchResultsViewModel.SearchResultsMessenger.NotifyColleagues("FormattedLinesLoaded");
                }
            }
        }

        [ObservableProperty]
        private bool isLoading;

        [ObservableProperty]
        private bool isSelected;
        partial void OnIsSelectedChanged(bool value)
        {
            GrepSearchResultsViewModel.SearchResultsMessenger.NotifyColleagues("IsSelectedChanged", this);
        }

        [ObservableProperty]
        private int lineNumberColumnWidth = 30;

        public BitmapSource? Icon { get; set; }

        public LazyResultsList FormattedLines { get; private set; }

        private readonly string searchFolderPath;

        public FormattedGrepResult(GrepSearchResult result, string folderPath, bool viewWhitespace)
        {
            GrepResult = result;

            searchFolderPath = folderPath;
            ViewWhitespace = viewWhitespace;
            SetLabel();

            FormattedLines = new LazyResultsList(result, this);
            WeakEventManager<LazyResultsList, PropertyChangedEventArgs>.AddHandler(
                FormattedLines,
                nameof(LazyResultsList.LineNumberColumnWidthChanged),
                FormattedLines_PropertyChanged);

            WeakEventManager<LazyResultsList, System.EventArgs>.AddHandler(
                FormattedLines,
                nameof(LazyResultsList.LoadFinished),
                FormattedLines_LoadFinished);
        }

        internal void RefreshFileInfo()
        {
            GrepResult.RefreshFileInfo();
            OnPropertyChanged(nameof(FileSize));
            OnPropertyChanged(nameof(DateModified));
            OnPropertyChanged(nameof(IsReadOnly));
            SetLabel();
        }

        internal void SetLabel()
        {
            bool isFileReadOnly = GrepResult.IsReadOnly;

            string basePath = string.IsNullOrWhiteSpace(searchFolderPath) ? string.Empty : searchFolderPath;
            FileName = MarkWhitespace(Path.GetFileName(GrepResult.FileNameDisplayed));
            FileNameFontWeight = GrepSettings.Instance.Get<FontWeight>(GrepSettings.Key.ResultsFileNameWeight);
            string infoText = string.Empty;

            if (GrepSettings.Instance.Get<bool>(GrepSettings.Key.ShowFilePathInResults) &&
                GrepResult.FileNameDisplayed.Contains(basePath, StringComparison.CurrentCultureIgnoreCase))
            {
                if (!GrepSettings.Instance.Get<bool>(GrepSettings.Key.ShowRelativeFilePath) ||
                    string.IsNullOrEmpty(basePath) ||
                    basePath.Equals(Path.GetPathRoot(basePath), StringComparison.OrdinalIgnoreCase))
                {
                    FilePath = Path.GetDirectoryName(MarkWhitespace(GrepResult.FileNameDisplayed)) + Path.DirectorySeparatorChar;
                }
                else
                {
                    string? dirName = Path.GetDirectoryName(GrepResult.FileNameDisplayed) ?? string.Empty;
                    if (basePath.EndsWith(Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    {
                        dirName += pathSeparator; // ensure trailing separator for relative path calculation
                    }
                    if (dirName.Equals(basePath, StringComparison.OrdinalIgnoreCase))
                    {
                        FilePath = string.Empty; // no relative path if the directory is the same as the base path
                    }
                    else if (!string.IsNullOrEmpty(dirName) && dirName.Length > basePath.Length)
                    {
                        FilePath = MarkWhitespace(Path.GetRelativePath(basePath, dirName));
                        if (!FilePath.EndsWith(pathSeparator, StringComparison.Ordinal))
                        {
                            FilePath += pathSeparator;
                        }
                    }
                }
            }
            if (!string.IsNullOrWhiteSpace(GrepResult.AdditionalInformation))
            {
                infoText += " " + GrepResult.AdditionalInformation + " ";
                AdditionalInfo = GrepResult.AdditionalInformation;
            }
            int matchCount = GrepResult.Matches == null ? 0 : GrepResult.Matches.Count;
            if (matchCount > 0)
            {
                if (GrepSettings.Instance.Get<bool>(GrepSettings.Key.ShowVerboseMatchCount) && !GrepResult.IsHexFile)
                {
                    var lineCount = GrepResult.Matches?.Where(r => r.LineNumber > 0)
                       .Select(r => r.LineNumber).Distinct().Count() ?? 0;
                    infoText = TranslationSource.Format(Resources.Main_ResultList_CountMatchesOnLines, infoText, matchCount, lineCount);
                    MatchInfo = TranslationSource.Format(Resources.Main_ResultList_CountMatchesOnLines, string.Empty, matchCount, lineCount).Trim().TrimStart('(').TrimEnd(')');
                }
                else
                {
                    infoText = string.Format(Resources.Main_ResultList_CountMatches, infoText, matchCount);
                    MatchInfo = string.Format(Resources.Main_ResultList_CountMatches, string.Empty, matchCount).Trim().TrimStart('(').TrimEnd(')');
                }
            }
            if (GrepResult.LogSummary != null)
            {
                // a replacement log: show the replacement counts instead of the match count
                infoText = " " + GrepResult.AdditionalInformation + " (" + GrepResult.LogSummary + ")";
                MatchInfo = GrepResult.LogSummary;
            }
            FileInfo = infoText;

            if (!IsTreeListViewEnabled && isFileReadOnly)
            {
                FileInfo = FileInfo + " " + Resources.Main_ResultList_ReadOnly;
            }

            Style = string.Empty;
            if (isFileReadOnly)
            {
                Style = "ReadOnly";
            }

            if (!GrepResult.IsSuccess)
            {
                Style = "Error";
            }

            if (!string.IsNullOrEmpty(GrepResult.FileInfo.ErrorMsg))
            {
                Style = "Error";
            }
            OnPropertyChanged(nameof(Style));
        }

        void FormattedLines_LoadFinished(object? sender, EventArgs e)
        {
            IsLoading = false;

            if (WrapText && WrapWidth > 0)
            {
                foreach (var item in FormattedLines)
                {
                    item.WrapWidth = WrapWidth;
                }
            }

            GrepSearchResultsViewModel.SearchResultsMessenger.NotifyColleagues("FormattedLinesLoaded");
        }

        void FormattedLines_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == "LineNumberColumnWidth")
                LineNumberColumnWidth = FormattedLines.LineNumberColumnWidth;
        }

        public ObservableCollection<FormattedGrepMatch> FormattedMatches { get; } = [];

        [ObservableProperty]
        private bool wrapText;
        partial void OnWrapTextChanged(bool value)
        {
            if (FormattedLines != null)
            {
                foreach (var item in FormattedLines)
                {
                    item.WrapText = value;
                }
            }
        }

        [ObservableProperty]
        private double wrapWidth;
        partial void OnWrapWidthChanged(double value)
        {
            if (FormattedLines != null)
            {
                foreach (var item in FormattedLines)
                {
                    item.WrapWidth = value;
                }
            }
        }

        [ObservableProperty]
        private bool viewWhitespace;
        partial void OnViewWhitespaceChanged(bool value)
        {
            if (FormattedLines != null)
            {
                foreach (var item in FormattedLines)
                {
                    item.ViewWhitespace = value;
                }
            }
        }

        private string MarkWhitespace(string text)
        {
            if (ViewWhitespace && !string.IsNullOrEmpty(text) && Utils.ContainsWhitespace(text))
            {
                StringBuilder sb = new(text.Length);
                foreach (char ch in text)
                {
                    if (ch == ' ')
                    {
                        // simple space gets the middle dot
                        sb.Append(middot);
                    }
                    else if (char.IsWhiteSpace(ch))
                    {
                        // all other whitespace gets the degree symbol
                        sb.Append(degree);
                    }
                    else
                    {
                        sb.Append(ch);
                    }
                }
                return sb.ToString();
            }
            return text;
        }

        public int Level => 0;

        public IEnumerable<ITreeItem> Children => FormattedLines;

        /// <summary>
        /// Dummy property to satisfy tree binding
        /// </summary>
        public GrepLine GrepLine { get; private set; } = new(-1, string.Empty, false, null);


        public override bool Equals(object? obj)
        {
            if (obj is FormattedGrepResult other)
                return GrepResult.Equals(other.GrepResult);
            return false;
        }

        public override int GetHashCode()
        {
            return GrepResult.GetHashCode();
        }
    }

}
