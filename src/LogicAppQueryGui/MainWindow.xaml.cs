using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using LogicAppQueryGui.Services;
using LogicAppQueryGui.ViewModels;

namespace LogicAppQueryGui;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel = new();
    private List<TextRange> _matchRanges = [];
    private int _currentMatchIndex = -1;

    public MainWindow()
    {
        InitializeComponent();
        Title = AppVersion.WindowTitle;
        DataContext = _viewModel;
        InputBindings.Add(new KeyBinding(new RelayKeyCommand(() => FindNext()), Key.F3, ModifierKeys.None));
        _viewModel.LogEntries.CollectionChanged += (_, _) =>
        {
            if (LogList.Items.Count > 0)
                LogList.ScrollIntoView(LogList.Items[^1]);
        };
        _viewModel.PropertyChanged += ViewModel_PropertyChanged;
        Closed += (_, _) => _viewModel.Dispose();
    }

    private RichTextBox ActiveRichBox => _viewModel.IsStepsView ? StepsRichBox : RawRichBox;

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.ActivePayloadText)
            or nameof(MainViewModel.IsStepsView)
            or nameof(MainViewModel.IsTreeView)
            or nameof(MainViewModel.SearchTerm)
            or nameof(MainViewModel.MatchCase))
        {
            RebuildRichDocument();
        }
    }

    private void WrapCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        RebuildRichDocument();
    }

    private void RebuildRichDocument()
    {
        _matchRanges.Clear();
        _currentMatchIndex = -1;
        MatchIndexText.Text = string.Empty;

        var wrap = WrapCheck.IsChecked == true;
        var hScroll = wrap ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        StepsRichBox.HorizontalScrollBarVisibility = hScroll;
        RawRichBox.HorizontalScrollBarVisibility = hScroll;

        if (!_viewModel.ShowRichText || string.IsNullOrEmpty(_viewModel.ActivePayloadText))
        {
            ActiveRichBox.Document = new FlowDocument();
            return;
        }

        ActiveRichBox.Document = JsonSyntaxHighlighter.BuildDocument(
            _viewModel.ActivePayloadText,
            _viewModel.SearchTerm,
            _viewModel.MatchCase,
            wrap,
            out _matchRanges);

        ActiveRichBox.ScrollToHome();
        if (_matchRanges.Count > 0)
            FindNext();
    }

    private void FindNext_Click(object sender, RoutedEventArgs e) => FindNext();

    /// <summary>Highlights and scrolls to the next match in the active JSON view, wrapping around.</summary>
    private void FindNext()
    {
        if (_matchRanges.Count == 0)
        {
            MatchIndexText.Text = string.Empty;
            return;
        }

        if (_currentMatchIndex >= 0 && _currentMatchIndex < _matchRanges.Count)
            _matchRanges[_currentMatchIndex].ApplyPropertyValue(TextElement.BackgroundProperty, JsonSyntaxHighlighter.MatchHighlightBrush);

        _currentMatchIndex = (_currentMatchIndex + 1) % _matchRanges.Count;
        var active = _matchRanges[_currentMatchIndex];
        active.ApplyPropertyValue(TextElement.BackgroundProperty, JsonSyntaxHighlighter.ActiveMatchHighlightBrush);
        (active.Start.Parent as FrameworkContentElement)?.BringIntoView();
        MatchIndexText.Text = $"{_currentMatchIndex + 1}/{_matchRanges.Count}";
    }

    private static JsonTreeNode? GetTreeNode(object sender) =>
        (sender as FrameworkElement)?.DataContext as JsonTreeNode
        ?? (sender as MenuItem)?.DataContext as JsonTreeNode;

    private void CopyTreeValue_Click(object sender, RoutedEventArgs e)
    {
        if (GetTreeNode(sender) is { } node)
            Clipboard.SetText(node.FullValue);
    }

    private void CopyTreePath_Click(object sender, RoutedEventArgs e)
    {
        if (GetTreeNode(sender) is { } node)
            Clipboard.SetText(node.JsonPath);
    }

    private void CopyTreeJson_Click(object sender, RoutedEventArgs e)
    {
        if (GetTreeNode(sender) is { } node)
        {
            var json = node.Kind is JsonNodeKind.Object or JsonNodeKind.Array
                ? node.FullValue
                : $"\"{node.Key}\": {node.ValuePreview}";
            Clipboard.SetText(json);
        }
    }

    private sealed class RelayKeyCommand(Action action) : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => action();
    }
}
