//BEGIN_FILE HFT/Logging/LoggingServer.cs
using Data;
using Execution;
using Socket;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Tools;
using Strategy;
using Provider;
using System.Text.Json;
using System.Linq;
using System;
using System.Runtime.CompilerServices;

namespace Logging;

public readonly struct PooledBuffer
{
    public readonly byte[] Array;
    public readonly int Length;

    public PooledBuffer(byte[] array, int length)
    {
        Array = array;
        Length = length;
    }

    public ReadOnlySpan<byte> Span
    {
        get
        {
            return new ReadOnlySpan<byte>(Array, 0, Length);
        }
    }
}

public enum ReaderStatus
{
    Sleeping,
    Queued,
    Busy,
}

public interface IReader : IEquatable<IReader>, IDisposable
{
    ReaderStatus Status { get; set; }
    bool IsDisposed { get; }
    string Name { get; }
    IObjectWriter Writer { get; }
    ReadStatus GetReadStatus();
    ReadStatus TryRead(List<PooledBuffer> results);
    bool IsPendingDispose { get; set; }
}

public class ClientSocketReader : IReader
{
    public ref readonly SocketHeader SocketHeader => ref _socketListener.SocketHeader;
    public ReaderStatus Status { get; set; } = ReaderStatus.Sleeping;
    public readonly SocketListener _socketListener;
    private readonly string _name;
    private readonly IObjectWriter _writer;
    private volatile bool _isPendingDispose;

    public bool IsDisposed => _socketListener.IsDisposed;
    public ClientSocketReader(SocketListener socketListener, string name, IObjectWriter writer)
    {
        _socketListener = socketListener;
        _name = name;
        _writer = writer;
    }

    public string Name => _name;
    public IObjectWriter Writer => _writer;

