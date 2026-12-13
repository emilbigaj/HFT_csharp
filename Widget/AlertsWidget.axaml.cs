//BEGIN_FILE HFT/Widget/AlertsWidget.axaml.cs
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Threading;
using Data;
using Execution;
using Provider;
using Tools;

namespace Widget;

/// One alert as the grid shows it: when it was raised (UTC), its type and message, and for a rejection the order's symbol,
/// action, source and reasons. Each is the text Logging wrote, so a name an enum has since dropped still shows (files hold
/// the action Amend, now Replace). Built on the refresh timer's thread; cold path.
public sealed class WidgetAlert
{
    public string Timestamp { get; }              // "yyyy-MM-dd HH:mm:ss.fff_fff_fff", so it sorts as text; empty in alerts a build before 2026-09-24 wrote
    public string Type { get; }
    public string Symbol { get; }
    public string OrderTargetAction { get; }      // this and the next two: an OrderRejected alert's, empty on the others
    public string OrderRejectedSource { get; }
    public string OrderRejectedReasons { get; }
    public string Message { get; }

    public WidgetAlert(JsonElement alertJsonElement)
    {
        JsonElement orderRejectedJsonElement = alertJsonElement.TryGetProperty(nameof(Alert.Object), out JsonElement objectJsonElement) ? objectJsonElement : default;
        Timestamp = GetText(alertJsonElement, nameof(Alert.Timestamp));
        Type = GetText(alertJsonElement.GetProperty(nameof(Alert.Header)), nameof(Header<AlertType>.Type));
        Symbol = GetText(alertJsonElement, nameof(Alert.Symbol));
        OrderTargetAction = GetText(orderRejectedJsonElement, nameof(OrderRejected.OrderTargetAction));
        OrderRejectedSource = GetText(orderRejectedJsonElement, nameof(OrderRejected.OrderRejectedSource));
        OrderRejectedReasons = GetText(orderRejectedJsonElement, nameof(OrderRejected.OrderRejectedReasonsString));
        Message = GetText(alertJsonElement, nameof(Alert.Message));
    }

    /// A member's text as Logging wrote it; empty when the member is absent.
    private static string GetText(JsonElement jsonElement, string propertyName) => jsonElement.TryGetString(propertyName, out string text) ? text : "";

    /// Adds each whole alert in these bytes of an .alert file, oldest first, and returns the bytes read past: those alerts and
    /// any torn one between them. An alert still being written at the end is left for the next read.
    public static long AddWidgetAlerts(ReadOnlySpan<byte> alertBytes, List<WidgetAlert> widgetAlerts)
    {
        // Why AllowMultipleValues: Logging appends each alert as an indented JSON object, so a file is objects one after another
        Utf8JsonReader _utf8JsonReader = new(alertBytes, isFinalBlock: false, new JsonReaderState(new JsonReaderOptions { AllowMultipleValues = true }));
        long _consumedByteCount = 0;
        try
        {
            while (_utf8JsonReader.Read() && JsonDocument.TryParseValue(ref _utf8JsonReader, out JsonDocument? alertJsonDocument))
            {
                using (alertJsonDocument)
                    widgetAlerts.Add(new WidgetAlert(alertJsonDocument.RootElement));
                _consumedByteCount = _utf8JsonReader.BytesConsumed;
            }
            return _consumedByteCount;
        }
        catch (JsonException)
        {
            // Why: a Logging killed mid-alert leaves it torn, and the next Logging appends right after it; go on from the alert after (see Spec.md "Alerts widget")
            int tornAlertIndex = (int)_consumedByteCount + alertBytes[(int)_consumedByteCount..].IndexOf((byte)'{');
            int nextAlertIndex = IndexOfAlert(alertBytes, tornAlertIndex + 1);
            return nextAlertIndex < 0 ? _consumedByteCount : nextAlertIndex + AddWidgetAlerts(alertBytes[nextAlertIndex..], widgetAlerts);
        }
    }

    /// Where the first alert at or after this index starts, by how Logging indents one: "{", a line end, its Header two spaces
    /// in (a nested Header is four); -1 when none does.
    private static int IndexOfAlert(ReadOnlySpan<byte> alertBytes, int fromIndex)
    {
        int crlfAlertIndex = alertBytes[fromIndex..].IndexOf("{\r\n  \"Header\""u8);   // a file written on Windows
        int lfAlertIndex = alertBytes[fromIndex..].IndexOf("{\n  \"Header\""u8);       // one written on Linux (the CME box), synced to a desk
        int alertIndex = crlfAlertIndex < 0 || (lfAlertIndex >= 0 && lfAlertIndex < crlfAlertIndex) ? lfAlertIndex : crlfAlertIndex;
        return alertIndex < 0 ? -1 : fromIndex + alertIndex;
    }
}

