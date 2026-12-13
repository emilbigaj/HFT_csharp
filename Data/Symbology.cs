using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tools;

namespace Data;

// What an instrument is. A wire value in every instrument header: never renumber (see Spec.md "Instrument types").
[RegisterJson]
public enum InstrumentType : byte
{
    Instrument = 50,
    Future = 51,
    Option = 52,
    Swap = 53,       // kept free for interest-rate swaps
    Stock = 54,      // ETFs included
    Spread = 55,
    Forex = 56,      // a currency pair, fiat or crypto spot
    Index = 57,      // not tradable: an option's underlying, a final-settlement reference
    Perpetual = 58,  // a swap with no expiry and a funding schedule (crypto perpetuals)
}

// A put or a call; CME's tag 201 numbers.
[RegisterJson]
public enum OptionType : byte
{
    Put = 0,
    Call = 1,
}

// The period a contract covers, as the exchange lists it. A name's contract part writes it ("2027-01", "2027-01w3", "2027-01-20",
// "2027-Q1"), so a monthly, a weekly, a daily and a quarterly of one root never share a name. A wire value: never renumber.
[RegisterJson]
public enum PeriodType : byte
{
    Month = 0,
    Day = 1,       // a daily or weekly future named by its day (CME tag 200 yyyyMMdd), an OPRA option by its expiry
    Week = 2,      // a weekly option named by its week (CME tag 200 yyyyMMwN)
    Quarter = 3,   // a quarter delivered over (power, gas); Month holds the quarter's first month
}

/// A contract's own period as the exchange names it (CME tag 200, MaturityMonthYear). Its text is a name's contract part and sorts in
/// time order: "2026-12", "2026-12w1", "2026-12-10", "2027-Q1". Never the last trade date, which the exchange can move (see Spec.md
/// "Names"). Where the exchange lists one instrument for a date, that is one contract, whatever cycle the date belongs to. 8 bytes.
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 8)]
[RegisterJson]
[JsonConverter(typeof(ContractPeriodJsonConverter))]   // Why: a catalog file shows "2027-01", the name's own text, not five numbers
public readonly record struct ContractPeriod(PeriodType PeriodType, short Year, byte Month, byte Day = 0, byte Week = 0) : IComparable<ContractPeriod>
{
    public bool IsEmpty => Month == 0;

    public override string ToString() => PeriodType switch
    {
        PeriodType.Month => $"{Year:D4}-{Month:D2}",
        PeriodType.Day => $"{Year:D4}-{Month:D2}-{Day:D2}",
        PeriodType.Week => $"{Year:D4}-{Month:D2}w{Week}",
        PeriodType.Quarter => $"{Year:D4}-Q{(Month - 1) / 3 + 1}",
        _ => throw new FormatException($"ContractPeriod.ToString: period {PeriodType}, must be Month, Day, Week or Quarter"),
    };

    /// The period as a person reads it: "Jan27", "10Dec26", "Dec26w1", "Q1-27".
    public string ToShortString()
    {
        string monthText = $"{CultureInfo.InvariantCulture.DateTimeFormat.GetAbbreviatedMonthName(Month)}{Year % 100:D2}";
        return PeriodType switch
        {
            PeriodType.Day => $"{Day:D2}{monthText}",
            PeriodType.Week => $"{monthText}w{Week}",
            PeriodType.Quarter => $"Q{(Month - 1) / 3 + 1}-{Year % 100:D2}",
            _ => monthText,
        };
    }

    /// The contract part of a name: "yyyy-MM", "yyyy-MM-dd", "yyyy-MMwN" or "yyyy-QN". Throws on anything else.
    public static ContractPeriod FromString(string text)
    {
        // Step 1: the year every form starts with
        if (text.Length < 7 || text[4] != '-')
            throw new FormatException($"ContractPeriod.FromString: '{text}', must be yyyy-MM, yyyy-MM-dd, yyyy-MMwN or yyyy-QN");
        short year = short.Parse(text.AsSpan(0, 4), CultureInfo.InvariantCulture);

        // Step 2: a quarter, else a month and a day or a week, if any
        if (text.Length == 7 && text[5] == 'Q')
            return new ContractPeriod(PeriodType.Quarter, year, (byte)((text[6] - '1') * 3 + 1));
        byte month = byte.Parse(text.AsSpan(5, 2), CultureInfo.InvariantCulture);
        if (text.Length == 7)
            return new ContractPeriod(PeriodType.Month, year, month);
        if (text.Length == 10 && text[7] == '-')
            return new ContractPeriod(PeriodType.Day, year, month, Day: byte.Parse(text.AsSpan(8, 2), CultureInfo.InvariantCulture));
        if (text.Length == 9 && text[7] == 'w')
            return new ContractPeriod(PeriodType.Week, year, month, Week: (byte)(text[8] - '0'));
        throw new FormatException($"ContractPeriod.FromString: '{text}', must be yyyy-MM, yyyy-MM-dd, yyyy-MMwN or yyyy-QN");
    }

    /// The month a moment falls in, UTC, as a monthly contract period: 2026-12-09 is "2026-12".
    public static ContractPeriod FromTimestamp(Timestamp timestamp) => new ContractPeriod(PeriodType.Month, (short)timestamp.Year, (byte)timestamp.Month);

    // Why the period last: a month and the quarter it starts both begin on the 1st; the shorter sorts first
    public int CompareTo(ContractPeriod other) => (Year, Month, Day, Week, PeriodType).CompareTo((other.Year, other.Month, other.Day, other.Week, other.PeriodType));
}