    public bool IsPendingDispose
    {
        get => _isPendingDispose;
        set => _isPendingDispose = value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ReadStatus Min(ReadStatus left, ReadStatus right)
    {
        return (ReadStatus)Math.Min((byte)left, (byte)right);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadStatus GetReadStatus()
    {
        // Channel 0 = admin; channels 1..N = per-CoreGroupId execution. Any channel with New means work.
        ReadStatus readStatus = ReadStatus.Closed;
        for (int channel = 0; channel < _socketListener.ClientToServerChannelCount; channel++)
        {
            readStatus = Min(_socketListener.GetClientToServerReadStatus(channel), readStatus);
            if (readStatus == ReadStatus.New)
                return readStatus;
        }
        for (int channel = 0; channel < _socketListener.ServerToClientChannelCount; channel++)
        {
            readStatus = Min(_socketListener.GetServerToClientReadStatus(channel), readStatus);
            if (readStatus == ReadStatus.New)
                return readStatus;
        }

        // Rings are empty. If we're still holding a tail and the source has gone idle for >= the margin,
        // signal New so the poller schedules a drain that flushes it (the "11th record never arrives" case).
        // Count check first so the clock read is skipped for idle readers with nothing held.
        if (_waterMarkBuffer.Count > 0 && (Timestamp.UtcNow - _lastDataTime) >= WatermarkMargin)
            return ReadStatus.New;

        return readStatus;
    }


    // Sort key: the NicTimestamp every order record carries; RiskLimit has no OrderHeader, so its own Timestamp; control requests and message-efficiency rows carry none, so the high-water mark.
    protected static Timestamp GetNicTimestamp(ReadOnlySpan<byte> rsrc, Timestamp @default)
    {
        Timestamp nicTimestamp;
        switch (rsrc[0])
        {
            case (byte)OrderType.RiskLimit:
                nicTimestamp = MemoryMarshal.AsRef<RiskLimit>(rsrc).Timestamp;
                break;
            case (byte)OrderType.MessageEfficiency:
            case (byte)ControlType.AlgoStatus:
            case (byte)ControlType.RiskLimit:
            case (byte)ControlType.RiskLimitRequest:
            case (byte)ControlType.TransferPosition:
                return @default; // requests and message-efficiency rows carry no timestamp: sort at the high-water mark, arrival order kept
            default:
                nicTimestamp = MemoryMarshal.AsRef<OrderHeader>(rsrc.Slice(Unsafe.SizeOf<Header<OrderType>>())).NicTimestamp;
                break;
        }
        return nicTimestamp == Timestamp.MinValue || nicTimestamp.NanosSinceEpoch == 0 ? @default : nicTimestamp;
    }

    List<PooledBuffer> _waterMarkBuffer = new List<PooledBuffer>();
    Timestamp _maxSeen = Timestamp.MinValue;   // NIC-time high-water mark, persisted across passes
    Timestamp _lastDataTime = Timestamp.UtcNow; // wall-clock of the last real read; drives the idle-flush of the held tail

    // Order is guaranteed only while no active channel's reads lag the leading edge by more than this.
    // It must exceed how long one pass takes to drain every channel (plus scheduling/GC jitter) and how stale a
    // timestamp can be when written, NOT the poll interval: a pass drains every channel, so a record read in a
    // later pass was written after this pass read its channel (see Spec.md "Logging polls every 100 ms live").
    static readonly Duration WatermarkMargin = Duration.FromMilliseconds(10);

    public ReadStatus TryRead(List<PooledBuffer> results)
    {
        Timestamp @default = _maxSeen;
        ReadStatus overallStatus = ReadStatus.Empty;
        ReadOnlySpan<byte> rsrc;
        ReadStatus readStatus;

        // Records held above last pass's watermark ride forward; admin (no timestamp) stays causal-first.
        List<PooledBuffer> executions = _waterMarkBuffer;
        _waterMarkBuffer = new List<PooledBuffer>();
        List<PooledBuffer> serverToClientAdmin = new List<PooledBuffer>();
        List<PooledBuffer> clientToServerAdmin = new List<PooledBuffer>();

        // Drain every channel once. Admin (channel 0) -> its own list; executions -> the buffer, advancing
        // maxSeen by each record's timestamp (the event-time "now", so this works live and in backtest).
        for (int channel = 0; channel < _socketListener.ServerToClientChannelCount; channel++)
        {
            bool isExec = channel != SocketChannel.Admin;
            List<PooledBuffer> dst = isExec ? executions : serverToClientAdmin;
            while ((readStatus = _socketListener.TryReadServerToClient(channel, out rsrc)) == ReadStatus.New)
            {
                if (isExec) _maxSeen = Timestamp.Max(GetNicTimestamp(rsrc, @default), _maxSeen);
                byte[] buffer = ThreadArrayPool<byte>.Rent(rsrc.Length);
                rsrc.CopyTo(buffer);
                dst.Add(new PooledBuffer(buffer, rsrc.Length));
                overallStatus = ReadStatus.New;
            }
            overallStatus = Min(readStatus, overallStatus);
        }
        for (int channel = 0; channel < _socketListener.ClientToServerChannelCount; channel++)
        {
            bool isExec = channel != SocketChannel.Admin;
            List<PooledBuffer> dst = isExec ? executions : clientToServerAdmin;
            while ((readStatus = _socketListener.TryReadClientToServer(channel, out rsrc)) == ReadStatus.New)
            {
                if (isExec) _maxSeen = Timestamp.Max(GetNicTimestamp(rsrc, @default), _maxSeen);
                byte[] buffer = ThreadArrayPool<byte>.Rent(rsrc.Length);
                rsrc.CopyTo(buffer);
                dst.Add(new PooledBuffer(buffer, rsrc.Length));
                overallStatus = ReadStatus.New;
            }
            overallStatus = Min(readStatus, overallStatus);
        }

        // Release everything older than (maxSeen - margin) in timestamp order; hold the newer records for
        // next pass (a lagging channel could still emit something earlier). Sorted -> the split is one index.
        Timestamp watermark = _maxSeen - WatermarkMargin;
        // OrderBy, not List.Sort: stability is the point — a target and the message that triggered it
        // share one NicTimestamp and must keep arrival order (server-to-client is drained first).
        executions = executions.OrderBy(pb => GetNicTimestamp(pb.Span, @default)).ToList();
        int hold = executions.FindIndex(pb => GetNicTimestamp(pb.Span, @default) > watermark);
        if (hold < 0) hold = executions.Count;

        results.AddRange(clientToServerAdmin);
        results.AddRange(serverToClientAdmin);
        results.AddRange(executions.GetRange(0, hold));
        _waterMarkBuffer.AddRange(executions.GetRange(hold, executions.Count - hold));

        if (overallStatus == ReadStatus.New)
        {
            _lastDataTime = Timestamp.UtcNow;   // saw real data -> reset the idle clock (never on the carry-forward)
        }
        else if (_waterMarkBuffer.Count > 0 && (Timestamp.UtcNow - _lastDataTime) >= WatermarkMargin)
        {
            // Source idle >= margin with rings drained: flush the held tail (already sorted) so it isn't
            // stranded until Dispose. Signal New so DrainReader writes it.
            results.AddRange(_waterMarkBuffer);
            _waterMarkBuffer.Clear();
            overallStatus = ReadStatus.New;
        }
        return overallStatus;
    }

    public bool Equals(IReader? other)
    {
        return other is ClientSocketReader lr && _socketListener == lr._socketListener;
    }

    public override int GetHashCode()
    {
        return _socketListener.GetHashCode();
    }

    public void Dispose()
    {
        // Final drain + flush: pull anything still in the rings (one last TryRead), then write it plus
        // everything the watermark is still holding, in timestamp order — nothing is lost on teardown.
        List<PooledBuffer> tail = new List<PooledBuffer>();
        TryRead(tail);                       // drains the channels; releases <= watermark into `tail`
        tail.AddRange(_waterMarkBuffer);     // append the held remainder (already sorted, all newer)
        foreach (PooledBuffer pb in tail)
        {
            Writer.Write(pb.Span);
            ThreadArrayPool<byte>.Return(pb.Array);
        }
        Writer.Flush();
        _waterMarkBuffer.Clear();

        _socketListener.Dispose();
        Writer.Dispose();
    }
}

public class LoggingSocketReader : IReader
{
    public ReaderStatus Status { get; set; } = ReaderStatus.Sleeping;
    public readonly int ClientId;
    public readonly ServerSocket ServerSocket;
    private readonly int _channelCount;
    private readonly string _name;
    private readonly IObjectWriter _writer;
    private volatile bool _isPendingDispose;
    private volatile bool _isDisposed = false;

    public bool IsDisposed => _isDisposed;
    public LoggingSocketReader(ServerSocket serverSocket, int clientId, int channelCount, string name, IObjectWriter writer)
    {
        ServerSocket = serverSocket;
        ClientId = clientId;
        _channelCount = channelCount;
        _name = name;
        _writer = writer;
    }

    public string Name => _name;
    public IObjectWriter Writer => _writer;

    public bool IsPendingDispose
    {
        get => _isPendingDispose;
        set => _isPendingDispose = value;
    }

    public ReadStatus GetReadStatus()
    {
        // A direct socket may be multi-channel (e.g. .audit: channel index == CoreGroupId, 0 = admin).
        // New on any channel means work; otherwise propagate Closed so the poller can drop the client.
        ReadStatus status = ReadStatus.Empty;
        for (int channel = 0; channel < _channelCount; channel++)
        {
            ReadStatus s = ServerSocket.GetReadStatus(ClientId, channel);
            if (s == ReadStatus.New)
                return ReadStatus.New;
            if (s == ReadStatus.Closed)
                status = ReadStatus.Closed;
        }
        return status;
    }

    // New if any channel had records, otherwise Empty. Why never Closed: the listen thread ends this reader, once the link is dropped; a worker must not (see Spec.md).
    public ReadStatus TryRead(List<PooledBuffer> results)
    {
        bool hasData = false;

        // Channel 0 = admin audit (drained first so AllocateInstrument symbol mappings precede the
        // fills that reference them); channels 1..N = per-CoreGroup audit.
        for (int channel = 0; channel < _channelCount; channel++)
        {
            // Why not ServerSocket.TryRead: that refuses a closed link, and Logging records everything its writer wrote (see Spec.md)
            while (ServerSocket.TryReadToEnd(ClientId, channel, out ReadOnlySpan<byte> src) == ReadStatus.New)
            {
                byte[] buffer = ThreadArrayPool<byte>.Rent(src.Length);
                src.CopyTo(buffer);
                results.Add(new PooledBuffer(buffer, src.Length));
                hasData = true;
            }
        }

        return hasData ? ReadStatus.New : ReadStatus.Empty;
    }

    public bool Equals(IReader? other)
    {
        return other is LoggingSocketReader cr && ClientId == cr.ClientId && ServerSocket == cr.ServerSocket;
    }

    public override int GetHashCode()
    {
        return ClientId.GetHashCode();
    }

    public void Dispose()
    {
        // Why locked: a read holds this lock (LoggingServer.DrainReader), so none is in the ring when this returns and none starts after it
        lock (Writer.Lock)
        {
            if (_isDisposed) return;
            _isDisposed = true;
        }
        Writer.Dispose();
    }
}

public class LoggingServer : IDisposable
{
    public event Action<Exception>? Exception;
    private readonly int _maxWorkerThreads = Math.Min(Math.Min(LowLatency.HouseKeepingCores.Length, Environment.ProcessorCount), 8);
    private readonly ServerSocket _serverSocket;

    private readonly ConcurrentDictionary<string, IReader> _clients = new ConcurrentDictionary<string, IReader>();
    private readonly ConcurrentDictionary<IReader, byte> _sleeping = new ConcurrentDictionary<IReader, byte>();
    private readonly ConcurrentQueue<IReader> _busy = new ConcurrentQueue<IReader>();

    private readonly SemaphoreSlim _workAvailable = new SemaphoreSlim(0);
    private readonly object _lifecycleLock = new object();

    private Thread? _pollerThread;
    private readonly List<Thread> _workerThreads = new List<Thread>();
    private int _workerThreadCount;
    private volatile bool _disposed;
    private SocketHeader?[] _clientSocketHeaders;
    private readonly int Capacity = 1024;
    private const int s_realtimePollIntervalMilliseconds = 100;

    public Logger Logger { get; }
    public Telegram? Alerts { get; }   // the server's Alert chat; null only in a simulation whose server has no Telegram/Alert.telegramconfig
    public FileSystemPath Name { get; }

    public LoggingServer(FileSystemPath name)
    {
        if (name.ToString().Contains("realtime", StringComparison.OrdinalIgnoreCase))
            Clock.Mode = ClockMode.Realtime;
        if (name.ToString().Contains("simulation", StringComparison.OrdinalIgnoreCase))
            Clock.Mode = ClockMode.Simulation;

        Name = name;
        Logger = new Logger(Name)
        {
            ToConsole = true,
            ToFile = true,
        };
        FileSystemPath alertConfigFilePath = Context.GetTelegramFilePath(Path.GetDirectoryName(Name.Path)!, "Alert");   // Name is <server>/LoggingServer
        bool isAlertConfigFound = File.Exists(alertConfigFilePath);
        if (!isAlertConfigFound && Clock.Mode == ClockMode.Realtime)
            throw new InvalidOperationException($"LoggingServer.LoggingServer({Name}): no {alertConfigFilePath}, a Realtime server must have one; create it and start Logging again");
        Alerts = isAlertConfigFound ? new Telegram(alertConfigFilePath) { Logger = Logger } : null;
        if (Alerts == null)
            Log($"LoggingServer.LoggingServer({Name}): no {alertConfigFilePath}; alerts are written to file and not sent to Telegram");
        _clientSocketHeaders = new SocketHeader?[Capacity];
        _serverSocket = new ServerSocket(name, Capacity);
        _serverSocket.AllocateClientId = ClientIdAllocator;
        _serverSocket.DeallocateClient = ClientDeallocator;
        _serverSocket.ClientAllocated += OnDirectSubscribed;
        _serverSocket.ClientClosed += OnDirectClosed;
        _serverSocket.ClientDeallocated += OnDirectUnsubscribed;
        Application.AddExitAction("Dispose LoggingServer", Dispose);
    }

    
    private int ClientIdAllocator(in SocketHeader socketHeader)
    {
        for (int i = 0; i < _clientSocketHeaders.Length; i++)
        {
            if (_clientSocketHeaders[i]?.ClientName == socketHeader.ClientName)
                return i;
        }
        int clientId = 0;
        while(clientId < _clientSocketHeaders.Length && _clientSocketHeaders[clientId] != null)
        {
            clientId++;
        }
        if (clientId >= _clientSocketHeaders.Length)
            return -1; // No available client ID

        SocketHeader socketHeaderCopy = socketHeader;
        socketHeaderCopy.ClientId = clientId;
        _clientSocketHeaders[socketHeaderCopy.ClientId] = socketHeaderCopy;
        return socketHeaderCopy.ClientId;
    }

    private SocketHeader ClientDeallocator(int clientId)
    {
        SocketHeader socketHeader = _clientSocketHeaders[clientId]!.Value;
        _clientSocketHeaders[clientId] = null;
        return socketHeader;
    }
    

    public void Log(params object[] items)
    {
        Logger.Log(Name, items);
    }

    public void Start()
    {
        _serverSocket.Listen();
        // Why only live: in a backtest the simulator writes the calendar, on its own clock (see Spec.md "Calendar")
        if (Clock.Mode == ClockMode.Realtime)
            LowLatency.StartBackgroundThread("LoggingServer.Calendar", CalendarLoop);
    }

    // The calendar, live: at startup and every whole hour, which includes each UTC midnight, files this week's economic feed and the
    // allocated futures' dates, then rewrites the window from the files (see Spec.md "Calendar"). Its own thread, until the process exits.
    private void CalendarLoop()
    {
        // Step 1: the server's context, once the server is up (its constructor waits for the header), and the window to write
        ServerContext serverContext = new ServerContext(Path.GetDirectoryName(Name.Path)!, Access.Read);
        CalendarEvents calendarEventsWriter = serverContext.NewCalendarEventsWriter();
        while (!_disposed)
        {
            // Step 2: this hour's calendar. Why the catch: one failed hour must not end the calendar; the next hour retries
            try
            {
                WriteCalendar(serverContext, calendarEventsWriter);
            }
            catch (Exception exception)
            {
                OnException(exception);
            }

            // Step 3: sleep to the next whole hour
            Timestamp now = Clock.Now;
            Timestamp nextHour = new Timestamp((now.NanosSinceEpoch / Duration.NanosecondsPerHour + 1) * Duration.NanosecondsPerHour);
            Thread.Sleep((nextHour - now).ToTimeSpanLossy());
        }
    }

    // One pass: the feed and the allocated futures' dates filed, then the window from the files.
    private void WriteCalendar(ServerContext serverContext, CalendarEvents calendarEventsWriter)
    {
        // Step 1: this week's economic feed. Why the catch: a feed that is down or refusing must not stop the window being rewritten from the files
        List<CalendarEvent128> _calendarEvent128s = new();
        try
        {
            _calendarEvent128s.AddRange(ForexFactoryCalendar.FetchThisWeek());
        }
        catch (Exception exception)
        {
            Log($"LoggingServer.WriteCalendar: the economic feed failed, retried next hour: {exception.Message}");
        }

        // Step 2: the allocated futures' dates, from their headers (the catalog's schedule is only the simulator's), then everything new filed
        foreach (int instrumentId in serverContext.InstrumentIds)
        {
            int instrumentHeaderId = serverContext.GetInstrumentHeaderIdByInstrumentId(instrumentId).GetReadonlyRef();
            bool isFuture = serverContext.GetInstrumentHeader(instrumentHeaderId).TryCopy(out InstrumentHeader256 header256) && header256.AsInstrumentHeader().Definition.InstrumentType == InstrumentType.Future;
            if (isFuture)
                ContractEvent.AddContractEvents(in header256.AsFuture(), schedule: null, _calendarEvent128s);
        }
        int appendedCount = CalendarEventFiles.AppendCalendarEvents(serverContext.DirectoryPath, _calendarEvent128s);

        // Step 3: the window from the files
        Timestamp now = Clock.Now;
        List<CalendarEvent128> filedCalendarEvent128s = CalendarEventFiles.ReadCalendarEvents(serverContext.DirectoryPath, CalendarEvents.GetWindowStart(now), CalendarEvents.GetWindowEnd(now));
        int overflowCount = calendarEventsWriter.WriteWindow(CollectionsMarshal.AsSpan(filedCalendarEvent128s), now);
        Log($"LoggingServer.WriteCalendar: {appendedCount} lines filed, {filedCalendarEvent128s.Count - overflowCount} events in the window, {overflowCount} did not fit");
    }

    private void OnDirectSubscribed(in SocketHeader socketHeader)
    {
        try
        {
            Log(new Dictionary<string, object>
            {
                ["Event"] = "OnDirectSubscribed",
                ["Name"] = socketHeader.Name,
                ["SocketHeader"] = socketHeader,
                ["ClientId"] = socketHeader.ClientId
            });

            string uniqueName = socketHeader.Name;

            if (_clients.TryGetValue(uniqueName, out IReader? existing))
            {
                // Same deferred-removal race as OnChildSubscribed, but here a resubscribe over a
                // reader still queued for disposal would throw instead of returning — losing the
                // .server/.audit tap via the exception handler. Retire it and rebuild.
                if (!existing.IsPendingDispose)
                    throw new ArgumentException($"Client {uniqueName} already subscribed.", nameof(socketHeader.ClientId));

                RemoveClient(uniqueName, true);
            }

            string clientName = socketHeader.ClientName.ToString();
            string ext = Path.GetExtension(clientName).TrimStart('.');

            IObjectWriter fileWriter;

            if (string.Equals(ext, "server", StringComparison.OrdinalIgnoreCase))
            {
                SocketHeaderWriter headerWriter = new SocketHeaderWriter(clientName);
                headerWriter.ChildSubscribed = OnChildSubscribed;
                headerWriter.ChildUnsubscribed = OnChildUnsubscribed;
                fileWriter = headerWriter;
            }
            else
            {
                if (!Enum.TryParse<FileType>(ext, true, out FileType fileType))
                    throw new ArgumentException($"Invalid FileType extension: {ext}");
                fileWriter = CreateWriterForType(fileType, clientName);
            }

            IReader reader = new LoggingSocketReader(_serverSocket, socketHeader.ClientId, socketHeader.ClientToServerChannelCount, uniqueName, fileWriter);
            AddClient(reader, false);
        }
        catch (Exception ex)
        {
            OnException(ex);
        }
    }

    // The socket's listen thread, the moment a direct link closes: reads what its writer left straight away, since the poller no longer looks at a closed link (see Spec.md).
    private void OnDirectClosed(int clientId)
    {
        if (_clientSocketHeaders[clientId] is SocketHeader socketHeader && _clients.TryGetValue(socketHeader.Name, out IReader? reader))
            DrainReader(reader);
    }

    private void OnDirectUnsubscribed(in SocketHeader socketHeader)
    {
        try
        {
            if (!_clients.TryGetValue(socketHeader.Name, out IReader? reader))
                return;

            Log(new Dictionary<string, object>
            {
                ["Event"] = "OnDirectUnsubscribed",
                ["Name"] = socketHeader.Name,
                ["SocketHeader"] = socketHeader,
                ["ClientId"] = socketHeader.ClientId
            });
            // Why here and not left to a worker: this is the socket's listen thread, which unmaps the link's ring when this returns (see Spec.md)
            reader.Dispose();
            RemoveClient(socketHeader.Name);

        }
        catch (Exception ex)
        {
            OnException(ex);
        }
    }

    private void OnChildSubscribed(SocketHeader socketHeader)
    {
        try
        {
            Log(new Dictionary<string, object>
            {
                ["Event"] = "OnChildSubscribed",
                ["Name"] = socketHeader.Name,
                ["SocketHeader"] = socketHeader
            });

            string uniqueName = socketHeader.Name;
            if (_clients.TryGetValue(uniqueName, out IReader? existing))
            {
                if (!existing.IsPendingDispose)
                    return;

                RemoveClient(uniqueName, true);
            }

            string directoryPath = socketHeader.ClientName.ToString();

            SocketListener socketListener = new SocketListener(socketHeader);
            IObjectWriter fileWriter = new AuditWriter(directoryPath, socketHeader.ServerName.ToString());

            IReader reader = new ClientSocketReader(socketListener, uniqueName, fileWriter);

            AddClient(reader, true);
        }
        catch (Exception ex)
        {
            OnException(ex);
        }
    }

    private void OnChildUnsubscribed(SocketHeader socketHeader)
    {
        try
        {
            Log(new Dictionary<string, object>
            {
                ["Event"] = "OnChildUnsubscribed",
                ["Name"] = socketHeader.Name,
                ["SocketHeader"] = socketHeader
            });
            RemoveClient(socketHeader.Name);
        }
        catch (Exception ex)
        {
            OnException(ex);
        }
    }

    private void OnException(Exception ex)
    {
        Log(ex);
        Exception?.Invoke(ex);
    }

    private IObjectWriter CreateWriterForType(FileType fileType, string clientName)
    {
        return fileType switch
        {
            FileType.Point => new ObjectWriter<Point>(clientName),
            FileType.Pair => new ObjectWriter<Pair>(clientName),
            FileType.Fill => new ObjectWriter<Fill>(clientName),
            FileType.Candle => new ObjectWriter<Candle>(clientName),
            FileType.Histogram => new ObjectWriter<Histogram>(clientName),
            FileType.Factor => new ObjectWriter<FactorPoint>(clientName),
            FileType.Mean => new ObjectWriter<MeanPoint>(clientName),
            FileType.StdDev => new ObjectWriter<StdDevPoint>(clientName),
            FileType.Correl => new ObjectWriter<CorrelPoint>(clientName),
            FileType.Markout => new ObjectWriter<Markout>(clientName),
            FileType.Alert => new AlertWriter(clientName, Alerts),
            FileType.Audit => new AuditWriter(clientName),
            _ => throw new ArgumentException($"Unsupported file type {fileType}")
        };
    }

    private void EnsurePollerAndWorkersStarted()
    {
        try
        {
            lock (_lifecycleLock)
            {
                if (_disposed) return;
                if (_pollerThread == null)
                {
                    // FIX: Use the escaper to keep this off the isolated core
                    _pollerThread = LowLatency.StartBackgroundThread("LoggingServer.Poller", PollerLoop);
                }

                while (_workerThreadCount < _maxWorkerThreads)
                {
                    // FIX: Use the escaper for logging workers
                    Thread worker = LowLatency.StartBackgroundThread($"LoggingServer.Worker#{_workerThreadCount + 1}", WorkerLoop);
                    _workerThreadCount++;
                    _workerThreads.Add(worker);
                }
            }
        }
        catch (Exception ex)
        {
            OnException(ex);
        }

    }

    // Live, one pass per 100 ms; a simulation polls continuously, since at Max speed a backtest could lap a 2 MB ring in 100 ms (see Spec.md "Logging polls every 100 ms live").
    private void PollerLoop()
    {
        SpinWait spinWait = new SpinWait();
        while (!_disposed)
        {
            try
            {
                bool anyWorkThisPass = false;

                foreach (var kvp in _sleeping)
                {
                    IReader reader = kvp.Key;
                    ReadStatus status;

                    try
                    {
                        status = reader.GetReadStatus();
                    }
                    catch (Exception ex)
                    {
                        OnException(ex);
                        continue;
                    }

                    if (status == ReadStatus.New || reader.IsPendingDispose)
                    {
                        if (_sleeping.TryRemove(reader, out _))
                        {
                            reader.Status = ReaderStatus.Queued;
                            _busy.Enqueue(reader);
                            _workAvailable.Release();
                            anyWorkThisPass = true;
                        }
                    }
                }

                // Why sleep live: a continuous poll reads the line each writer writes next, so each write waits to take it back
                if (Clock.Mode == ClockMode.Realtime)
                {
                    Thread.Sleep(s_realtimePollIntervalMilliseconds);
                }
                else if (!anyWorkThisPass)
                {
                    spinWait.SpinOnce();
                }
                else
                {
                    spinWait.Reset();
                }
            }
            catch (Exception ex)
            {
                OnException(ex);
            }
        }
    }

    private void AddClient(IReader reader, bool isChild)
    {
        if (_clients.TryAdd(reader.Name, reader))
        {
            Log(new Dictionary<string, object>
            {
                ["Event"] = "AddClient",
                ["Name"] = reader.Name,
                ["Source"] = isChild ? "Child" : "Direct"
            });
            _sleeping.TryAdd(reader, 0);
            EnsurePollerAndWorkersStarted();
        }
        else
        {
            reader.Dispose();
        }
    }

    private void RemoveClient(string name, bool disposeNow = false)
    {
        try
        {
            if (!_clients.TryGetValue(name, out IReader? reader))
                return;

            Log(new Dictionary<string, object>
            {
                ["Event"] = "RemoveClient",
                ["Name"] = reader.Name,
                ["DisposeNow"] = disposeNow
            });

            if (reader.Writer is SocketHeaderWriter socketHeaderWriter)
            {
                socketHeaderWriter.ChildSubscribed -= OnChildSubscribed;
                socketHeaderWriter.UnsubscribeChildren();
                socketHeaderWriter.ChildUnsubscribed -= OnChildUnsubscribed;
            }

            reader.IsPendingDispose = true;
            if (_sleeping.TryRemove(reader, out _))
            {
                _busy.Enqueue(reader);
                _workAvailable.Release();
            }

            if (disposeNow)
            {
                if (_clients.TryRemove(new KeyValuePair<string, IReader>(name, reader)))
                {
                    reader.Dispose();
                }
            }
        }
        catch (Exception ex)
        {
            OnException(ex);
        }
    }

    private int _busyWorkers = 0;

    private void WorkerLoop()
    {
        while (true)
        {
            try
            {
                _workAvailable.Wait();
                Interlocked.Increment(ref _busyWorkers);

                if (_busy.TryDequeue(out IReader? reader))
                {
                    ReadStatus readStatus = DrainReader(reader);

                    if (readStatus == ReadStatus.Closed || reader.IsPendingDispose)
                    {
                        RemoveClient(reader.Name, true);
                    }
                    else
                    {
                        _sleeping.TryAdd(reader, 0);
                    }
                }

                if (_disposed && _clients.IsEmpty)
                    return;
            }
            catch (Exception ex)
            {
                OnException(ex);
            }
            finally
            {
                Interlocked.Decrement(ref _busyWorkers);
            }
        }
    }

    private ReadStatus DrainReader(IReader reader)
    {
        reader.Status = ReaderStatus.Busy;
        try
        {
            IObjectWriter fileWriter = reader.Writer;
            lock (fileWriter.Lock)
            {
                if (reader.IsDisposed)
                    return ReadStatus.Closed;

                List<PooledBuffer> results = new List<PooledBuffer>();
                ReadStatus readStatus = reader.TryRead(results);
                if (readStatus == ReadStatus.New)
                {
                    foreach (PooledBuffer pooledBuffer in results)
                    {
                        fileWriter.Write(pooledBuffer.Span);
                        ThreadArrayPool<byte>.Return(pooledBuffer.Array);
                    }
                    results.Clear();
                    fileWriter.Flush();
                }
                return _disposed || readStatus == ReadStatus.Closed ? ReadStatus.Closed : ReadStatus.Empty;
            }
        }
        catch (Exception ex)
        {
            Log($"DrainReader({reader.Name}) Failed.");
            OnException(ex);
            return ReadStatus.Empty;
        }
        finally
        {
            reader.Status = ReaderStatus.Sleeping;
        }
    }

    private int _disposeCASLock = 0;
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeCASLock, 1) == 1)
        {
            return;
        }
        _disposed = true;

