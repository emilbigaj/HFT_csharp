using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Data;
using Tools;

namespace Calendar;

/// When a CME product group or market segment changes trading state, from CME's TradingSessionList.dat. A group's event carries
/// its root and the segment it trades in; a segment's event, its root empty, is Open while any of its groups is live and Closed
/// when none is: the CME server brings its iLink session up and down on it (see Spec.md "Calendar"). 64 bytes. Cold path.
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 64)]
[RegisterJson]
[method: MethodImpl(MethodImplOptions.AggressiveInlining)]
public struct SessionEvent() : ICalendarEvent<SessionEvent>
{
    public CalendarEventHeader CalendarEventHeader = new(CalendarEventType.Session);   // @0: Timestamp = when the state starts
    public String8 ProductGroupRoot;             // @24: tag 1151; empty on a segment's event
    public Timestamp TradeDate;                  // @32: tag 75 at 00:00 UTC; 0 on a segment's event
    public byte MarketSegmentId;                 // @40: tag 1300
    public TradingStatus TradingStatus;          // @41: a segment's is Open or Closed; @42-63 spare

    public static CalendarEventType CalendarEventType => CalendarEventType.Session;

    /// ProductGroup/<root> for a group's event, MarketSegment/<id> for a segment's.
    public readonly string GetSubdirectory() => ProductGroupRoot == default ? GetMarketSegmentSubdirectory(MarketSegmentId) : Path.Combine("ProductGroup", ProductGroupRoot.ToString());

    /// One group's or segment's change at one time: a moved change is a cancel and a new event.
    public readonly bool IsSameEvent(in SessionEvent other) =>
        CalendarEventHeader.Timestamp == other.CalendarEventHeader.Timestamp && ProductGroupRoot == other.ProductGroupRoot && MarketSegmentId == other.MarketSegmentId;

    /// The folder of a segment's events: MarketSegment/64.
    public static string GetMarketSegmentSubdirectory(byte marketSegmentId) => Path.Combine("MarketSegment", marketSegmentId.ToString(CultureInfo.InvariantCulture));

    /// The segment's event at this group change's time: Open or Closed.
    public readonly SessionEvent NewMarketSegmentEvent(bool isMarketSegmentOpen)
    {
        SessionEvent marketSegmentEvent = new() { MarketSegmentId = MarketSegmentId, TradingStatus = isMarketSegmentOpen ? TradingStatus.Open : TradingStatus.Closed };
        marketSegmentEvent.CalendarEventHeader.Timestamp = CalendarEventHeader.Timestamp;
        return marketSegmentEvent;
    }
}

/// Which session changes a handler gets: each set left empty matches any value. Cold path.
public struct SessionEventFilter() : ICalendarEventFilter<SessionEvent>
{
    public Bitset64 TradingStatuses = new();   // bit n = TradingStatus n
    public String8 ProductGroupRoot;   // e.g. "ES"; empty = any group, and the segments
    public byte MarketSegmentId;       // e.g. 64; 0 = any

    public readonly bool IsMatch(in SessionEvent sessionEvent) =>
        TradingStatuses.IsEmptyOrContains((int)sessionEvent.TradingStatus) && (ProductGroupRoot == default || ProductGroupRoot == sessionEvent.ProductGroupRoot)
        && (MarketSegmentId == 0 || MarketSegmentId == sessionEvent.MarketSegmentId);
}

/// A CME environment: its own session file and folder, and its server, CME_<environment>. A backtest reads Production's.
public enum CmeEnvironment : byte
{
    Production = 0,
    NewRelease = 1,
}

/// CME's trading sessions: TradingSessionList.dat, one FIX 35=BJ line per product group listing each trade date's state changes,
/// published each Sunday by anonymous FTP for each environment, and the session events it gives. Cold path: the calendar's clock
/// thread; allocates freely.
public static class TradingSessionList
{
    /// Where an environment's session events are filed, under the calendar's root beside the other types: Z:\SessionEvent\CME\Production.
    public static FileSystemPath GetDirectoryPath(CmeEnvironment cmeEnvironment) => CalendarEventFiles.GetDirectoryPath(CalendarEventType.Session) / "CME" / cmeEnvironment.ToString();