/// Reads and writes a ContractPeriod as its name text.
public sealed class ContractPeriodJsonConverter : JsonConverter<ContractPeriod>
{
    public override ContractPeriod Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => ContractPeriod.FromString(reader.GetString()!);

    public override void Write(Utf8JsonWriter writer, ContractPeriod value, JsonSerializerOptions options) => writer.WriteStringValue(value.ToString());
}

/// An instrument's name: "<type> <exchange> <ticker>", unique, and the file name of everything recorded about it. Built from the
/// instrument's identity, never from a date the exchange can move, so a name never changes (see Spec.md "Names").
[RegisterJson]
public class Symbology
{
    public InstrumentType InstrumentType { get; }
    public string Exchange { get; }
    public string Root { get; }
    public string Ticker { get; }
    public string Symbol { get; } // this is unique and should be used for lookups
    public string Product { get; }
    public virtual string ShortSymbol { get; } // this is not unique

    protected Symbology(InstrumentType instrumentType, string exchange, string root, string ticker)
    {
        if (string.IsNullOrWhiteSpace(exchange)) throw new ArgumentException("exchange is required", nameof(exchange));
        if (string.IsNullOrWhiteSpace(root)) throw new ArgumentException("root is required", nameof(root));
        if (string.IsNullOrWhiteSpace(ticker)) throw new ArgumentException("ticker is required", nameof(ticker));

        InstrumentType = instrumentType;
        Exchange = exchange;
        Root = root;
        Ticker = ticker;
        Product = $"{InstrumentType} {Exchange} {Root}";
        Symbol = $"{InstrumentType} {Exchange} {Ticker}";
        ShortSymbol = ticker;
    }

    /// The symbology a name stands for; throws on a name no type would write.
    public static Symbology FromString(string symbol)
    {
        // Step 1: "<InstrumentType> <Exchange> <Ticker...>"
        if (string.IsNullOrWhiteSpace(symbol))
            throw new ArgumentException("symbol is required", nameof(symbol));
        int firstSpace = symbol.IndexOf(' ');
        int secondSpace = (firstSpace < 0) ? -1 : symbol.IndexOf(' ', firstSpace + 1);
        if (firstSpace < 0 || secondSpace < 0)
            throw new FormatException($"Symbology.FromString: '{symbol}', must be \"<InstrumentType> <Exchange> <Ticker>\"");
        InstrumentType instrumentType = Enum.Parse<InstrumentType>(symbol.AsSpan(0, firstSpace), ignoreCase: true);
        string exchange = symbol.Substring(firstSpace + 1, secondSpace - firstSpace - 1);
        string ticker = symbol.Substring(secondSpace + 1);
        string[] tickerTokens = ticker.Split(' ');

        // Step 2: the ticker, as each type writes it
        return instrumentType switch
        {
            InstrumentType.Future => new FutureSymbology(exchange, tickerTokens[0], ContractPeriod.FromString(tickerTokens[1])),
            InstrumentType.Option => OptionSymbology.FromTicker(exchange, tickerTokens),
            InstrumentType.Spread => SpreadSymbology.FromTicker(exchange, tickerTokens),
            InstrumentType.Stock => StockSymbology.FromTicker(exchange, ticker),
            InstrumentType.Index => new IndexSymbology(exchange, ticker),
            InstrumentType.Forex => new ForexSymbology(exchange, AssetPair.FromString(ticker)),
            InstrumentType.Perpetual => new PerpetualSymbology(exchange, AssetPair.FromString(ticker)),
            _ => throw new NotSupportedException($"Symbology.FromString: '{symbol}', type {instrumentType} has no name format"),
        };
    }

    public override string ToString() => Symbol;
}

/// A future: "Future XNYM CL 2027-01", a daily or weekly one with its day, "Future XCBT TLD 2026-12-10".
[RegisterJson]
public sealed class FutureSymbology : Symbology
{
    public ContractPeriod Contract { get; }
    public override string ShortSymbol { get; }