/// Lists the alerts this workspace's processes raised today (UTC), newest at the top: the principal's folder holds its algo's,
/// and this GUI raises its own into its <name>_GUI<n> folder, each as Alerts/<yyyy-MM-dd>.alert written by Logging. Every
/// second it reads what the files gained. UI thread and the refresh timer's thread; cold path.
public sealed partial class AlertsWidget : UserControl, IWidget, IDisposable
{
    private const int s_maximumReadByteCount = 64 * 1024 * 1024;   // a pass reads at most this much of a file, the next pass the rest. Why: a simulation's alert file reaches 2 GB a day, more than one array holds

    private readonly WidgetRefreshTimer _refreshTimer;
    private readonly string[] _directoryPaths;   // the principal's folder, and this GUI's own unless they are one
    private DateTime _date;                      // the UTC day whose files are read; refresh timer thread only
    private long[] _readOffsets = [];            // per folder: the bytes of that day's file already shown; refresh timer thread only
    public AvaloniaList<WidgetAlert> Rows { get; } = new AvaloniaList<WidgetAlert>();

    public string Title { get; private set; }
    public double DefaultWidth => 1000;
    public double DefaultHeight => 400;

    public AlertsWidget()
    {
        _refreshTimer = null!;
        _directoryPaths = [];
        InitializeComponent();
        DataContext = this;
        Title = "Alerts (Design)";
    }

    public AlertsWidget(WorkspaceContext context)
    {
        Title = $"Alerts ({context.Primary.DirectoryName})";

        InitializeComponent();
        DataContext = this;
        AlertsGrid.ItemsSource = Rows;

        // Why both folders: the GUI's AlertManager writes under its own client name (they coincide when the workspace IS the _GUI client)
        string primaryDirectoryPath = context.Primary.DirectoryPath.Path;
        string manualDirectoryPath = context.Manual.Context.DirectoryPath.Path;
        _directoryPaths = string.Equals(manualDirectoryPath, primaryDirectoryPath, StringComparison.OrdinalIgnoreCase) ? [primaryDirectoryPath] : [primaryDirectoryPath, manualDirectoryPath];

        _refreshTimer = new WidgetRefreshTimer(nameof(AlertsWidget), 1000, Refresh);
    }

    /// Puts the alerts today's files gained since the last pass at the top of the grid, newest first.
    private void Refresh()
    {
        // Step 1: today's files by the UTC date, each read from its top once the day rolls
        DateTime date = DateTime.UtcNow.Date;
        if (date != _date)
            (_date, _readOffsets) = (date, new long[_directoryPaths.Length]);

        // Step 2: the whole alerts each file gained since the last pass
        List<WidgetAlert> _newWidgetAlerts = new();
        for (int directoryIndex = 0; directoryIndex < _directoryPaths.Length; directoryIndex++)
        {
            string alertsFilePath = Context.GetAlertsFilePath(_directoryPaths[directoryIndex], date);
            if (File.Exists(alertsFilePath))
                _readOffsets[directoryIndex] += WidgetAlert.AddWidgetAlerts(ReadBytesFrom(alertsFilePath, _readOffsets[directoryIndex]), _newWidgetAlerts);
        }
        if (_newWidgetAlerts.Count == 0)
            return;

        // Step 3: newest first, above the rows already shown. Why OrderByDescending: it is stable, and two folders' alerts interleave by time
        List<WidgetAlert> newestFirstWidgetAlerts = _newWidgetAlerts.OrderByDescending(widgetAlert => widgetAlert.Timestamp, StringComparer.Ordinal).ToList();
        Dispatcher.UIThread.Post(() => Rows.InsertRange(0, newestFirstWidgetAlerts));
    }

    /// The file's bytes from this offset on, at most s_maximumReadByteCount of them, read while Logging appends to it.
    private static byte[] ReadBytesFrom(string filePath, long offset)
    {
        using FileStream fileStream = new(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        byte[] bytes = new byte[Math.Min(fileStream.Length - offset, s_maximumReadByteCount)];
        fileStream.Position = offset;
        fileStream.ReadExactly(bytes);
        return bytes;
    }

    public string? SaveStateJson() => DataGridWidgetState.NewStateJson(AlertsGrid);
    public void LoadStateJson(string? json) => DataGridWidgetState.LoadStateJson(AlertsGrid, json);
    public void Dispose() => _refreshTimer?.Dispose();
}
//END_FILE HFT/Widget/AlertsWidget.axaml.cs