    /// An environment's file on CME's FTP site: New Release's is in NRCert.
    public static string GetUrl(CmeEnvironment cmeEnvironment) => cmeEnvironment switch
    {
        CmeEnvironment.Production => "ftp://ftp.cmegroup.com/SBEFix/Production/TradingSessionList.dat",
        CmeEnvironment.NewRelease => "ftp://ftp.cmegroup.com/SBEFix/NRCert/TradingSessionList.dat",
        _ => throw new ArgumentOutOfRangeException(nameof(cmeEnvironment), cmeEnvironment, "TradingSessionList.GetUrl: must be Production or NewRelease; add the new environment's file"),
    };

    private const char s_fieldSeparator = '\u0001';

    // Why 3 days: a file's last change is its last trade date's Friday close, and CME publishes the next on Sunday
    private static readonly Duration s_staleAfter = Duration.FromDays(3);

    // A test product: its 1227 ProductComplex names TEST or AUTOCERT. Why: CME lists test groups on real segments ($E "TEST MINI S&P
    // FUTURES" on 64), open through maintenance; counting them would open a segment then (ILink3's rule, see Spec.md "Sessions")
    private static readonly Regex s_testProductComplexRegex = new(@"\bTEST\b|AUTOCERT", RegexOptions.IgnoreCase);

    /// The environment's session events, downloaded now, its own week filed although it has happened. Throws when its file cannot be
    /// downloaded or read, or when its last change is more than 3 days before now: CME has not published the week's file.
    public static CalendarDownload<SessionEvent> Download(CmeEnvironment cmeEnvironment, Timestamp now)
    {
        string url = GetUrl(cmeEnvironment);
        CalendarDownload<SessionEvent> calendarDownload = FromText(DownloadText(url));
        Timestamp lastTimestamp = calendarDownload.SpansBySubdirectory.Count == 0 ? Timestamp.MinValue : calendarDownload.SpansBySubdirectory.Values.Max(calendarSpan => calendarSpan.End);
        if (lastTimestamp < now - s_staleAfter)
            throw new InvalidDataException($"TradingSessionList.Download: {url}'s last session change is at {lastTimestamp}, more than 3 days before {now}; CME has not published this week's file, check its FTP site");
        return calendarDownload with { ObservedStart = NewWeekStart(calendarDownload.CalendarEvents) };
    }

    // When the file's own week starts: 00:00 UTC on the Sunday before its first Monday trade date on or after the earliest it lists;
    // MaxValue with none. Why the Sunday: before it last week's groups, which this file does not list, still trade, so a segment's
    // state there is wrong; from it every real session is of a trade date this file lists (see Spec.md "Versions")
    private static Timestamp NewWeekStart(List<SessionEvent> sessionEvents)
    {
        // Step 1: the earliest group trade date. Why groups only: a segment's events carry no trade date
        Timestamp _earliestTradeDate = Timestamp.MaxValue;
        foreach (SessionEvent sessionEvent in sessionEvents)
        {
            if (sessionEvent.TradeDate != default && sessionEvent.TradeDate < _earliestTradeDate)
                _earliestTradeDate = sessionEvent.TradeDate;
        }
        if (_earliestTradeDate == Timestamp.MaxValue)
            return Timestamp.MaxValue;

        // Step 2: the Sunday before the first Monday on or after it
        return _earliestTradeDate.AddDays(((int)DayOfWeek.Monday - (int)_earliestTradeDate.DayOfWeek + 7) % 7 - 1);
    }