        try
        {

            _serverSocket.ClientAllocated -= OnDirectSubscribed;
            _serverSocket.ClientClosed -= OnDirectClosed;
            _serverSocket.ClientDeallocated -= OnDirectUnsubscribed;

            Thread current = Thread.CurrentThread;
            if (_pollerThread != null && _pollerThread != current)
                try { _pollerThread.Join(); } catch { }

            while (_clients.Count > 0 || _busy.Count > 0 || _busyWorkers > 0)
            {
                foreach (IReader reader in _clients.Values)
                {
                    RemoveClient(reader.Name);
                }
                Thread.SpinWait(1000); // about 10 microseconds
            }

            if (_workerThreadCount > 0)
                _workAvailable.Release(_workerThreadCount * 2);

            foreach (Thread worker in _workerThreads)
                if (worker != current && worker.IsAlive)
                    try { worker.Join(); } catch { }

            _serverSocket.Dispose();
            _workAvailable.Dispose();
            Alerts?.Dispose();
            Logger.Dispose();
        }
        catch (Exception ex)
        {
            OnException(ex);
        }
    }

    public override string ToString()
    {
        StringBuilder sb = new StringBuilder();
        sb.AppendLine("LoggingServer Status");
        sb.AppendLine($" Worker threads : {_workerThreadCount}");
        sb.AppendLine($" Active clients : {_clients.Count}");

        if (_disposed) { sb.AppendLine(" (disposed)"); return sb.ToString(); }

        foreach (IReader reader in _clients.Values)
        {
            sb.AppendLine($" {reader.GetType().Name} | {reader.Status} | {reader.Writer.FilePath}");
        }
        return sb.ToString();
    }
}

