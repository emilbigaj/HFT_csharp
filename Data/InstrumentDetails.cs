using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Tools;

// ======================= Supporting enums/types =======================

namespace Data;

// How a venue allocates fills among resting orders at the same price: CME's tag 1142 (GLBX.MDP3 definition field match_algorithm),
// every value on CME's "Supported Matching Algorithms" page; anything else the venue reports maps to Unknown. Written to catalog
// files by name; new values go at the end.
[RegisterJson]
public enum MatchType : byte
{
    Unknown,
    Fifo,                   // 'F' — pure time priority; every liquid product (ES, NQ, CL, ZN)
    Configurable,           // 'K' — grains and softs (ZC, ZS, ZM, ZL, LBR, dairy)
    FifoLmm,                // 'T' — FIFO after a lead-market-maker allocation
    Allocation,             // 'A' — SOFR and rates (SR3, ESR, TBF3)
    ThresholdProRataLmm,    // 'Q' — AW, AWT, DRT, GDT, GIT
    ThresholdProRata,       // 'O' — options on grains and rates (OZC, POO); 60,204 instruments on 2026-11-24
    FifoTopLmm,             // 'S' — FIFO with top order and LMM (ECCPI options)
    ProRata,                // 'C' — pro-rata (6S calendar spreads)
    InstitutionalPrioritization,   // 'V' — Institutional Prioritization Match Algorithm; none in use on 2026-11-24
}

// "ValueType" discriminator makes Schedule entries round-trip as their leaf types under AOT source-gen.
[RegisterJson]
[JsonPolymorphic(TypeDiscriminatorPropertyName = "ValueType")]
[JsonDerivedType(typeof(InstrumentDetailDouble), "double")]
[JsonDerivedType(typeof(InstrumentDetailString), "string")]
[JsonDerivedType(typeof(InstrumentDetailMatchType), "MatchType")]
[JsonDerivedType(typeof(InstrumentDetailBool), "bool")]
[JsonDerivedType(typeof(InstrumentDetailTickBands), "TickBands")]

public abstract class InstrumentDetail
{
    public Timestamp Timestamp { get; init; }
    public string Field { get; set; } = string.Empty;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsDerived { get; init; }   // true when a rule derived this entry rather than the exchange stating it; a field's entries can be mixed
    [JsonIgnore]
    public object Value { get; set; } = null!;   // boxed view; the typed leaf property is the JSON one

    public override string ToString()
    {
        return Json.Serialize(this);
    }
}

// Deliberately unregistered: open generics can't be source-gen registered; only the closed leaves are.
public abstract class InstrumentDetail<T> : InstrumentDetail
{
    public new T Value { get => (T)base.Value!; set => base.Value = value!; }
}

[RegisterJson]
public sealed class InstrumentDetailDouble : InstrumentDetail<double>
{
}

[RegisterJson]
public sealed class InstrumentDetailString : InstrumentDetail<string>
{
}

[RegisterJson]
public sealed class InstrumentDetailMatchType : InstrumentDetail<MatchType>
{
}

[RegisterJson]
public sealed class InstrumentDetailBool : InstrumentDetail<bool>
{
}

// A variable tick rule's bands from this moment on, in grid ticks (see TickBands)
[RegisterJson]
public sealed class InstrumentDetailTickBands : InstrumentDetail<TickBand[]>
{
}

[RegisterJson]
public class InstrumentDetailsSearch
{
    public InstrumentType? InstrumentType { get; set; }
    public string? Exchange { get; set; }
    public string? Root { get; set; }
    public string? Ticker { get; set; }
    public FileSystemPath DirectoryPath { get; set; } = @"Z:\InstrumentDetails";


    public static ArrayList<InstrumentDetails> Search(InstrumentDetailsSearch search)
    {
        if (search is null)
            throw new ArgumentNullException(nameof(search));

        Console.WriteLine($"InstrumentDetailsSearch::Search({Json.SerializeToLine(search)})");

        ArrayList<InstrumentDetails> results = new ArrayList<InstrumentDetails>(16);

        if (string.IsNullOrWhiteSpace(search.DirectoryPath) || !Directory.Exists(search.DirectoryPath))
            return results;

        string[] files = Directory.GetFiles(search.DirectoryPath, "*.json");

        // Bound concurrency: IO-bound, so > CPU count helps, but cap to avoid storage saturation
        ParallelOptions parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Min(16, LowLatency.HouseKeepingCores.Length)
        };

        object gate = new object();