    /// Each group's changes and each segment's opens and closes, with each folder's span: a group's first change to its last, a
    /// segment's over its groups'. Test groups (segment NONE, or a TEST or AUTOCERT product complex) are skipped. Throws on a state it does not know.
    public static CalendarDownload<SessionEvent> FromText(string text)
    {
        // Step 1: each group's changes, widening its span
        CalendarDownload<SessionEvent> _calendarDownload = new(new(), new());
        foreach (string line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (SessionEvent groupSessionEvent in NewGroupSessionEvents(line))
            {
                _calendarDownload.CalendarEvents.Add(groupSessionEvent);
                _calendarDownload.WidenSpan(groupSessionEvent.GetSubdirectory(), groupSessionEvent.CalendarEventHeader.Timestamp);
            }
        }

        // Step 2: each segment's, from its groups'
        AddMarketSegmentEvents(_calendarDownload);
        return _calendarDownload;
    }

    // One line's group changes in time order, a later trade date's state winning at one instant and a repeated state dropped; none
    // for a test group
    private static List<SessionEvent> NewGroupSessionEvents(string line)
    {
        // Step 1: each state's start, with its trade date. Why one pass: FIX puts 1300 and 1151 before the trade dates
        List<SessionEvent> _sessionEvents = new();
        string _marketSegment = "";
        String8 _productGroupRoot = default;
        Timestamp _tradeDate = default;
        TradingStatus _tradingStatus = TradingStatus.Unknown;
        foreach (string field in line.Split(s_fieldSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string tag = field[..field.IndexOf('=')];
            string value = field[(tag.Length + 1)..];
            switch (tag)
            {
                case "1300" when value == "NONE":
                    return new List<SessionEvent>();
                case "1300":
                    _marketSegment = value;
                    break;
                case "1151":
                    _productGroupRoot = value;
                    break;
                case "1227" when s_testProductComplexRegex.IsMatch(value):
                    return new List<SessionEvent>();
                case "75":
                    _tradeDate = ParseUtc(value, "yyyyMMdd");
                    break;
                case "336":
                    _tradingStatus = FromTradingSessionId(value, line);
                    break;
                case "341":
                    SessionEvent sessionEvent = new() { ProductGroupRoot = _productGroupRoot, TradeDate = _tradeDate, MarketSegmentId = byte.Parse(_marketSegment, CultureInfo.InvariantCulture), TradingStatus = _tradingStatus };
                    sessionEvent.CalendarEventHeader.Timestamp = ParseUtc(value, "yyyyMMddHHmmssffffff");
                    _sessionEvents.Add(sessionEvent);
                    break;
            }
        }

        // Step 2: in time order, keeping only changes. Why sorted: a line lists trade dates, and a day's states, out of time order
        _sessionEvents.Sort((first, second) => first.CalendarEventHeader.Timestamp != second.CalendarEventHeader.Timestamp
            ? first.CalendarEventHeader.Timestamp.CompareTo(second.CalendarEventHeader.Timestamp) : first.TradeDate.CompareTo(second.TradeDate));
        List<SessionEvent> _changeSessionEvents = new();
        foreach (SessionEvent sessionEvent in _sessionEvents)
        {
            if (_changeSessionEvents.Count > 0 && _changeSessionEvents[^1].CalendarEventHeader.Timestamp == sessionEvent.CalendarEventHeader.Timestamp)
                _changeSessionEvents.RemoveAt(_changeSessionEvents.Count - 1);
            if (_changeSessionEvents.Count > 0 && _changeSessionEvents[^1].TradingStatus == sessionEvent.TradingStatus)
                continue;
            _changeSessionEvents.Add(sessionEvent);
        }
        return _changeSessionEvents;
    }

    /// Adds each segment's Open when its first group turns live and Closed when its last stops, deciding once per instant so groups
    /// swapping at one time do not blink it; each segment's span is widened over all its groups' changes. Live and the history builder share it.
    public static void AddMarketSegmentEvents(CalendarDownload<SessionEvent> calendarDownload)
    {
        // Step 1: every group change, by segment then time
        List<SessionEvent> groupSessionEvents = new(calendarDownload.CalendarEvents);
        groupSessionEvents.Sort((first, second) => first.MarketSegmentId != second.MarketSegmentId
            ? first.MarketSegmentId.CompareTo(second.MarketSegmentId) : first.CalendarEventHeader.Timestamp.CompareTo(second.CalendarEventHeader.Timestamp));

        // Step 2: each segment's live groups through time
        HashSet<String8> _liveProductGroupRoots = new();
        bool _isMarketSegmentOpen = false;
        for (int eventIndex = 0; eventIndex < groupSessionEvents.Count; eventIndex++)
        {
            SessionEvent groupSessionEvent = groupSessionEvents[eventIndex];
            bool isFirstOfMarketSegment = eventIndex == 0 || groupSessionEvents[eventIndex - 1].MarketSegmentId != groupSessionEvent.MarketSegmentId;
            if (isFirstOfMarketSegment)
            {
                _liveProductGroupRoots.Clear();
                _isMarketSegmentOpen = false;
            }
            if (IsLive(groupSessionEvent.TradingStatus))
                _liveProductGroupRoots.Add(groupSessionEvent.ProductGroupRoot);
            else
                _liveProductGroupRoots.Remove(groupSessionEvent.ProductGroupRoot);
            calendarDownload.WidenSpan(SessionEvent.GetMarketSegmentSubdirectory(groupSessionEvent.MarketSegmentId), groupSessionEvent.CalendarEventHeader.Timestamp);

            // Step 3: after an instant's last change, the segment's, when it differs
            bool isLastOfInstant = eventIndex == groupSessionEvents.Count - 1 || groupSessionEvents[eventIndex + 1].MarketSegmentId != groupSessionEvent.MarketSegmentId
                || groupSessionEvents[eventIndex + 1].CalendarEventHeader.Timestamp != groupSessionEvent.CalendarEventHeader.Timestamp;
            bool isMarketSegmentOpen = _liveProductGroupRoots.Count > 0;
            if (!isLastOfInstant || isMarketSegmentOpen == _isMarketSegmentOpen)
                continue;
            _isMarketSegmentOpen = isMarketSegmentOpen;
            calendarDownload.CalendarEvents.Add(groupSessionEvent.NewMarketSegmentEvent(isMarketSegmentOpen));
        }
    }

    // Why PostClose is live: the agreed iLink rule, the session stays up until every group is Closed or not available (see Spec.md "Calendar")
    private static bool IsLive(TradingStatus tradingStatus) =>
        tradingStatus is TradingStatus.PreOpen or TradingStatus.Open or TradingStatus.Halted or TradingStatus.PostClose;

    // CME's TradingSessionID (tag 336) as a trading status; throws on one not mapped, so a new state is added rather than misread
    private static TradingStatus FromTradingSessionId(string tradingSessionId, string line) => tradingSessionId switch
    {
        "21" => TradingStatus.PreOpen,
        "17" => TradingStatus.Open,
        "2" => TradingStatus.Halted,
        "26" => TradingStatus.PostClose,
        "4" => TradingStatus.Closed,
        "18" => TradingStatus.NotAvailableForTrading,
        _ => throw new InvalidDataException($"TradingSessionList.FromTradingSessionId: tag 336={tradingSessionId} in {line.Replace(s_fieldSeparator, '|')}, must be 2, 4, 17, 18, 21 or 26; map the new state to a TradingStatus"),
    };

    private static Timestamp ParseUtc(string value, string format) =>
        Timestamp.FromDateTime(DateTime.ParseExact(value, format, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal));

    // The file's text. Why FtpWebRequest despite being obsolete: it is .NET's only FTP client, and CME serves the file only by FTP
    private static string DownloadText(string url)
    {
#pragma warning disable SYSLIB0014
        FtpWebRequest ftpWebRequest = (FtpWebRequest)WebRequest.Create(url);
#pragma warning restore SYSLIB0014
        using WebResponse webResponse = ftpWebRequest.GetResponse();
        using StreamReader streamReader = new(webResponse.GetResponseStream(), Encoding.Latin1);
        return streamReader.ReadToEnd();
    }
}