public interface IObjectWriter : IDisposable
{
    void Write(ReadOnlySpan<byte> src);
    object Lock { get; }
    void Flush();
    FileSystemPath FilePath { get; }
}

public abstract class ObjectWriter : IObjectWriter
{
    public object Lock { get; } = new object();
    protected readonly FileSystemPath _filePath;
    protected FileStream _fileStream = null!;
    private static readonly byte[] s_newLineBytes = Encoding.UTF8.GetBytes(Environment.NewLine);
    private const int s_realtimeBufferLength = 4096;
    private const int s_simulationBufferLength = 64 * 1024;   // measured: 210 ns a record, against 194 ns at 1 MB and 1,011 ns at 4 KB
    private static ReadOnlySpan<byte> OrderHeaderOpen => "\"OrderHeader\":{"u8;   // where a record's symbol goes: the first member of its OrderHeader

    private readonly ArrayBufferWriter<byte> _lineBuffer = new ArrayBufferWriter<byte>(1024);   // one record's UTF-8 JSON, reused; the writer's Lock serialises it
    private readonly Utf8JsonWriter _utf8JsonWriter;

    public FileSystemPath FilePath => _filePath;

    public ObjectWriter(FileSystemPath filePath)
    {
        _filePath = filePath;
        _utf8JsonWriter = new Utf8JsonWriter(_lineBuffer, new JsonWriterOptions { Encoder = Json.OptionsToLine.Encoder, Indented = false });
        SetFileStream(filePath);
    }

