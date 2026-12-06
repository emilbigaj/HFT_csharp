using Tools;

namespace Data;

// Where a tick happened or an order goes, inside one instrument that trades on several venues (a US stock: every exchange's book
// and the off-exchange trade reporting facilities in one file). Named by ISO MIC. A wire value in every TickHeader and OrderTarget,
// so a number is never reused or renumbered (see Spec.md "Venues"). Own = 0 is the instrument's own exchange, which every CME tick
// and order is, so every file and message written before venues existed reads Own.
[RegisterJson]
public enum Venue : byte
{
    Own = 0,     // the instrument's own exchange: every future, option on a future and CME spread
    XNAS = 1,    // Nasdaq
    XNYS = 2,    // NYSE
    ARCX = 3,    // NYSE Arca
    XASE = 4,    // NYSE American
    XCHI = 5,    // NYSE Texas (formerly Chicago)
    XCIS = 6,    // NYSE National
    XBOS = 7,    // Nasdaq BX
    XPSX = 8,    // Nasdaq PSX
    BATS = 9,    // Cboe BZX
    BATY = 10,   // Cboe BYX
    EDGA = 11,   // Cboe EDGA
    EDGX = 12,   // Cboe EDGX
    MEMX = 13,   // MEMX
    IEXG = 14,   // IEX
    EPRL = 15,   // MIAX Pearl
    LTSE = 16,   // Long-Term Stock Exchange
    FINN = 17,   // FINRA / Nasdaq trade reporting facility (Carteret): off-exchange prints, no book
    FINY = 18,   // FINRA / NYSE trade reporting facility: off-exchange prints, no book
    FINC = 19,   // FINRA / Nasdaq trade reporting facility (Chicago): off-exchange prints, no book
}