    public FutureSymbology(string exchange, string root, ContractPeriod contract)
        : base(InstrumentType.Future, exchange, root, $"{root} {contract}")
    {
        Contract = contract;
        ShortSymbol = $"{root} {contract.ToShortString()}";
    }
}

/// An option: "Option XCME EW1 2026-12w1 C2100", "Option OPRA AAPL 2026-12-18 C200". The root is the option product (CME tag 6937),
/// not the underlying's; the strike is written exactly, never rounded, and may be negative ("P-5").
[RegisterJson]
public sealed class OptionSymbology : Symbology
{
    public ContractPeriod Contract { get; }
    public OptionType OptionType { get; }
    public double StrikePrice { get; }
    public override string ShortSymbol { get; }

    public OptionSymbology(string exchange, string root, ContractPeriod contract, OptionType optionType, double strikePrice)
        : base(InstrumentType.Option, exchange, root, $"{root} {contract} {GetStrikeText(optionType, strikePrice)}")
    {
        Contract = contract;
        OptionType = optionType;
        StrikePrice = strikePrice;
        ShortSymbol = $"{root} {contract.ToShortString()} {GetStrikeText(optionType, strikePrice)}";
    }

    /// "C2100", "P95.0625", "P-5": the right's letter and the exact strike in the underlying's price units.
    public static string GetStrikeText(OptionType optionType, double strikePrice) =>
        (optionType == OptionType.Call ? "C" : "P") + strikePrice.ToString("0.##########", CultureInfo.InvariantCulture);

    internal static OptionSymbology FromTicker(string exchange, string[] tickerTokens)
    {
        string strikeText = tickerTokens[2];
        OptionType optionType = strikeText[0] switch
        {
            'C' => OptionType.Call,
            'P' => OptionType.Put,
            _ => throw new FormatException($"OptionSymbology.FromTicker: '{strikeText}', must start with C or P"),
        };
        double strikePrice = double.Parse(strikeText.AsSpan(1), NumberStyles.Float, CultureInfo.InvariantCulture);
        return new OptionSymbology(exchange, tickerTokens[0], ContractPeriod.FromString(tickerTokens[1]), optionType, strikePrice);
    }
}

/// A stock: "Stock EQUS QQQ", one instrument for every venue's book (see Spec.md "Venues"). A ticker reused by a later company in our
/// catalog carries that company's listing date, "Stock EQUS ABC~2027-03-15"; the first company keeps the plain ticker.
[RegisterJson]
public sealed class StockSymbology : Symbology
{
    public Timestamp ListingDate { get; }   // set only on a reused ticker; MinValue otherwise
    public override string ShortSymbol { get; }

    public StockSymbology(string exchange, string ticker, Timestamp listingDate)
        : base(InstrumentType.Stock, exchange, ticker, listingDate == Timestamp.MinValue ? ticker : $"{ticker}~{listingDate.ToDateString()}")
    {
        ListingDate = listingDate;
        ShortSymbol = ticker;
    }

    internal static StockSymbology FromTicker(string exchange, string ticker)
    {
        int tildeIndex = ticker.IndexOf('~');
        return tildeIndex < 0
            ? new StockSymbology(exchange, ticker, Timestamp.MinValue)
            : new StockSymbology(exchange, ticker[..tildeIndex], Timestamp.FromString(ticker[(tildeIndex + 1)..], "yyyy-MM-dd"));
    }
}

/// An index, not tradable: "Index XCME SPX".
[RegisterJson]
public sealed class IndexSymbology : Symbology
{
    public IndexSymbology(string exchange, string code)
        : base(InstrumentType.Index, exchange, code, code)
    {
    }
}

/// The base and quote asset of a pair, written "BTC-USDT".
public readonly record struct AssetPair(string BaseAsset, string QuoteAsset)
{
    public override string ToString() => $"{BaseAsset}-{QuoteAsset}";

    public static AssetPair FromString(string text)
    {
        int dashIndex = text.IndexOf('-');
        if (dashIndex <= 0 || dashIndex == text.Length - 1)
            throw new FormatException($"AssetPair.FromString: '{text}', must be <base>-<quote>");
        return new AssetPair(text[..dashIndex], text[(dashIndex + 1)..]);
    }
}

/// A currency pair, fiat or crypto spot: "Forex BINANCE BTC-USDT".
[RegisterJson]
public sealed class ForexSymbology : Symbology
{
    public ForexSymbology(string exchange, AssetPair assetPair)
        : base(InstrumentType.Forex, exchange, assetPair.ToString(), assetPair.ToString())
    {
    }
}