    protected virtual void SetFileStream(string filePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        // Why no write-through in a simulation: it costs about 19,000 ns a record and guards against a crash a backtest just reruns (see Spec.md "Logging's file writes")
        bool isSimulation = Clock.Mode == ClockMode.Simulation;
        _fileStream = new FileStream(filePath, FileMode.Append, FileAccess.Write, FileShare.Read,
            isSimulation ? s_simulationBufferLength : s_realtimeBufferLength, isSimulation ? FileOptions.None : FileOptions.WriteThrough);
    }

    /// Serialises a record to UTF-8 JSON in this writer's reused buffer, building no string. The span is valid until the next call.
    protected ReadOnlySpan<byte> SerializeToUtf8<T>(in T record)
    {
        _lineBuffer.ResetWrittenCount();
        _utf8JsonWriter.Reset(_lineBuffer);
        Json.Serialize(_utf8JsonWriter, record, Json.OptionsToLine);
        _utf8JsonWriter.Flush();
        return _lineBuffer.WrittenSpan;
    }

    /// Appends one line: this JSON with the symbol's member written in as the first member of its OrderHeader.
    /// Throws if the JSON has no OrderHeader, so a line is never written without its symbol.
    public void WriteLineWithSymbol(ReadOnlySpan<byte> json, ReadOnlySpan<byte> symbolJson, ReadOnlySpan<byte> serverNameJson = default)
    {
        int orderHeaderIndex = json.IndexOf(OrderHeaderOpen);
        if (orderHeaderIndex < 0)
            throw new InvalidOperationException($"ObjectWriter.WriteLineWithSymbol: {Encoding.UTF8.GetString(json)}, must contain an OrderHeader to carry its symbol; write this record type through Write(string) instead");
        int insertIndex = orderHeaderIndex + OrderHeaderOpen.Length;
        _fileStream.Write(json[..insertIndex]);
        _fileStream.Write(symbolJson);
        _fileStream.Write(serverNameJson);
        _fileStream.Write(json[insertIndex..]);
        _fileStream.Write(s_newLineBytes);
    }