        // Thread-local aggregation → no shared writes inside the hot loop
        Parallel.ForEach<string, ArrayList<InstrumentDetails>>(files, parallelOptions, () => new ArrayList<InstrumentDetails>(64), (string filePath, ParallelLoopState loopState, ArrayList<InstrumentDetails> local) =>
        {
            InstrumentDetails instrumentDetails;
            try
            {
                instrumentDetails = InstrumentDetails.FromFile(filePath);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"InstrumentDetailsSearch.Search() Failed to parse: {filePath}");
                Console.WriteLine(ex.ToString());
                throw; // preserve existing behavior: fail hard on a bad file
            }

            // --- Apply filters (only when specified) ---
            if (search.InstrumentType.HasValue &&
                instrumentDetails.Definition.InstrumentType != search.InstrumentType.Value)
                return local;

            if (!string.IsNullOrWhiteSpace(search.Exchange) &&
                !instrumentDetails.Definition.Exchange.ToString().Equals(search.Exchange, StringComparison.OrdinalIgnoreCase))
                return local;

            if (!string.IsNullOrWhiteSpace(search.Ticker) &&
                !instrumentDetails.Symbology.Ticker.Equals(search.Ticker, StringComparison.OrdinalIgnoreCase))
                return local;

            if (!string.IsNullOrWhiteSpace(search.Root) &&
                !instrumentDetails.Definition.Root.ToString().Equals(search.Root, StringComparison.OrdinalIgnoreCase))
                return local;

            local.Add(instrumentDetails);
            return local;
        },
        (ArrayList<InstrumentDetails> local) =>
        {
            if (local.Count == 0) return;
            lock (gate)
            {
                foreach(InstrumentDetails details in local)
                    results.Add(details);
            }
        });

        results.Sort((InstrumentDetails a, InstrumentDetails b) => string.CompareOrdinal(a.FilePath, b.FilePath));
        return results;
    }

}

// calendar spread looks like , 1, -1
// butterfly looks like , 1, -2, 1
// strip might look like , 1, -1, -1
[RegisterJson]
public sealed class Leg
{
    public int Weight { get; set; }
    public string Symbol { get; set; } = string.Empty;
    public string ExchangeInstrumentId { get; set; } = string.Empty;

}


// ======================= The InstrumentDetails model =======================
/// One instrument's catalog record, <catalog>/<exchange> <root>/<symbol>.json: the facts its header is built from, held as the
/// header's own definition structs so each fact is written once, and what only the catalog needs (dates nobody trades on,
/// descriptions, the schedule). Only the type's own section is present. Cold path: read at startup and by tools.
[RegisterJson]
public sealed class InstrumentDetails
{
    [JsonPropertyOrder(-3)]   // Why the orders: the name, then the header's facts, lead the file, as a reader looks for them
    public string Symbol => Symbology.Symbol;   // written for a reader of the file; ignored on read

    // --------- The header's facts ---------
    [JsonPropertyOrder(-2)] public InstrumentDefinition Definition;   // every type's
    [JsonPropertyOrder(-2)] public double TickSize { get; set; }       // the price grid at listing; Schedule holds every later change
    [JsonPropertyOrder(-1)] public FutureDefinition? Future;          // a future's own; null for every other type
    [JsonPropertyOrder(-1)] public OptionDefinition? Option;
    [JsonPropertyOrder(-1)] public StockDefinition? Stock;
    [JsonPropertyOrder(-1)] public PerpetualDefinition? Perpetual;

    public List<Leg> Legs { get; set; } = new List<Leg>();   // a spread's, by name
    public string? UnderlyingSymbol { get; set; }            // an option's underlying, by name

    // --------- The catalog's own ---------
    public string Description { get; set; } = string.Empty;
    public string DatabentoSymbol { get; set; } = string.Empty;   // the venue's raw symbol: ESM1, ESU8-ESZ8
    public string? Units { get; set; }                             // CME's unit of measure: IPNT, BBL, BU
    public MatchType MatchType { get; set; } = MatchType.Unknown;  // fill allocation at a price level; not FIFO for ~3,100 CME contracts
    public Session[] Sessions { get; set; } = Array.Empty<Session>();

    // A future's dates nobody trades on; null when the exchange has none (see Spec.md "Future dates")
    public Timestamp? FirstTradeTimestamp { get; set; }
    public Timestamp? FirstNoticeTimestamp { get; set; }
    public Timestamp? FirstDeliveryTimestamp { get; set; }
    public Timestamp? LastDeliveryTimestamp { get; set; }
    public Timestamp? FinalSettlementTimestamp { get; set; }