/// A perpetual swap: "Perpetual BINANCE BTC-USDT". Crypto venues have no MIC: each has one fixed code, chosen once.
[RegisterJson]
public sealed class PerpetualSymbology : Symbology
{
    public PerpetualSymbology(string exchange, AssetPair assetPair)
        : base(InstrumentType.Perpetual, exchange, assetPair.ToString(), assetPair.ToString())
    {
    }
}

public record struct SymbolLeg(string Symbol, int Weight);

public class LeggedSymbology : Symbology
{
    public List<Symbology> Symbologies { get; }
    public List<int> Weights { get; }

    public override string ShortSymbol { get; }

    // The root appears once, up front; a leg on it carries only its weight and contract ("+2026-12"), a leg on another root its own
    // ticker after a space ("- ZQ 2028-04"), so spreads that differ only in a leg's product never share a Symbol.
    public LeggedSymbology(InstrumentType instrumentType, string exchange, string root, List<Symbology> symbologies, List<int> weights)
        : base(instrumentType, exchange, root, GetLegsTicker(root, symbologies.Select((l, i) => new SymbolLeg(NewLegText(root, l, l.Ticker), weights[i])).ToList()))
    {
        Symbologies = symbologies;
        Weights = weights;
        ShortSymbol = GetLegsTicker(root, symbologies.Select((l, i) => new SymbolLeg(NewLegText(root, l, l.ShortSymbol), weights[i])).ToList());
    }

    // A leg in its spread's name: its contract alone on the spread's own root ("2028-04"), after a space with its root on another (" ZQ 2028-04").
    private static string NewLegText(string root, Symbology legSymbology, string legText) => legSymbology.Root == root ? legText.Replace(root + " ", "") : " " + legText;

    // Weight rendered as the leg-token sign: "+", "-", "+2"; negative weights carry their own '-'.
    public static string GetSignedWeight(int weight) => weight switch
    {
        1 => "+",
        -1 => "-",
        > 1 => $"+{weight}",
        _ => weight.ToString(CultureInfo.InvariantCulture),   // 0 renders as "0"
    };

    public static string GetLegsTicker(string root, List<SymbolLeg> legs)
    {
        StringBuilder stringBuilder = new StringBuilder();
        stringBuilder.Append(root + " ");
        for (int legIndex = 0; legIndex < legs.Count; legIndex++)
        {
            stringBuilder.Append(GetSignedWeight(legs[legIndex].Weight) + legs[legIndex].Symbol);
            if (legIndex + 1 < legs.Count)
                stringBuilder.Append(' ');
        }
        return stringBuilder.ToString();
    }
}

/// A spread of futures: "Spread XCME ES +2026-12 -2027-03", a ratio leg "Spread XCBT NOB +2026-12 -2 ZB 2026-12". Legs in contract
/// order, then by root; a leg's weight is its signed ratio.
[RegisterJson]
public sealed class SpreadSymbology : LeggedSymbology
{
    public SpreadSymbology(string exchange, string root, List<Symbology> symbologies, List<int> weights)
        : base(InstrumentType.Spread, exchange, root, symbologies, weights)
    {
    }

    /// Parses the legs: a same-root leg is one token, its signed weight then its contract ("+22026-07": weight 2, 2026-07, found from
    /// the year, whose '-' is the first after the sign); a leg on another root is its signed weight alone, then its root and contract.
    internal static SpreadSymbology FromTicker(string exchange, string[] tickerTokens)
    {
        // Step 1: the spread's root, then each leg
        string root = tickerTokens[0];
        List<Symbology> symbologies = new List<Symbology>();
        List<int> weights = new List<int>();
        for (int tokenIndex = 1; tokenIndex < tickerTokens.Length; tokenIndex++)
        {
            // Step 2: the sign and the weight's digits; the contract, if the token has one, starts four characters before its first '-' after the sign
            string legToken = tickerTokens[tokenIndex];
            int sign = legToken[0] == '-' ? -1 : 1;
            int dashIndex = legToken.IndexOf('-', 1);
            bool isSameRoot = dashIndex > 0;
            int contractStart = isSameRoot ? dashIndex - 4 : legToken.Length;
            int magnitude = contractStart > 1 ? int.Parse(legToken.AsSpan(1, contractStart - 1), CultureInfo.InvariantCulture) : 1;
            string legRoot = isSameRoot ? root : tickerTokens[++tokenIndex];
            string contractText = isSameRoot ? legToken[contractStart..] : tickerTokens[++tokenIndex];
            symbologies.Add(new FutureSymbology(exchange, legRoot, ContractPeriod.FromString(contractText)));
            weights.Add(sign * magnitude);
        }
        return new SpreadSymbology(exchange, root, symbologies, weights);
    }
}