    public abstract string SerializeToLine(ReadOnlySpan<byte> src);

    public virtual void Write(ReadOnlySpan<byte> src)
    {
        string text = SerializeToLine(src);
        if (string.IsNullOrEmpty(text))
            return;
        int textBytes = Encoding.UTF8.GetByteCount(text);
        Span<byte> buffer = stackalloc byte[textBytes + s_newLineBytes.Length];
        Encoding.UTF8.GetBytes(text, buffer);
        s_newLineBytes.AsSpan().CopyTo(buffer[textBytes..]);
        _fileStream.Write(buffer);
    }

    public virtual void Write(string line)
    {
        if (string.IsNullOrEmpty(line))
            return;
        int textBytes = Encoding.UTF8.GetByteCount(line);
        Span<byte> buffer = stackalloc byte[textBytes + s_newLineBytes.Length];
        Encoding.UTF8.GetBytes(line, buffer);
        s_newLineBytes.AsSpan().CopyTo(buffer[textBytes..]);
        _fileStream.Write(buffer);
    }

    public virtual void Flush() => _fileStream?.Flush(false);
    public virtual void Dispose()
    {
        lock (Lock)
        {
            _fileStream?.Dispose();
            _utf8JsonWriter.Dispose();
        }
    }
}
public class ObjectWriter<T> : ObjectWriter where T : unmanaged
{
    public ObjectWriter(FileSystemPath filePath) : base(filePath) { }
    public override string SerializeToLine(ReadOnlySpan<byte> src) => Json.SerializeToLine(MemoryMarshal.Read<T>(src));
}

public class AlertWriter : ObjectWriter
{
    private DateTime _lastDate;
    private readonly Telegram? _telegram;

    public AlertWriter(FileSystemPath filePath, Telegram? telegram = null) : base(filePath.GetPathWithoutExtension())
    {
        _telegram = telegram;
    }

    public override string SerializeToLine(ReadOnlySpan<byte> rsrc) => Alert.FromBytes(rsrc).ToString();