    // Each change to a header field over the contract's life, applied by whoever runs the clock; the header holds the value now
    public List<InstrumentDetail> Schedule { get; set; } = new List<InstrumentDetail>();

    // Exactly the fields a schedule entry may change. Front-month flips are derived from the tick data where daily volume crosses (see Spec.md "Front month")
    public static readonly HashSet<string> Replayed = new HashSet<string> { nameof(TickSize), nameof(MatchType), nameof(FutureHeader.IsFrontMonth), nameof(InstrumentHeader256.TickBands) };

    // The plain fields whose values a rule derived rather than the exchange stated (FirstPositionTimestamp); null when none. A schedule entry says so itself
    public HashSet<string>? DerivedFields { get; set; }

    // Finds another record by name: a spread's legs and an option's underlying. The catalog's loader sets it.
    public static Func<string, InstrumentDetails>? GetInstrumentDetails { get; set; }

    // ======================= JSON helpers =======================

    public static InstrumentDetails FromFile(string filePath)
    {
        string json = File.ReadAllText(filePath, Encoding.UTF8);
        InstrumentDetails details = Json.Deserialize<InstrumentDetails>(json);
        details.FilePath = filePath;
        return details;
    }

    // the file this instance was loaded from; spreads can not build Symbol before their legs resolve
    [JsonIgnore]
    public FileSystemPath FilePath { get; private set; } = string.Empty;

    [JsonIgnore]
    public string FileName => Symbol + ".json";

    public string GetFilePath(string directoryPath) => Path.Combine(directoryPath, FileName);

    public void ToDirectory(string directoryPath)
    {
        Directory.CreateDirectory(directoryPath);
        string json = Json.Serialize(this);
        File.WriteAllText(GetFilePath(directoryPath), json, Encoding.UTF8);
    }

    private Symbology? _symbology;
    [JsonIgnore]
    public Symbology Symbology => _symbology ??= NewSymbology();

    // A future leg's contract month, empty for any other leg: the key a spread's legs sort by
    private ContractPeriod LegSortContract => Future?.Contract ?? default;

    /// Legs resolved by name, in the name's order: by contract month, then by name, as the exchange lists them; file order is not trusted.
    public List<(Leg Leg, InstrumentDetails Details)> GetLegDetails()
    {
        List<(Leg Leg, InstrumentDetails Details)> legDetailsList = new List<(Leg, InstrumentDetails)>(Legs.Count);
        foreach (Leg leg in Legs)
            legDetailsList.Add((leg, GetInstrumentDetails!(leg.Symbol)));
        legDetailsList.Sort((left, right) =>
        {
            int contractComparison = left.Details.LegSortContract.CompareTo(right.Details.LegSortContract);
            return contractComparison != 0 ? contractComparison : string.CompareOrdinal(left.Leg.Symbol, right.Leg.Symbol);
        });
        return legDetailsList;
    }

    /// The name its definition gives it; a spread's is its legs' names, so they must resolve. Throws on a missing section.
    private Symbology NewSymbology()
    {
        switch (Definition.InstrumentType)
        {
            case InstrumentType.Future: return GetSection(Future).NewSymbology(in Definition);
            case InstrumentType.Option: return GetSection(Option).NewSymbology(in Definition);
            case InstrumentType.Stock: return GetSection(Stock).NewSymbology(in Definition);
            case InstrumentType.Forex: return Definition.NewForexSymbology();
            case InstrumentType.Perpetual: return GetSection(Perpetual).NewSymbology(in Definition);
            case InstrumentType.Index: return Definition.NewIndexSymbology();
            case InstrumentType.Spread:
            {
                List<(Leg Leg, InstrumentDetails Details)> legDetailsList = GetLegDetails();
                List<Symbology> symbologies = new List<Symbology>(legDetailsList.Count);
                List<int> weights = new List<int>(legDetailsList.Count);
                foreach ((Leg leg, InstrumentDetails details) in legDetailsList)
                {
                    symbologies.Add(details.Symbology);
                    weights.Add(leg.Weight);
                }
                return new SpreadSymbology(Definition.Exchange.ToString(), Definition.Root.ToString(), symbologies, weights);
            }
            default:
                throw new NotSupportedException($"InstrumentDetails.NewSymbology: type {Definition.InstrumentType} in {FilePath}, must be a Future, Option, Stock, Forex, Perpetual, Index or Spread");
        }
    }

    // The type's own section; throws when the file lacks it
    private TDefinition GetSection<TDefinition>(TDefinition? section) where TDefinition : struct =>
        section ?? throw new InvalidDataException($"InstrumentDetails.GetSection: {FilePath} is a {Definition.InstrumentType} with no {typeof(TDefinition).Name}; rebuild it from the raw download");

