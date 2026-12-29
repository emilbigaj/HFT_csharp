using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Tools;
using Execution;
using Data;

namespace Provider;


[RegisterJson]
public enum AllocateType : byte
{
    Client = 100,
    Instrument = 101,
    Position = 102,
}


[RegisterJson]
public enum ControlType : byte
{
    AlgoStatus = 200,
    RiskLimit = 201,
    TransferPosition = 202,
    RiskLimitRequest = 203,
    PositionRows = 204,   // never on a socket: the server's admin thread to a CoreGroup's (ControlPositionRows)
    SessionClosed = 205,  // never on a socket: the server's market-data thread to a CoreGroup's (ControlSessionClosed)
    FillRefused = 206,    // never on a socket: whichever thread refused a fill to its position's CoreGroup's (ControlFillRefused)
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
public struct AllocateClient()
{
    public readonly Header<AllocateType> Header = new(AllocateType.Client);
    public int ClientId;
    public String256 ClientName;
    public override string ToString()
    {
        return Json.Serialize(this);
    }
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
public struct AllocateInstrument()
{
    public readonly Header<AllocateType> Header = new(AllocateType.Instrument);
    public int ClientId = -1;
    public int InstrumentHeaderId = -1;
    public int InstrumentId = -1;
    public int ExchangeInstrumentId = -1;
    public String64 Symbol;
    /// The reply to this request when the server refuses it: InstrumentId -1, on which the client throws.
    public readonly AllocateInstrument NewRefused() => this with { InstrumentId = -1 };
    public override string ToString()
    {
        return Json.Serialize(this);
    }
}

/// A client's request to trade a position in an instrument it already reads, and the server's reply with the position's ids: an algo
/// asks for its own strategy's, which the server makes the first time; a GUI for its principal's, or for any strategy's whose order
/// it cancels. Either way the server then reads the client's orders on the instrument's CoreGroup. Sent on the admin channel and
/// echoed back. The reply also tells Logging which symbol and strategy the position ids stand for, and the server keeps one line of
/// it per position in the week's file (see Spec.md "Two pools of positions"). A remote desk's GUI sends it to the Local Mirror with
/// the header id alone, as it sends AllocateInstrument.
[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
public struct AllocatePosition()
{
    public readonly Header<AllocateType> Header = new(AllocateType.Position);
    public int ClientId = -1;             // who asks
    public int StrategyId = -1;           // whose position: that strategy's client id, or 0 for the server's own
    public int InstrumentHeaderId = -1;
    public int InstrumentId = -1;
    public int OrderRowCount = OrderIdAllocator.DefaultOrdersPerPosition;   // the working orders it may have at once, 1 to 64, 0 for none yet; the reply says how many it has
    public int OrderRowStart = -1;        // the server's from here on
    public int StrategyPositionId = -1;   // -1 for the server's own position
    public int ServerPositionId = -1;
    public int ExchangeInstrumentId = -1;
    public String64 Symbol;
    public String256 StrategyName;        // the strategy's name, its directory's last part; the server's for its own positions
    /// The reply to this request when the server refuses it: InstrumentId -1, on which the client throws.
    public readonly AllocatePosition NewRefused() => this with { InstrumentId = -1 };
    /// A template order id of this position: no sender yet.
    public readonly OrderId NewOrderId() => new() { PositionId = StrategyPositionId < 0 ? ServerPositionId : StrategyPositionId, IsServerPosition = StrategyPositionId < 0 };
    public override string ToString()
    {
        return Json.Serialize(this);
    }
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
public struct ControlAlgoStatus()
{
    public readonly Header<ControlType> Header = new(ControlType.AlgoStatus);
    public OrderId OrderId;   // a template: the GUI that sent it and the position whose switch it turns; the server's position is the master switch
    public AlgoStatus AlgoStatus = AlgoStatus.Stopped;
    public override string ToString()
    {
        return Json.Serialize(this);
    }
}

// The server's admin thread -> the position's CoreGroup thread, through its injection socket: finish the row of a position just handed out
// (see Spec.md "A position has one writer").
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct ControlPositionRows()
{
    public readonly Header<ControlType> Header = new(ControlType.PositionRows);
    public OrderId OrderId;            // a template: the position
    public int OrderRowStart = -1;     // its block of algo order rows
    public int OrderRowCount = 0;
}

// The server's market-data thread -> the instrument's CoreGroup thread, through its injection socket: the exchange closed it (see Spec.md "Generic ticks").
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct ControlSessionClosed()
{
    public readonly Header<ControlType> Header = new(ControlType.SessionClosed);
    public int InstrumentId = -1;
    public Timestamp ExchangeTimestamp;   // of the close: it says which message-efficiency day ended
}

// The thread that refused a fill -> the CoreGroup thread of the position it names, through its injection socket: stop the algo there (see Spec.md "A fill after its order ended").
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct ControlFillRefused()
{
    public readonly Header<ControlType> Header = new(ControlType.FillRefused);
    public OrderId OrderId;   // the refused fill's
}

// Client -> server request: config fields only. The server owns every limit row, its own positions' (the firm's limits) and each strategy's, and a client never sends one (see Spec.md).
[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
public struct ControlRiskLimit()
{
    public readonly Header<ControlType> Header = new(ControlType.RiskLimit);
    public OrderId OrderId;   // a template: the GUI that sent it and the position whose limit it edits; a server position's is the firm's
    public int MaxOrderQuantity = 0;
    public int MaxPositionQuantity = 0;
    public int MaxFillsPerSession = 0;

    /// A limit row's limits for this position, from this sender.
    public static ControlRiskLimit FromRiskLimit(in RiskLimit riskLimit, OrderId orderId) => new()
    {
        OrderId = orderId,
        MaxOrderQuantity = riskLimit.MaxOrderQuantity,
        MaxPositionQuantity = riskLimit.MaxPositionQuantity,
        MaxFillsPerSession = riskLimit.MaxFillsPerSession,
    };

    /// These limits as an unstamped limit row for the position's instrument.
    public readonly RiskLimit NewRiskLimit(int instrumentId) => new(instrumentId)
    {
        MaxOrderQuantity = MaxOrderQuantity,
        MaxPositionQuantity = MaxPositionQuantity,
        MaxFillsPerSession = MaxFillsPerSession,
    };

    /// The same limits on the same row as a request, left waiting for an answer instead of applied.
    public readonly RiskLimitRequest NewRiskLimitRequest(int instrumentId) => new()
    {
        OrderId = OrderId,
        State = RiskLimitRequestState.Requested,
        RiskLimit = NewRiskLimit(instrumentId),
    };

    public override string ToString()
    {
        return Json.Serialize(this);
    }
}

// Where a risk-limit request stands: asked for, then answered once (see Spec.md "Risk limit requests").
[RegisterJson]
public enum RiskLimitRequestState : byte
{
    None = 0,        // an empty row: nothing waiting
    Requested = 1,
    Approved = 2,
    Denied = 3,
}

// GUI -> server: asks for new limits on a server position, the firm's (Requested), or answers the waiting ask with a copy of it (Approved,
// Denied). The server keeps one waiting ask per server position, a new ask replacing it, and applies an answer only to the ask it copies (see Spec.md).
[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
public struct RiskLimitRequest()
{
    public readonly Header<ControlType> Header = new(ControlType.RiskLimitRequest);
    public OrderId OrderId;       // a template: the GUI that sent it and the server position whose limit it asks for
    public RiskLimitRequestState State = RiskLimitRequestState.None;
    public RiskLimit RiskLimit = new(-1);   // the limits asked for: 0s and Timestamp MinValue until the server stamps it on arrival; an answer echoes that stamp

    /// This GUI's answer to the request: a copy of it in the given state.
    public readonly RiskLimitRequest NewAnswer(RiskLimitRequestState state, OrderId orderId) => this with { State = state, OrderId = orderId };

    public override string ToString()
    {
        return Json.Serialize(this);
    }
}

// Server workspace -> server request: moves Quantity of the from book's position into the to book at Price, as two Transfer fills;
// the firm's row does not move, so a transfer from or to the ServerStrategy, whose book is what the firm holds beyond its strategies,
// is one fill, in the other book (see Spec.md "Position transfer").
[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
public struct ControlTransferPosition()
{
    public readonly Header<ControlType> Header = new(ControlType.TransferPosition);
    public OrderId FromOrderId;        // templates, one per book: the requesting GUI's client id and the book's position, the server's for the
    public OrderId ToOrderId;          // ServerStrategy. Each Transfer fill carries its book's; IsManual, so it never counts as an algo's
    public int Quantity = 0;           // the part of the from book's position that moves, signed as that position
    public double Price = double.NaN;

    /// The Transfer fill that books quantity to this position at the transfer's price; both fills of a transfer share its FillId.
    public readonly Fill NewTransferFill(OrderId orderId, int quantity, Timestamp timestamp) => new()
    {
        OrderHeader = new()
        {
            OrderId = orderId,
            ExchangeTimestamp = timestamp,
            NicTimestamp = timestamp,
        },
        FillId = (ulong)timestamp.NanosSinceEpoch,
        Price = Price,
        Quantity = quantity,
        FillType = FillType.Transfer,
    };

    public override string ToString()
    {
        return Json.Serialize(this);
    }
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
public struct CoreGroup()
{
    public String16 CoreGroupName;
    public int CoreGroupId = -1;
    public int ServerCoreId = -1;
    public int MarketDataCoreId = -1;
    public int StrategyCoreId = -1;
    public int ReservedCoreId = -1; // could be a second server, strategy or market data core - depends on circumstances.
    public override string ToString()
    {
        return Json.Serialize(this);
    }
}


// The live calendar's process, posted by CalendarPublisher in the letterbox <server>/CalendarHeader; a server that requires a
// calendar refuses to start unless it names a live process (see Spec.md "Production calendar processes"). WIRE: 4 bytes, mirrored by the C++ server.
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct CalendarHeader()
{
    public int CalendarProcessId = 0;   // @0: CalendarPublisher's process id; 0 none
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
public struct ServerHeader()
{
    public String256 ServerName;                                // @0

    // Each table's capacity, fixed while the server runs, and how many rows are in use: ids are handed out in order, so 0 to count - 1
    public int InstrumentsCapacity = 16_384;                    // @256: the instruments it knows (InstrumentHeaders)
    public int InstrumentsCount = 0;                            // @260
    public int InstrumentIdsCapacity = s_defaultInstrumentIdsCapacity;   // @264: the instruments in use: a client reads their data
    public int InstrumentIdsCount = 0;                          // @268
    public int StrategyPositionsCapacity = 8_192;               // @272: over all strategies
    public int StrategyPositionsCount = 0;                      // @276
    public int ServerPositionsCapacity = 8_192;                 // @280: the server's own positions, one per instrument some strategy or server workspace trades
    public int ServerPositionsCount = 0;                        // @284
    public int AlgoOrderRowsCapacity = 65_536;                  // @288: the strategy positions' order blocks, 8 to 64 rows each
    public int AlgoOrderRowsCount = 0;                          // @292
    public int ProductGroupsCapacity = 1_024;                   // @296: message-efficiency rows

    public Bitset64 ClientIds = new Bitset64();                 // @300
    public Bitset64 CoreGroupIds = new Bitset64();              // @308

    // Client sockets outlive their client process: a dropped client goes Detached instead of being
    // disposed, so the server keeps writing into its ring and the audit tap keeps reading.
    // MarshalAs(U1) pins it to 1 byte: the managed layout Unsafe.SizeOf/MemoryMarshal use already
    // treats bool as 1, but interop marshalling would otherwise default it to a 4-byte BOOL.
    [MarshalAs(UnmanagedType.U1)]
    public bool Persistance = true;                             // @316

    // The publishing server's process id, stamped by ServerContext.Connect; a new value means the server restarted.
    public int ServerProcessId;                                 // @317

    public const int s_defaultInstrumentIdsCapacity = 16_384;

    static ServerHeader()
    {
        // The C++ server publishes this struct into shared memory. A silent size drift here means
        // every field after the drift is read from the wrong offset.
        int size = Unsafe.SizeOf<ServerHeader>();
        if (size != 321)
            throw new InvalidOperationException($"ServerHeader must be 321 bytes to match Provider/Allocate.hpp, was {size}.");
    }

    public override string ToString()
    {
        return Json.Serialize(this);
    }

}