    protected override void SetFileStream(string directoryPath)
    {

    }

    protected void SetFileStreamLazy(string directoryPath)
    {
        _lastDate = DateTime.UtcNow.Date;
        string alertsFilePath = Context.GetAlertsFilePath(directoryPath, _lastDate);
        base.SetFileStream(alertsFilePath);
    }
    public override void Write(ReadOnlySpan<byte> src)
    {
        if (DateTime.UtcNow.Date != _lastDate)
        {
            _fileStream?.Flush();
            _fileStream?.Dispose();
            SetFileStreamLazy(FilePath);
        }

        string text = SerializeToLine(src);
        if (string.IsNullOrEmpty(text)) return;

        base.Write(text);
        _telegram?.Send($"{_fileStream!.Name}{Environment.NewLine}{text}");

    }
}

public class AuditWriter : ObjectWriter
{
    private DateTime _lastDate;
    private readonly Dictionary<string, ObjectWriter> _fillWriters = new Dictionary<string, ObjectWriter>();
    private readonly Dictionary<string, ObjectWriter> _positionWriters = new Dictionary<string, ObjectWriter>();
    private readonly Dictionary<string, ObjectWriter> _riskLimitWriters = new Dictionary<string, ObjectWriter>();

    private readonly Dictionary<int, string> _symbols = new Dictionary<int, string>();
    private readonly Dictionary<int, byte[]> _symbolJsons = new Dictionary<int, byte[]>();   // per instrument: "Symbol":"<symbol>", as UTF-8, built once when the symbol is learned
    private readonly byte[] _serverNameJson;   // "ServerName":"<server>", as UTF-8, written into each line of a client's position files so the server can tell at startup which positions are its own; empty for a writer with no server

    public AuditWriter(FileSystemPath filePath, string serverName = "") : base(filePath.GetPathWithoutExtension())
    {
        _serverNameJson = serverName == "" ? [] : Encoding.UTF8.GetBytes($"\"ServerName\":\"{JsonEncodedText.Encode(serverName)}\",");
    }

    protected void SetFileStreamLazy(string directoryPath)
    {
        _lastDate = DateTime.UtcNow.Date;
        string auditFilePath = Context.GetAuditFilePath(directoryPath, _lastDate);
        base.SetFileStream(auditFilePath);
    }
    protected override void SetFileStream(string directoryPath)
    {

    }

    public override void Write(ReadOnlySpan<byte> src)
    {
        if (DateTime.UtcNow.Date != _lastDate)
        {
            _fileStream?.Flush();
            _fileStream?.Dispose();
            SetFileStreamLazy(FilePath);
        }

        // The five order records are nearly all of an audit: they go out as UTF-8 with no string built. The rest stay strings.
        switch (src[0])
        {
            case (byte)OrderType.OrderState: WriteWithSymbol<OrderState>(src); break;
            case (byte)OrderType.OrderRejected: WriteWithSymbol<OrderRejected>(src); break;
            case (byte)OrderType.OrderTarget: WriteWithSymbol<OrderTarget>(src); break;
            case (byte)OrderType.Fill: WriteWithSymbol<Fill>(src, GetSymbolWriter<Fill>(_fillWriters, Context.GetFillsFilePath, GetSymbol(src))); break;
            case (byte)OrderType.Position: WriteWithSymbol<PositionHeader>(src, GetSymbolWriter<PositionHeader>(_positionWriters, Context.GetPositionFilePath, GetSymbol(src)), _serverNameJson); break;
            case (byte)OrderType.PositionOrderTarget: WriteWithSymbol<PositionOrderTarget>(src); break;
            default: base.Write(src); break;
        }
    }

    /// Writes an order record's line, symbol included, to its own per-symbol file when it has one and then to the audit file.
    private void WriteWithSymbol<T>(ReadOnlySpan<byte> src, ObjectWriter? symbolWriter = null, ReadOnlySpan<byte> serverNameJson = default) where T : unmanaged
    {
        ReadOnlySpan<byte> json = SerializeToUtf8(in MemoryMarshal.AsRef<T>(src));
        ReadOnlySpan<byte> symbolJson = GetSymbolJson(GetInstrumentId(src));
        symbolWriter?.WriteLineWithSymbol(json, symbolJson, serverNameJson);
        WriteLineWithSymbol(json, symbolJson);
    }

    /// The writer of this symbol's own file of T records, opened at the path newFilePath gives the first time the symbol is seen.
    private ObjectWriter GetSymbolWriter<T>(Dictionary<string, ObjectWriter> writersBySymbol, Func<FileSystemPath, string, FileSystemPath> newFilePath, string symbol) where T : unmanaged
    {
        if (!writersBySymbol.TryGetValue(symbol, out ObjectWriter? writer))
            writersBySymbol[symbol] = writer = new ObjectWriter<T>(newFilePath(_filePath, symbol));
        return writer;
    }

    /// The symbol's JSON member as UTF-8, cached once the symbol is known; an unknown instrument's is built each time, as its name may still arrive.
    private byte[] GetSymbolJson(int instrumentId)
    {
        if (_symbolJsons.TryGetValue(instrumentId, out byte[]? symbolJson))
            return symbolJson;
        symbolJson = Encoding.UTF8.GetBytes($"\"Symbol\":\"{GetSymbol(instrumentId)}\",");
        if (_symbols.ContainsKey(instrumentId))
            _symbolJsons[instrumentId] = symbolJson;
        return symbolJson;
    }

