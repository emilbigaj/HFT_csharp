using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Chart;
using Data;
using Execution;
using Provider;
using Tools;

using ChartPanel = Chart.Chart;

namespace Widget;

[RegisterJson]
public sealed class ChartWidgetState { public List<ChartPanelState> Panels { get; set; } = new(); public List<string> Sessions { get; set; } = new(); }
[RegisterJson]
public sealed class ChartPanelState { public string Name { get; set; } = ""; public List<ChartSeriesState> Series { get; set; } = new(); }
[RegisterJson]
public sealed class ChartSeriesState { public string Name { get; set; } = ""; public string FilePath { get; set; } = ""; public string Value { get; set; } = ""; }   // Value: for a statistic's file, the member plotted ("Score", "Mean.Mean"); "" otherwise

/// A stack of chart panels, each plotting series streamed from chart files (.point, .candle, .fill, .histogram) and from a
/// strategy's statistics (.mean, .stddev, .factor, .correl: one chosen value of each line against its time) as they grow.
/// UI thread, except each series' file streamer, which parses its lines on its own thread and posts them to the UI. Cold path.
public partial class ChartWidget : UserControl, IWidget, IDisposable
{
    private readonly Context _context = null!;

    private readonly List<ChartPanel> _chartPanels = new();
    private readonly List<SeriesBinding> _seriesBindings = new();
    private ChartStack? _chartStack;
    private ChartPanel? _contextMenuTargetPanel;   // the panel last right-clicked; null when none, or once it is removed

    private static readonly IBrush[] s_seriesColors = Palette.ChartSeriesColors;
    private readonly Dictionary<ChartPanel, int> _panelColorIndices = new();   // per panel, the colour index of its next point series
    private readonly List<SessionShading> _sessionShadings = new();          // the sessions shaded, in the order ticked; the stack draws this list

    public ChartWidget()
    {
        InitializeComponent();
    }