    /// The header row this record publishes: its definitions copied whole, the grid at listing, the rest of the run-time
    /// fields unstamped, and a spread's legs and an option's underlying resolved to rows by name. Throws on a missing section.
    public InstrumentHeader256 NewInstrumentHeader256(int instrumentHeaderId, byte coreGroupId, Func<string, int> getInstrumentHeaderId)
    {
        // Step 1: what every type has
        InstrumentHeader256 header256 = default;
        header256.AsInstrumentHeader() = new InstrumentHeader()
        {
            Definition = Definition,
            InstrumentHeaderId = instrumentHeaderId,
            InstrumentId = -1,
            CoreGroupId = coreGroupId,
        };
        header256.AsInstrumentHeader().SetTickSize(TickSize);

        // Step 2: the type's own section
        switch (Definition.InstrumentType)
        {
            case InstrumentType.Future:
                header256.AsFuture().Future = GetSection(Future);
                break;
            case InstrumentType.Option:
                header256.AsOption().Option = GetSection(Option);
                header256.AsOption().UnderlyingInstrumentHeaderId = UnderlyingSymbol == null ? -1 : getInstrumentHeaderId(UnderlyingSymbol);
                break;
            case InstrumentType.Stock:
                header256.AsStock().Stock = GetSection(Stock);
                break;
            case InstrumentType.Perpetual:
                header256.AsPerpetual().Perpetual = GetSection(Perpetual);
                break;
            case InstrumentType.Spread:
                SetLegs(ref header256.AsLegged(), getInstrumentHeaderId);
                break;
            case InstrumentType.Forex:
            case InstrumentType.Index:
                break;
            default:
                throw new NotSupportedException($"InstrumentDetails.NewInstrumentHeader256: type {Definition.InstrumentType} in {FilePath}, has no header");
        }
        return header256;
    }

    // A spread's legs, in the name's order; it pays in what its first leg pays in, so its own file need not say
    private void SetLegs(ref LeggedHeader leggedHeader, Func<string, int> getInstrumentHeaderId)
    {
        // Step 1: the legs, which must fit the header
        List<(Leg Leg, InstrumentDetails Details)> legDetailsList = GetLegDetails();
        if (legDetailsList.Count > 6)
            throw new NotSupportedException($"InstrumentDetails.SetLegs: {Symbol} has {legDetailsList.Count} legs, must be 6 or fewer; LeggedHeader holds six");

        // Step 2: the currency
        leggedHeader.InstrumentHeader.Definition.Currency = legDetailsList[0].Details.Definition.Currency;

        // Step 3: each leg's row
        leggedHeader.LegCount = legDetailsList.Count;
        for (int legIndex = 0; legIndex < legDetailsList.Count; legIndex++)
            leggedHeader.Legs[legIndex] = new LegHeader() { InstrumentHeaderId = getInstrumentHeaderId(legDetailsList[legIndex].Leg.Symbol), Weight = legDetailsList[legIndex].Leg.Weight };
    }

    /// Applies one schedule entry to a header row: the value it holds from that moment. Throws on a field no header holds.
    public static void ApplyScheduled(InstrumentDetail instrumentDetail, ref InstrumentHeader256 header256)
    {
        switch (instrumentDetail)
        {
            case InstrumentDetail<double> tickSize when instrumentDetail.Field == nameof(InstrumentHeader.TickSize):
                // Why refused: a variable-tick instrument's grid is its rule's finest step and its bands are counted in it (see Spec.md)
                if (!header256.TickBands.IsEmpty)
                    throw new InvalidDataException($"InstrumentDetails.ApplyScheduled: a TickSize change at {instrumentDetail.Timestamp} on an instrument with tick bands, must not happen; schedule new TickBands instead");
                header256.AsInstrumentHeader().SetTickSize(tickSize.Value);
                break;
            case InstrumentDetail<TickBand[]> tickBands when instrumentDetail.Field == nameof(InstrumentHeader256.TickBands):
                header256.TickBands = TickBands.FromBands(tickBands.Value);
                break;
            case InstrumentDetail<bool> isFrontMonth when instrumentDetail.Field == nameof(FutureHeader.IsFrontMonth):
                header256.AsFuture().IsFrontMonth = isFrontMonth.Value;
                break;
            default:
                throw new NotImplementedException($"InstrumentDetails.ApplyScheduled: a scheduled {instrumentDetail.Field} change has no header field; add it here or drop it from the schedule");
        }
    }
}