    public override string SerializeToLine(ReadOnlySpan<byte> rsrc)
    {
        byte type = rsrc[0];

        switch (type)
        {
            case (byte)AllocateType.Client:
                {
                    ref readonly AllocateClient allocateClient = ref MemoryMarshal.AsRef<AllocateClient>(rsrc);
                    return Json.SerializeToLine(allocateClient);
                }
            case (byte)AllocateType.Instrument:
                {
                    ref readonly AllocateInstrument allocateInstrument = ref MemoryMarshal.AsRef<AllocateInstrument>(rsrc);
                    string symbol = allocateInstrument.Symbol.ToString();
                    if (!string.IsNullOrEmpty(symbol))
                    {
                        _symbols.TryAdd(allocateInstrument.InstrumentId, symbol);
                    }
                    return Json.SerializeToLine(allocateInstrument);
                }
            case (byte)AllocateType.Position:
                {
                    ref readonly AllocatePosition allocatePosition = ref MemoryMarshal.AsRef<AllocatePosition>(rsrc);
                    string symbol = GetSymbol(allocatePosition.InstrumentId);
                    string json = Json.SerializeToLine(allocatePosition);
                    return json.Insert(1, $"\"Symbol\":\"{symbol}\",");
                }
            case (byte)ControlType.AlgoStatus:
                {
                    ref readonly ControlAlgoStatus controlAlgoStatus = ref MemoryMarshal.AsRef<ControlAlgoStatus>(rsrc);
                    string symbol = GetSymbol(controlAlgoStatus.InstrumentId);
                    string json = Json.SerializeToLine(controlAlgoStatus);
                    return json.Insert(1, $"\"Symbol\":\"{symbol}\",");
                }
            case (byte)ControlType.RiskLimit:
                {
                    ref readonly ControlRiskLimit controlRiskLimit = ref MemoryMarshal.AsRef<ControlRiskLimit>(rsrc);
                    string symbol = GetSymbol(controlRiskLimit.InstrumentId);
                    string json = Json.SerializeToLine(controlRiskLimit);
                    return json.Insert(1, $"\"Symbol\":\"{symbol}\",");
                }
            case (byte)ControlType.RiskLimitRequest:
                {
                    ref readonly RiskLimitRequest riskLimitRequest = ref MemoryMarshal.AsRef<RiskLimitRequest>(rsrc);
                    string symbol = GetSymbol(riskLimitRequest.RiskLimit.InstrumentId);
                    string json = Json.SerializeToLine(riskLimitRequest);
                    return json.Insert(1, $"\"Symbol\":\"{symbol}\",");
                }
            case (byte)ControlType.TransferPosition:
                {
                    ref readonly ControlTransferPosition controlTransferPosition = ref MemoryMarshal.AsRef<ControlTransferPosition>(rsrc);
                    string symbol = GetSymbol(controlTransferPosition.InstrumentId);
                    string json = Json.SerializeToLine(controlTransferPosition);
                    return json.Insert(1, $"\"Symbol\":\"{symbol}\",");
                }
            case (byte)OrderType.RiskLimit:
                {
                    ref readonly RiskLimit riskLimit = ref MemoryMarshal.AsRef<RiskLimit>(rsrc);
                    // Resolve by InstrumentId, not the span overload: that one reads an OrderHead
                    // (Header + OrderHeader) off the front, and RiskLimit has no OrderHeader — it
                    // would decode InstrumentId out of MaxOrderQuantity and friends.
                    string symbol = GetSymbol(riskLimit.InstrumentId);
                    // The server posts the row here instead of writing the .risklimit file itself; the
                    // server reads this file back at allocation, so the path must match Context's.
                    ObjectWriter writer = GetSymbolWriter<RiskLimit>(_riskLimitWriters, Context.GetRiskLimitsFilePath, symbol);
                    string line = Json.SerializeToLine(riskLimit);
                    line = line.Insert(1, $"\"Symbol\":\"{symbol}\",");
                    writer.Write(line);
                    return line;
                }
            case (byte)OrderType.MessageEfficiency:
                {
                    ref readonly MessageEfficiency messageEfficiency = ref MemoryMarshal.AsRef<MessageEfficiency>(rsrc);
                    // The server posts the row at a session's close and at shutdown; it reads the last line back at allocation, so the path must match Context's
                    string line = Json.SerializeToLine(messageEfficiency);
                    File.AppendAllLines(Context.GetMessageEfficiencyFilePath(_filePath, messageEfficiency.ProductGroupRoot.ToString()), [line]);
                    return line;
                }
            // OrderState, OrderRejected, OrderTarget, Fill and Position never reach here: Write sends them out as UTF-8
            default:
                return "";
        }
    }

    struct OrderHead
    {
        public Header<OrderType> Header;
        public OrderHeader OrderHeader;
    }

    protected int GetInstrumentId(ReadOnlySpan<byte> rsrc)
    {
        ref readonly OrderHead orderHead = ref MemoryMarshal.AsRef<OrderHead>(rsrc);
        return orderHead.OrderHeader.OrderId.InstrumentId;
    }

    protected string GetSymbol(int instrumentId)
    {
        if (_symbols.TryGetValue(instrumentId, out string? symbol))
            return symbol;
        else
            return $"UnknownSymbol_{instrumentId}";
    }

    protected string GetSymbol(ReadOnlySpan<byte> rsrc)
    {
        int instrumentId = GetInstrumentId(rsrc);
        return GetSymbol(instrumentId);

    }

    public override void Flush()
    {
        base.Flush();
        foreach (ObjectWriter writer in _fillWriters.Values) writer.Flush();
        foreach (ObjectWriter writer in _positionWriters.Values) writer.Flush();
        foreach (ObjectWriter writer in _riskLimitWriters.Values) writer.Flush();
    }

    public override void Dispose()
    {
        base.Dispose();
        foreach (ObjectWriter writer in _fillWriters.Values) writer.Dispose();
        foreach (ObjectWriter writer in _positionWriters.Values) writer.Dispose();
        foreach (ObjectWriter writer in _riskLimitWriters.Values) writer.Dispose();
    }
}

public sealed class SocketHeaderWriter : IObjectWriter
{
    public object Lock { get; } = new object();
    public FileSystemPath FilePath { get; }

    public Action<SocketHeader>? ChildSubscribed;
    public Action<SocketHeader>? ChildUnsubscribed;
    private ConcurrentDictionary<string, SocketHeader> _headerNames = new();

    public SocketHeaderWriter(FileSystemPath filePath)
    {
        FilePath = filePath;
    }

    public void UnsubscribeChildren()
    {
        List<string> names = _headerNames.Keys.ToList();
        foreach (string name in names)
        {
            if (_headerNames.TryRemove(name, out SocketHeader socketHeader))
            {
                ChildUnsubscribed?.Invoke(socketHeader);
            }
        }
    }

    public void Write(ReadOnlySpan<byte> src)
    {
        SocketHeader socketHeader = MemoryMarshal.Read<SocketHeader>(src);

        if (socketHeader.ClientToServerChannelCount == 0 && socketHeader.ServerToClientChannelCount == 0 && _headerNames.TryRemove(socketHeader.Name.ToString(), out _))
        {
            ChildUnsubscribed?.Invoke(socketHeader);
        }
        if ((socketHeader.ClientToServerChannelCount > 0 || socketHeader.ServerToClientChannelCount > 0) && _headerNames.TryAdd(socketHeader.Name.ToString(), socketHeader))
        {
            ChildSubscribed?.Invoke(socketHeader);
        }
    }

    public void Flush() { }

    public void Dispose() { }
}
//END_FILE HFT/Logging/LoggingServer.cs