    public ChartWidget(Context context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));

        InitializeComponent();

        ChartControlHost.PointerPressed += OnChartPointerPressed;
        // One tick-box per session under Add Session, each with its own pale shade
        for (int sessionIndex = 0; sessionIndex < Session.AllWithHours.Length; sessionIndex++)
            AddSessionMenuItem.Items.Add(NewSessionMenuItem(new SessionShading(Session.AllWithHours[sessionIndex], Palette.GetRowBackground(s_seriesColors[sessionIndex % s_seriesColors.Length], 0.15))));

        AddChartPanel();
    }

    /// A chart of this one chart file, in its first panel: a position's equity curve, opened from the Positions widget.
    public static ChartWidget NewChart(Context context, string filePath)
    {
        ChartWidget chartWidget = new(context);
        chartWidget.CreateAndBindSeries(chartWidget._chartPanels[0], filePath);
        return chartWidget;
    }

    public string Title => "Chart";

    public double DefaultWidth => 1000;
    public double DefaultHeight => 600;

    private void UpdateEmptyState() => EmptyLabel.IsVisible = _chartPanels.Count == 0;

    /// Adds an empty panel after insertAfterPanel (at the end when it is null or last) and shows it in the stack.
    /// Returns the new panel.
    private ChartPanel AddChartPanel(ChartPanel? insertAfterPanel = null)
    {
        // Step 1: the panel, in the widget's list
        ChartPanel chartPanel = new ChartPanel($"Chart {_chartPanels.Count + 1}");
        int insertAfterIndex = insertAfterPanel == null ? -1 : _chartPanels.IndexOf(insertAfterPanel);
        if (insertAfterIndex >= 0 && insertAfterIndex < _chartPanels.Count - 1)
            _chartPanels.Insert(insertAfterIndex + 1, chartPanel);
        else
            _chartPanels.Add(chartPanel);
        _panelColorIndices[chartPanel] = 0;

        // Step 2: the panel, in the stack the chart control draws (a new stack already holds it)
        EnsureStackExists();
        if (!_chartStack!.Stack.Contains(chartPanel))
        {
            int stackInsertAfterIndex = -1;
            for (int stackIndex = 0; stackIndex < _chartStack.Stack.Count; stackIndex++)
            {
                if (ReferenceEquals(_chartStack.Stack[stackIndex], insertAfterPanel))
                {
                    stackInsertAfterIndex = stackIndex;
                    break;
                }
            }
            if (stackInsertAfterIndex >= 0)
                _chartStack.InsertPanel(stackInsertAfterIndex + 1, chartPanel);
            else
                _chartStack.AddPanel(chartPanel);
        }

        UpdateEmptyState();
        return chartPanel;
    }

    private void OnChartPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(ChartControlHost).Properties.IsRightButtonPressed)
            _contextMenuTargetPanel = ChartControlHost.GetPanelAt(e.GetPosition(ChartControlHost));
    }

    private void OnAddChartClick(object? sender, RoutedEventArgs e)
    {
        AddChartPanel(_contextMenuTargetPanel);
    }

    /// Removes the right-clicked panel with its series; nothing when no panel was right-clicked.
    private void OnRemoveChartClick(object? sender, RoutedEventArgs e)
    {
        ChartPanel? targetPanel = _contextMenuTargetPanel;
        if (targetPanel == null)
            return;

        RemoveSeriesBindings(seriesBinding => ReferenceEquals(seriesBinding.Panel, targetPanel));
        _chartStack?.RemovePanel(targetPanel);
        _chartPanels.Remove(targetPanel);
        _panelColorIndices.Remove(targetPanel);
        _contextMenuTargetPanel = null;

        UpdateEmptyState();
    }

    /// Asks for chart files and adds a series for each to the right-clicked panel (else the last, else a new one); for a
    /// statistic's file, asks which of its values to plot and adds a series for each. Logs a failure.
    private async void OnAddSeriesClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            // Step 1: the panel the series go to
            ChartPanel chartPanel = _contextMenuTargetPanel ?? _chartPanels.LastOrDefault() ?? AddChartPanel();

            // Step 2: the files, picked from the context's series directory
            if (TopLevel.GetTopLevel(this) is not Window window)
                return;
            IStorageProvider storageProvider = window.StorageProvider;
            IStorageFolder? startStorageFolder = await storageProvider.TryGetFolderFromPathAsync(_context.SeriesDirectoryPath);
            IReadOnlyList<IStorageFile> storageFiles = await storageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Add Series from Chart File",
                AllowMultiple = true,
                SuggestedStartLocation = startStorageFolder,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("Chart files") { Patterns = new[] { "*.point", "*.candle", "*.fill", "*.histogram", "*.mean", "*.stddev", "*.factor", "*.correl", "*.txt", "*.csv", "*.*" } }
                }
            });

            // Step 3: a series per file, or per chosen value of a statistic's file
            foreach (IStorageFile storageFile in storageFiles)
            {
                string filePath = storageFile.Path.LocalPath;
                if (!IsStatisticFile(filePath))
                {
                    CreateAndBindSeries(chartPanel, filePath);
                    continue;
                }
                string? lastLine = Tools.Tools.ReadLastLine(filePath);
                if (lastLine == null)
                    continue;
                SelectNamesDialog selectNamesDialog = new SelectNamesDialog($"Chart {Path.GetFileName(filePath)}", "Add", NewValuePaths(lastLine));
                List<string>? valuePaths = await selectNamesDialog.ShowDialog<List<string>?>(window);
                foreach (string valuePath in valuePaths ?? [])
                    CreateAndBindSeries(chartPanel, filePath, valuePath);
            }
            UpdateEmptyState();
        }
        catch (Exception exception)
        {
            Console.WriteLine($"ChartWidget.OnAddSeriesClick: {exception.Message}");
        }
    }

    /// Adds a series streamed from this chart file to the panel, typed by the file's extension (anything not Candle, Fill,
    /// Histogram or a statistic plots as points); for a statistic's file, the series plots the value at valuePath. Nothing when
    /// the panel already has a series of that name; logs an unknown extension, or a statistic's file with no value chosen.
    private void CreateAndBindSeries(ChartPanel chartPanel, string filePath, string valuePath = "")
    {
        try
        {
            // Step 1: one series per name in a panel (the file's, and the value's for a statistic), of a type its extension names
            string fileName = Path.GetFileName(filePath);
            string seriesName = valuePath.Length == 0 ? fileName : $"{fileName} {valuePath}";
            if (chartPanel.Series.Any(series => series.Name.Equals(seriesName, StringComparison.OrdinalIgnoreCase)))
                return;
            string extension = Path.GetExtension(fileName).TrimStart('.');
            if (!Enum.TryParse(extension, ignoreCase: true, out FileType fileType))
            {
                Console.WriteLine($"ChartWidget.CreateAndBindSeries: unsupported file extension '{extension}'");
                return;
            }

            // Step 2: the series, and the binding that streams the file into it
            SeriesBinding seriesBinding;
            switch (fileType)
            {
                case FileType.Candle:
                    CandleSeries candleSeries = new CandleSeries(fileName, Palette.ProfitGreen, Palette.LossRed, YAxisSide.Right, 16 * 1024);
                    seriesBinding = new SeriesBinding<Candle>(this, chartPanel, candleSeries, filePath, Json.Deserialize<Candle>, candleSeries.Append);
                    break;

                case FileType.Fill:
                    FillSeries fillSeries = new FillSeries(fileName, Palette.BidActiveBlue, Palette.BidEmptyDarkBlue, Palette.AskActivePurple, Palette.AskEmptyDarkPurple, YAxisSide.Right, 1024);
                    seriesBinding = new SeriesBinding<Filld>(this, chartPanel, fillSeries, filePath, NewFilld, fillSeries.Append);
                    break;

                case FileType.Histogram:
                    HistogramSeries histogramSeries = new HistogramSeries(fileName, Palette.ProfitGreen, Palette.LossRed, YAxisSide.Right, 16 * 1024);
                    seriesBinding = new SeriesBinding<Histogram>(this, chartPanel, histogramSeries, filePath, Json.Deserialize<Histogram>, histogramSeries.Append);
                    break;

                case FileType.Mean:
                case FileType.StdDev:
                case FileType.Factor:
                case FileType.Correl:
                    if (valuePath.Length == 0)
                    {
                        Console.WriteLine($"ChartWidget.CreateAndBindSeries: {fileName} is a statistic's file, must be given which value to plot; not added");
                        return;
                    }
                    // Why no filter: a line with no time or no finite value parses to NaN, which PointSeries.Append skips
                    string[] valuePathParts = valuePath.Split('.');
                    PointSeries statisticSeries = NewPointSeries(chartPanel, seriesName);
                    seriesBinding = new SeriesBinding<Data.Point>(this, chartPanel, statisticSeries, filePath, line => NewStatisticPoint(line, valuePathParts), point => statisticSeries.Append(point.Timestamp, point.Value));
                    break;

                default:
                    PointSeries pointSeries = NewPointSeries(chartPanel, seriesName);
                    seriesBinding = new SeriesBinding<Data.Point>(this, chartPanel, pointSeries, filePath, Json.Deserialize<Data.Point>, point => pointSeries.Append(point.Timestamp, point.Value));
                    break;
            }
            seriesBinding.ValuePath = valuePath;

            // Step 3: the series in its panel, the panel in the stack, the series drawn
            chartPanel.AddSeries(seriesBinding.Series);
            _seriesBindings.Add(seriesBinding);
            EnsurePanelInStack(chartPanel);
            ChartControlHost.AttachSeries(seriesBinding.Series);
            seriesBinding.IsAttachedToChartControl = true;
        }
        catch (Exception exception)
        {
            Console.WriteLine($"ChartWidget.CreateAndBindSeries: {exception}");
        }
    }

    /// A line series in the panel's next colour, on the left axis.
    private PointSeries NewPointSeries(ChartPanel chartPanel, string seriesName)
    {
        int colorIndex = _panelColorIndices.GetValueOrDefault(chartPanel);
        _panelColorIndices[chartPanel] = colorIndex + 1;
        return new PointSeries(seriesName, s_seriesColors[colorIndex % s_seriesColors.Length], 1.0, YAxisSide.Left, 16 * 1024);
    }

    /// Whether this file holds a strategy's statistic (.mean, .stddev, .factor, .correl), whose lines hold several values.
    private static bool IsStatisticFile(string filePath) =>
        Enum.TryParse(Path.GetExtension(filePath).TrimStart('.'), ignoreCase: true, out FileType fileType)
        && fileType is FileType.Mean or FileType.StdDev or FileType.Factor or FileType.Correl;

    /// The values a statistic's saved line holds, as paths ("Score", "Mean.Mean"), in the line's order: every member that
    /// is a number, or a string such as "NaN" that parses as one. The time is not among them.
    private static List<string> NewValuePaths(string line)
    {
        List<string> valuePaths = new();
        using JsonDocument jsonDocument = JsonDocument.Parse(line);
        AddValuePaths(jsonDocument.RootElement, "", valuePaths);
        return valuePaths;
    }

    /// Adds the path of each number in this object to valuePaths, looking into the objects inside it.
    private static void AddValuePaths(JsonElement jsonElement, string prefix, List<string> valuePaths)
    {
        foreach (JsonProperty jsonProperty in jsonElement.EnumerateObject())
        {
            string path = prefix + jsonProperty.Name;
            if (jsonProperty.Value.ValueKind == JsonValueKind.Object)
                AddValuePaths(jsonProperty.Value, path + ".", valuePaths);
            else if (TryGetDouble(jsonProperty.Value, out _))
                valuePaths.Add(path);
        }
    }

    /// A member's number: a JSON number, or a string such as "NaN" that parses as one (how the files write NaN).
    private static bool TryGetDouble(JsonElement jsonElement, out double value)
    {
        value = double.NaN;
        return jsonElement.ValueKind switch
        {
            JsonValueKind.Number => jsonElement.TryGetDouble(out value),
            JsonValueKind.String => double.TryParse(jsonElement.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value),
            _ => false,
        };
    }

    /// A statistic's line as a chart point: its Timestamp and the value at this path. The value is NaN, so the point is not
    /// plotted, when the line has no time (written before points carried one, or a default time) or nothing at the path.
    private static Data.Point NewStatisticPoint(string line, string[] valuePathParts)
    {
        // Step 1: the time, which leads the line
        using JsonDocument jsonDocument = JsonDocument.Parse(line);
        JsonElement jsonElement = jsonDocument.RootElement;
        if (!jsonElement.TryGetProperty("Timestamp", out JsonElement timestampElement) || timestampElement.GetString() is not string timestampText)
            return new Data.Point(default, double.NaN);
        Timestamp timestamp = Timestamp.FromString(timestampText);

        // Step 2: the value, one member at a time down the path
        foreach (string valuePathPart in valuePathParts)
        {
            if (jsonElement.ValueKind != JsonValueKind.Object || !jsonElement.TryGetProperty(valuePathPart, out jsonElement))
                return new Data.Point(timestamp, double.NaN);
        }
        bool hasValue = TryGetDouble(jsonElement, out double value);
        bool isPlotted = hasValue && timestamp.NanosSinceEpoch != 0;
        return new Data.Point(timestamp, isPlotted ? value : double.NaN);
    }

    /// A fill file's line as the chart's fill marker: its exchange time, price, quantity and type. Throws on a line that does not parse.
    private static Filld NewFilld(string fillLine)
    {
        Fill fill = Json.Deserialize<Fill>(fillLine);
        return new Filld(fill.OrderHeader.ExchangeTimestamp, fill.Price, fill.Quantity, fill.FillType);
    }

    /// Asks which of the right-clicked panel's series to remove and removes them; logs a failure.
    private async void OnRemoveSeriesClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            ChartPanel? chartPanel = _contextMenuTargetPanel;
            // Why GetTopLevel: on Avalonia 12 VisualRoot is not the window, and the dialog needs its owner window
            if (chartPanel == null || chartPanel.Series.Count == 0 || TopLevel.GetTopLevel(this) is not Window window)
                return;

            SelectNamesDialog selectNamesDialog = new SelectNamesDialog("Remove Series", "Remove", chartPanel.Series.Select(series => series.Name));
            List<string>? selectedNames = await selectNamesDialog.ShowDialog<List<string>?>(window);
            if (selectedNames == null || selectedNames.Count == 0)
                return;

            foreach (ISeries series in chartPanel.Series.Where(series => selectedNames.Contains(series.Name)).ToList())
            {
                chartPanel.RemoveSeries(series);
                RemoveSeriesBindings(seriesBinding => ReferenceEquals(seriesBinding.Series, series));
            }
            // Why the same stack again: setting it redraws the plot (ChartControl.Stack); InvalidateVisual only reached the control around it
            ChartControlHost.Stack = _chartStack;
        }
        catch (Exception exception)
        {
            Console.WriteLine($"ChartWidget.OnRemoveSeriesClick: {exception.Message}");
        }
    }

    /// A tick-box, ticked while its session is shaded, that shades it or stops shading it.
    private MenuItem NewSessionMenuItem(SessionShading sessionShading)
    {
        MenuItem menuItem = new() { Header = sessionShading.Session.Name, ToggleType = MenuItemToggleType.CheckBox, Tag = sessionShading };
        menuItem.Click += (_, _) => SetSessionShaded(sessionShading, isShaded: !_sessionShadings.Contains(sessionShading));
        return menuItem;
    }

    /// Shades the session behind every panel, or stops, and ticks the menu to match.
    private void SetSessionShaded(SessionShading sessionShading, bool isShaded)
    {
        _sessionShadings.Remove(sessionShading);
        if (isShaded)
            _sessionShadings.Add(sessionShading);
        foreach (MenuItem menuItem in AddSessionMenuItem.Items.OfType<MenuItem>())
            menuItem.IsChecked = _sessionShadings.Contains((SessionShading)menuItem.Tag!);
        // Why the same stack again: setting it redraws the plot (ChartControl.Stack)
        ChartControlHost.Stack = _chartStack;
    }

    /// Disposes and drops the bindings that match: a removed panel's, a removed series', or all of them.
    private void RemoveSeriesBindings(Predicate<SeriesBinding> isRemoved)
    {
        foreach (SeriesBinding seriesBinding in _seriesBindings)
        {
            if (isRemoved(seriesBinding))
                seriesBinding.Dispose();
        }
        _seriesBindings.RemoveAll(isRemoved);
    }

    /// Gives the chart control a stack holding every panel, the first time one is needed.
    private void EnsureStackExists()
    {
        if (_chartStack != null)
            return;

        _chartStack = new ChartStack { Sessions = _sessionShadings };
        foreach (ChartPanel chartPanel in _chartPanels)
            _chartStack.AddPanel(chartPanel);
        ChartControlHost.Stack = _chartStack;
    }

    private void EnsurePanelInStack(ChartPanel chartPanel)
    {
        EnsureStackExists();
        if (!_chartStack!.Stack.Contains(chartPanel))
            _chartStack.AddPanel(chartPanel);
    }

    private void OnFileStreamerError(Exception exception, string filePath) =>
        System.Diagnostics.Debug.WriteLine($"ChartWidget: file streamer error for '{filePath}': {exception.Message}");

    public string? SaveStateJson()
    {
        ChartWidgetState chartWidgetState = new ChartWidgetState();
        foreach (ChartPanel chartPanel in _chartPanels)
        {
            ChartPanelState chartPanelState = new ChartPanelState { Name = chartPanel.Name };
            foreach (SeriesBinding seriesBinding in _seriesBindings)
            {
                if (ReferenceEquals(seriesBinding.Panel, chartPanel))
                    chartPanelState.Series.Add(new ChartSeriesState { Name = seriesBinding.Series.Name, FilePath = seriesBinding.FilePath, Value = seriesBinding.ValuePath });
            }
            chartWidgetState.Panels.Add(chartPanelState);
        }
        chartWidgetState.Sessions = _sessionShadings.Select(sessionShading => sessionShading.Session.Name).ToList();
        return chartWidgetState.Panels.Count == 0 ? null : Json.Serialize(chartWidgetState);
    }

    /// Replaces every panel and series with the saved ones; one empty panel when there are none or the JSON does not parse.
    public void LoadStateJson(string? json)
    {
        // Step 1: drop every panel and series
        RemoveSeriesBindings(_ => true);
        _chartPanels.Clear();
        _panelColorIndices.Clear();
        _sessionShadings.Clear();
        _chartStack = null;
        ChartControlHost.Stack = null;

        // Step 2: the saved state. Why the catch: a layout file that no longer parses must not stop the widget opening
        ChartWidgetState? chartWidgetState = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(json))
                chartWidgetState = Json.Deserialize<ChartWidgetState>(json);
        }
        catch { }
        if (chartWidgetState == null || chartWidgetState.Panels.Count == 0)
        {
            AddChartPanel();
            return;
        }

        // Step 3: each panel, with the series whose files still exist
        foreach (ChartPanelState chartPanelState in chartWidgetState.Panels)
        {
            ChartPanel chartPanel = new ChartPanel(chartPanelState.Name);
            _chartPanels.Add(chartPanel);
            _panelColorIndices[chartPanel] = 0;
            foreach (ChartSeriesState chartSeriesState in chartPanelState.Series)
            {
                if (!string.IsNullOrWhiteSpace(chartSeriesState.FilePath) && File.Exists(chartSeriesState.FilePath))
                    CreateAndBindSeries(chartPanel, chartSeriesState.FilePath, chartSeriesState.Value);
            }
        }

        EnsureStackExists();
        UpdateEmptyState();

        // Step 4: the sessions it shaded
        foreach (MenuItem menuItem in AddSessionMenuItem.Items.OfType<MenuItem>())
        {
            SessionShading sessionShading = (SessionShading)menuItem.Tag!;
            SetSessionShaded(sessionShading, isShaded: chartWidgetState.Sessions.Contains(sessionShading.Session.Name));
        }
    }

    public void Dispose() => RemoveSeriesBindings(_ => true);

    /// One series fed from its chart file, as the file grows. The list of a widget's bindings holds them whatever their item type.
    private abstract class SeriesBinding : IDisposable
    {
        protected readonly ChartWidget OwnerChartWidget;
        protected readonly FileStreamer SeriesFileStreamer;   // connected by the derived constructor, once it can take lines

        public ChartPanel Panel { get; }
        public ISeries Series { get; }
        public string FilePath { get; }
        public string ValuePath { get; set; } = "";   // for a statistic's file, the member plotted ("Score", "Mean.Mean"); "" otherwise
        public bool IsAttachedToChartControl { get; set; }

        protected SeriesBinding(ChartWidget ownerChartWidget, ChartPanel panel, ISeries series, string filePath)
        {
            OwnerChartWidget = ownerChartWidget;
            Panel = panel;
            Series = series;
            FilePath = filePath;
            SeriesFileStreamer = new FileStreamer(filePath);
            SeriesFileStreamer.Line += OnLine;
            SeriesFileStreamer.Error += OnError;
        }

        protected abstract void OnLine(string line);

        private void OnError(Exception exception) => OwnerChartWidget.OnFileStreamerError(exception, FilePath);

        public void Dispose()
        {
            SeriesFileStreamer.Line -= OnLine;
            SeriesFileStreamer.Error -= OnError;
            SeriesFileStreamer.Dispose();
        }
    }

    /// A binding whose file holds one T per line: parseLine turns a line into a T on the streamer's thread (throwing on one that
    /// does not parse), and append adds it to the series on the UI thread, in batches of whatever arrived since the last post.
    private sealed class SeriesBinding<T> : SeriesBinding
    {
        private readonly ConcurrentQueue<T> _pendingItems = new();   // parsed on the streamer's thread, not yet appended on the UI thread
        private readonly Func<string, T> _parseLine;
        private readonly Action<T> _append;
        private int _isFlushPosted;                                   // 1 while a FlushOnUiThread is posted and has not yet run (Interlocked)

        public SeriesBinding(ChartWidget ownerChartWidget, ChartPanel panel, ISeries series, string filePath, Func<string, T> parseLine, Action<T> append)
            : base(ownerChartWidget, panel, series, filePath)
        {
            _parseLine = parseLine;
            _append = append;
            // Why last: the streamer calls OnLine on its own thread as soon as it connects, and OnLine needs parseLine
            SeriesFileStreamer.Connect();
        }

        protected override void OnLine(string line)
        {
            // Why the catch: a partial or malformed line is skipped; the next one may parse
            T item;
            try
            {
                item = _parseLine(line);
            }
            catch
            {
                return;
            }
            _pendingItems.Enqueue(item);

            if (Interlocked.CompareExchange(ref _isFlushPosted, 1, 0) == 0)
                Dispatcher.UIThread.Post(FlushOnUiThread);
        }

        /// Appends every pending item to the series, then posts itself again if more arrived meanwhile.
        private void FlushOnUiThread()
        {
            // Step 1: the series drawn, once
            if (!IsAttachedToChartControl)
            {
                OwnerChartWidget.EnsurePanelInStack(Panel);
                OwnerChartWidget.ChartControlHost.AttachSeries(Series);
                IsAttachedToChartControl = true;
            }

            // Step 2: the pending items into the series
            bool isAppended = false;
            while (_pendingItems.TryDequeue(out T item))
            {
                _append(item);
                isAppended = true;
            }
            if (isAppended)
                OwnerChartWidget.EnsurePanelInStack(Panel);

            // Step 3: another pass for items that arrived after the queue emptied
            Interlocked.Exchange(ref _isFlushPosted, 0);
            if (!_pendingItems.IsEmpty && Interlocked.CompareExchange(ref _isFlushPosted, 1, 0) == 0)
                Dispatcher.UIThread.Post(FlushOnUiThread);
        }
    }
}
