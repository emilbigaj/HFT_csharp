# Instrument model plan: futures, spreads, options, stocks and more

Written 2026-12-05 by the HFT session with the Databento session, for the user to decide on. Nothing in this plan is
implemented except where it says "done". Each step needs the user's "implement".

## 1. What this is for

Data collection for options and stocks is about to start, and the symbol is the file name: whatever we name a contract
and store in its catalog record on day one is expensive to change later. This plan settles how every kind of
instrument is named, stored in the catalog (`InstrumentDetails`), published in shared memory (the instrument headers)
and priced, so futures, spreads, options, stocks, FX and indices all go through one code path, live and in backtests.

## 2. Principles both sessions agreed

1. **One owner per field.** The catalog owns an instrument's identity and static facts. The server owns what it stamps at
   run time (ids, CoreGroup, fees from its Fees files). The feed owns trading status. Nothing is written in two places.
2. **Store facts, derive the rest.** `PointValue` is stored and `TickValue` is derived (done). `InverseTickSize`, "flat
   by", tick direction and front-month changes are derived, never stored as independent facts. A stored value that is
   really a function of another field drifts the first time one of them changes (the TickValue lesson).
3. **A name is an identity that never moves.** Futures are named by contract month, not by a last trade date that CME can
   move. A moved date then changes a field, not every file name.
4. **Shared-memory headers are fixed layouts** that C# and the C++ server both write. Every layout change is a numbered
   entry in the C++ handoff and deploys together with the C++ server and every Mirror end.

## 3. Instrument types

| Type | Status | Notes |
|---|---|---|
| Future | exists | contract month in `FutureHeader` (done, uncommitted) |
| Spread | exists | legs by name in the catalog, by header id at run time |
| Forex | exists | base and quote currency |
| Option | new | CME options and US equity options (OPRA) |
| Stock | new | ETFs included |
| Index | new | not tradable: option underlyings and final-settlement references (ES settles on SPX's opening quotation). GLBX already broadcasts cash indices as pseudo-instruments; the Databento import drops them today (`InstrumentDetails.cs:315-318` in the Databento codebase). |
| Perpetual | new (the user, 2026-12-05: full overhaul, crypto perpetuals included) | a new `InstrumentType` value; `Swap = 53` stays free for interest-rate swaps. No expiry, a funding schedule; see section 4. |
| Crypto spot | via Forex | a spot pair is a currency pair, fiat or crypto, so it is `Forex`. |
| Spread: inter-commodity with ratio legs | new kind of Spread | the ~50 config roots with no futures are all exchange-defined spreads (instrument class S), checked against the 2026-11-26 definitions: about 38 CBOT ratio spreads ("BIB 03-02 H7", "TUT 07-04 H7", "NOB 02-01 H7": Treasury inter-commodity and yield-curve spreads with leg ratios like 3:2 and 7:4) and SOM, a 3-leg soybean spread. The import catalogs only 1:1 two-leg same-root calendars today, so they are skipped, but their raw order-by-order data is downloaded and kept (282 days each). |
| FX Link | new kind of Spread | 11 roots on XFXS (AUDUSD, …, USDZAR; raw symbols like "6A:XF:AUDUSD:F7"): a future against OTC spot, so one leg is a spot reference, not a Globex instrument. |

Other Databento venues (ICE, Eurex) are plain futures and options: no new types.

## 4. Where each field lives: definition and run time

The published header today mixes five owners: the catalog, the server's Fees files, the server's allocation, the live
feed, and derived values. The plan splits it:

- **A definition struct per type**, owned by the catalog. The header contains it and the catalog record contains the
  same struct, so each field the two share is defined once and nothing server-owned or derived can appear in a file.
  The catalog record is that struct **plus catalog-only fields** that live code never reads: the five dates not in the
  header (first trade, first notice, first delivery, final settlement, last delivery, each with a "derived" flag),
  Description, DatabentoSymbol, legs and underlying by name, and the Schedule. Only the definition struct is shared.
  - Common (`InstrumentDefinition`): InstrumentType, Exchange, Root (product), ProductGroupRoot, Currency, TickSize (the
    grid, section 6), TickRuleId, PointValue, DisplayFactor (the C++ CME server uses it), ExchangeInstrumentId.
  - Future: Multiplier, ContractYear/Month/Day, LastTradeTimestamp (today's `MaturityDate`, renamed: it is the last trade
    time), FirstPositionTimestamp, SettlementMethod (cash or physical).
  - Spread: leg names and weights (catalog); leg header ids are run time. Legs may be on other roots, in ratios (3:2,
    7:4), and more than two (SOM has 3); an FX Link leg is a spot reference (a `Forex` or `Index` instrument that does
    not trade on Globex).
  - Option: option product, ContractYear/Month/Day plus ContractWeek (CME) or the expiry date (OPRA), Right (Put 0, Call 1:
    CME's tag 201 numbers), ExerciseStyle, Strike (exact double, may be negative), Multiplier, LastTradeTimestamp (expiry),
    SettlementMethod; the underlying by name (catalog), its header id at run time.
  - Stock: ISIN, primary listing MIC, RoundLotSize. PointValue and Multiplier are 1.
  - Forex: BaseCurrency, QuoteCurrency.
  - Index: the common part only.
  - Perpetual: base and quote currency, settlement currency, contract size (Multiplier, in the base asset), linear or
    inverse, funding interval. Funding rate, next funding time, mark price and index price come from the feed at run
    time. Funding payments are recorded like fees: a `FundingFees` total on the position row (it fits in the 128 bytes),
    taken out of realized profit at each funding time. A linear contract's profit is price change × point value as
    for every other type; an **inverse** contract's is not (it is paid in the coin: size × (1/entry − 1/exit)), so
    inverse contracts get their own profit formula. Linear first.
  - Currencies: `Currency` gains USDT, USDC, BTC, ETH and others as needed (18 slots free), each with its dollar rate
    row, as any currency.
  - Source: Databento has no crypto dataset (checked by the Databento session: its 31 datasets cover CME, ICE, Eurex,
    Cboe futures, OPRA and the US equity venues). Perpetual and crypto-spot catalog records come from the Crypto
    solution's own feed, written in this same format.
- **Run time, outside the definition**, stamped by the server: InstrumentHeaderId, InstrumentId, CoreGroupId,
  ProductGroupId, TradingStatus and its timestamp, the three fees, InverseTickSize, IsFrontMonth, leg and underlying ids.
- **Timeline versus current value.** For a value that changes over a contract's life (TickSize, IsFrontMonth, the tick
  bands) the catalog owns the timeline, as dated schedule entries, and the header holds the current value, applied by
  whoever runs the clock: the server live, the simulator in a backtest. "Run time" there means applied at run time from
  the catalog's schedule, not decided by the server.
- **One builder**, on the catalog type that owns the source, replaces the two that exist (the unused getters in
  `Data/InstrumentDetails.cs`, which lack PointValue, and `Simulator/ServerSimulator.cs` around line 1720). The CME box's
  own secdef-to-header path converges on the same definition structs.
- **Catalog classes:** an abstract `InstrumentDetails` with a sealed subclass per type (no Legs on a stock). The JSON type
  tag must be a top-level property, first in the object: System.Text.Json polymorphism cannot use a tag nested in the
  header. Catalog JSON field names are the struct field names, for C# and the C++ (glaze) alike.
- Every type's header stays inside the 256-byte `InstrumentHeader256` overlay.
- **Fallback** if the layout change is not wanted now: keep the catalog's scalars and only reduce to one builder. Less
  churn, but the "two definitions of TickSize" remain, as one mapping written once.

## 5. Names

| Type | Format | Example |
|---|---|---|
| Future | `Future <MIC> <root> <yyyy-MM>` | `Future XNYM CL 2027-01` |
| Future, daily or weekly | `Future <MIC> <root> <yyyy-MM-dd>` (the contract's own day) | `Future XCBT TLD 2026-12-10` |
| Spread | legs in the same form | `Spread XCME ES +2026-12 -2027-03` (the leg parser must find each date from its year: with 7-character dates, `+22026-07` is weight 2 and date 2026-07, which the current fixed-width parser cannot tell apart) |
| CME option | `Option <MIC> <option product> <yyyy-MM[wN]> <C\|P><strike>` | `Option XCME EW1 2026-12w1 C2100` |
| US equity option | `Option OPRA <OSI root> <yyyy-MM-dd> <C\|P><strike>` | `Option OPRA AAPL 2026-12-18 C200` |
| Stock | `Stock EQUS <ticker>` | `Stock EQUS QQQ`: one instrument per stock, every venue's orders and prints in one file, each tick tagged with its venue (section 9b) |
| Index | `Index <MIC> <code>` | `Index XCME SPX` (to confirm against GLBX's pseudo-instruments) |
| Perpetual | `Perpetual <venue> <base>-<quote>` | `Perpetual BINANCE BTC-USDT` (crypto venues have no MIC: one fixed code per venue, chosen once) |
| FX and crypto spot | `Forex <venue> <base>-<quote>` | `Forex BINANCE BTC-USDT` (Forex has no name format today: its `Symbology` throws) |

- CME options use CME's option product code (tag 6937: OZC on ZC, LO on CL, EW1–4 and others on ES), which keeps a
  week-1 Friday option and a month-end one apart. Strikes are written exactly, never rounded (`C95.0625`, `P-5`).
- US equity options are named by expiry date, because OCC identifies them by date (weeklies, same-day expiries).
  `OPRA` is the feed, not one exchange.
- A stock's venue is the exchange whose **book** the data is (a stock trades on many venues, one book each), as a
  future's exchange is its one book. Primary listing and ISIN are in the catalog.
- **Tickers are reused:** a delisted company's ticker can go to another company years later. The ISIN is in the record,
  and a reused ticker gets a disambiguating suffix chosen at its second listing (scheme: **decision**). A ticker change
  renames the stock's files, with the ISIN linking old and new.
- `TickHistory.FromFilePath` splits a file name on '.', which breaks `C95.0625` and `BRK.B`. It will read the last three
  dot tokens as type, frequency and format and everything before them as the symbol. Then dots need no translation.

## 6. Prices and ticks

- **Storage grid.** Books, fills and tick files hold prices as 32-bit whole numbers of the instrument's `TickSize`. That
  range is enough everywhere: the tightest future (the yen) has about 165,000 times headroom, and only BRK.A on a
  0.0001 grid would overflow (max $214,748).
- **The book is a dense ring** (`MarketByPrice64`: 64 consecutive grid ticks from the best price), so the grid must be
  the book's quoting step, not the finest price that can ever print. A 0.0001 grid on a $100 stock would see only the
  best level.
  - Stocks (the user's plan, 2026-12-05): consolidated best bid and offer and trades now (`Stock EQUS QQQ`), a venue's
    own book later, only when a backtest must execute (`Stock XNAS QQQ`). Every stock book uses the quoting-step grid:
    0.01 at $1 and above, 0.0001 below $1, with a dated TickSize change when a stock crosses $1. The consolidated
    instrument too, although it starts with one level a side, because the user also wants all-venue depth summed per
    price on that same instrument later, and depth needs the quoting step. The best bid and offer is in cents at $1
    and above anyway; only off-exchange trade prints between cents are rounded (raw is kept).
  - **No new tick type for the best bid and offer** (the user first asked for a `Quote` tick, then chose this on
    2026-12-05): a consolidated best bid and offer is a `MarketByPrice` snapshot with one level a side, which tick
    history, the data simulator, the server ring, the client books and the C++ server already carry, and which a
    strategy reads as a `MarketByPrice64` exactly like a futures book (QQQ against NQ, XLF against the financial-sector
    futures). Files: `Stock EQUS QQQ.MarketByPrice…` from `EQUS.MINI` mbp-1 and `Stock EQUS QQQ.Trade…` from its trades.
    Later, all-venue depth is the same type with more levels; one venue's order-by-order data is `MarketByOrder`.
    `TickType.Quote = 1` stays unused; the `Quote` pricing helper is untouched.
  - **Three files per stock** (the user, 2026-12-05: "we will download the full 1 year MBP-1 + trades, and along side
    each day download MBO with venue tagged"; this replaces "one MarketByPrice file richer over time"):
    - `Stock EQUS QQQ.MarketByPrice…`: the full year of consolidated best bid and offer (`EQUS.MINI` mbp-1), one level
      a side.
    - `Stock EQUS QQQ.Trade…`: the full year of consolidated prints (`EQUS.MINI` trades).
    - `Stock EQUS QQQ.MarketByOrder…`: every venue's orders and prints (off-exchange ones included), each tick tagged
      with its venue (section 9b), downloaded each day and accumulating (`EQUS.ALL`).
    - A backtest replays, day by day, the order-by-order file where that day exists, otherwise the best bid and offer
      and trades; a day with both is never replayed twice (the per-day rule in 9b). So a year-long backtest runs on top
      of book throughout, and anything needing queues and venues runs over the order-by-order days as they accumulate.
  - The user's first use: a one-year backtest trading EMD priced off the midcap ETFs from their best bid and offer and
    trades; and, separately, a daily download of the last month's depth across US equities, accumulating (size and
    cost to the user first; `EQUS.ALL` is not active yet). The backtest needs, from step C: the `Stock` symbol type and
    parsing, the stock catalog record, the US equity session and a `Stock` instrument class.
  - Late reports need no new field: every tick carries the exchange's, the sender's and our receive timestamps. If
    Databento gives both execution and report times for off-exchange prints, lateness is the difference (the sample
    shows which fields hold what).
    - Either way Databento carries every price as a 64-bit integer of nanodollars, so the raw data is exact whatever
      grid we choose.
  - CME options: the finest tick in the product's tick table (ES options: 0.05, which shows 3.20 points of book).
  - OPRA: 0.01.
- **Tradable steps** depend on the price for CME options (tag 6350 tick rules: about 167,000 instruments carry one, and
  about 111,000 carry no single minimum tick), penny versus non-penny equity options, and the Reg NMS $1 rule for stocks.
  Each instrument gets a table of up to four bands, each "from grid tick N, step S grid ticks" (about 32 bytes), dated
  through the schedule. Order rounding, next tradable price and order validation go through the instrument; a future
  has one band, so its hot path is unchanged.
  - Source: CME's tables are neither in the secdef nor in Databento (`tick_rule` is only CME's id). They are on CME's
    Client Systems wiki and, as prose, in the Reference Data API. So: a small hand-maintained file keyed by rule id,
    checked against the API, kept by the CME box.
  - Data collection needs only the grid and the tick-rule id from day one; the tables and the band-aware rounding come
    when we trade these products.

## 7. Values

- `PointValue`: what a price move of 1.0 is worth in the contract's currency (stored; done). For an option, the premium's
  point value (ES options 50, equity options 100); for a stock, 1.
- `TickValue` derived; `Multiplier` the contract size or share count; fees from the server's Fees files, in dollars.
- `PositionHeader.QuantityTraded` must become `long` before stocks are traded: a stock market maker trading 100 million
  shares a day overflows an int in about three weeks.

## 8. Dates

- **Catalog:** first trade, first position (intention) day, first notice, first delivery, last trade, final settlement
  and last delivery. Only first trade and last trade come from the secdef (event types 5 and 7); the CME Reference Data
  API has all seven, but only for listed contracts, so history is derived from each product's rule and marked derived,
  accepted only if the rule reproduces the API's dates for every listed contract.
- **Header:** only what live code reads: last trade and the first position day where CME gives one.
- **Flat by** (the last moment a market maker may hold) = the earlier of first position day and last trade, derived in
  code. Not "first position, else last trade": crude stops trading before its first position day (CLF7: last trade
  2026-12-21, first intention 2026-12-22), grains the other way round (ZCZ6: first intention 2026-11-27, last trade
  2026-12-14).
- **Contract month** is in `FutureHeader` (done, uncommitted).
- **Front month** as dated schedule entries, derived from the tick data where daily volume crosses (open interest is not
  in our MBO files and costs extra), checked against the CME box's FrontMonths.json since 2026-11-06. The simulator's
  current "front until last trade" is wrong for ES-style rolls.

## 9. Trades

- `Trade.AggressorSide` (done, uncommitted): `Sell` −1, `None` 0, `Buy` 1, `Auction` 2, `Hidden` 3, in the old byte. Only a
  `Buy` or a `Sell` takes displayed levels off the book.
- For stocks, executions against hidden or midpoint orders must arrive as `Hidden`, or they would wrongly take displayed
  size off our book. How they appear in stock MBO (for example XNAS.ITCH) is unverified until a sample is pulled.
- **OPRA has no depth and no order-by-order data:** only each exchange's top of book and trades. The consolidated best
  bid and offer fits our book shape (one level a side); per-venue tops would need a venue dimension. Recommendation:
  collect the consolidated BBO and trades.

## 9b. Venues: one stock, every venue, one file (the user's direction, 2026-12-05)

The user: "we want to add an exchange id. What we'll probably do is create an aggregated MBO file and tag each update
with exchange id, then we have all information and can optimize where we send orders to in a backtest." This replaces
one instrument per venue book.

- **One instrument per stock, `Stock EQUS <ticker>`,** with one `MarketByOrder` file holding every venue's orders
  interleaved, and its prints. Each tick names its venue. The summed book across venues is derived from the orders in
  memory, as it is for CME. The year of consolidated best bid and offer (`EQUS.MINI`) stays a `MarketByPrice` file on
  the same instrument for the days before order-by-order data exists.
- **The tag goes in `TickHeader`**, in one of its three spare bytes (@1; `TickType` is @0, `InstrumentId` @4), so no
  record changes size and every existing file reads 0. A Databento packet always comes from one venue, so one tick is
  one venue. The tag goes in the header, not each order.
- **`Venue`, our own enum named by MIC**, one byte, numbers fixed forever (a wire value, like `Currency`); not
  Databento's two-byte publisher id, which means nothing on CME's live feed. 0 = the instrument's own exchange, so every
  CME file and the C++ server's ticks stay as they are. The venues `EQUS.ALL` lists: XNAS, XNYS, ARCX, XASE, XCHI, XCIS,
  XBOS, XPSX, BATS, BATY, EDGA, EDGX, MEMX, IEXG, EPRL, LTSE, and the trade reporting facilities FINN, FINY, FINC.
  The user said "exchange id"; `Venue` is proposed because the trade reporting facilities are not exchanges.
- **The order book keeps a separate queue per venue** inside the one instrument: a price level's queue belongs to one
  venue, and an order fills only at the venue it was sent to. The summed view adds venues together; queue position
  never does. Today's `MarketByOrderBook` is one venue's book, so the simulator holds one per venue for a stock.
- **An order names its destination venue,** for routing in a backtest. `OrderTarget` has one spare byte after
  `OrderTargetStatus`, which can hold it with no size change. 0 = the instrument's own exchange, so futures orders are
  unchanged.
- **Prints with no book:** the trade reporting facilities' off-exchange prints are trade-only. The converter writes
  them into the same order-by-order file, as the CME converter writes every print: a venue-tagged tick holding one
  order with action `Trade`, priority 0, price and size, which never touches the book. An off-exchange print has no
  aggressor, so its side is `Side.Flat`, as CME's opening-cross prints already are (agreed with the Databento session).
- **A print with no aggressor must still reach the strategy.** Today the simulator returns at once for a trade with no
  aggressor (`ServerSimulator.OnTrade`, `Simulator/ServerSimulator.cs:643`): no fills, and no `Trade` published. So
  CME's opening-cross prints never reach a strategy today, and off-exchange prints would not either, though the user
  wants them for order flow and late reports. The change: such a print fills nobody and moves no book, but is still
  published to the strategy as a `Trade` with `AggressorSide.None` (or `Hidden`/`Auction` where the source says so).
  Note that this also starts publishing CME's opening-cross prints, which strategies do not see today. The opening
  cross is usually the largest single print of a CME session, so every strategy, markout and volume statistic that
  counts trades will see volume it has not seen before, and backtest results that use volume can shift. The patch log
  says so when it lands. Nothing on the Databento side relies on those prints being absent (checked by that session).
- **Two simulator rules change:**
  - Today an instrument with any `MarketByOrder` file has its `MarketByPrice` and `Trade` files skipped
    (`DataSimulator.cs:76-88`), for the whole run. For a stock with a year of best bid and offer and only recent
    months of orders, that would drop eleven months. The rule becomes per day: order-by-order where the day exists,
    otherwise the price-level file.
  - Off-exchange prints must reach the simulator alongside the order-by-order data, either inside the merged file
    (preferred: one file, one clock) or in a `Trade` file that is not skipped.
- **The converter (Databento side):** merges each venue's stream for a stock into one file in `ts_recv` order (each
  venue's `ts_event` is on its own clock; `ts_recv` is the one common clock), ties broken by venue then sequence; order
  ids keyed by (venue, order id), since they are unique only within a venue; one rising `PriorityId` counter per file.
- **C++:** the header byte goes in the handoff; the CME server writes 0.

## 10. Catalog files and folders

- Raw downloads are kept, every one, as zstd CSV under `Z:\TickHistory\Databento\Raw\`; stocks follow the same rule.
- At OPRA's ~1.5 million options, even listing a product folder is slow, and catalog load scans with AllDirectories. Options
  go in `<MIC> <product>/<expiry code>/` subfolders, so a backtest opens only the expiries in its window.
- The catalog load's "skip by name" must allow for a contract month that understates a contract's life (SR3U6, the
  September contract, trades to 15 December): each product's real gap, measured from the data.
- Corporate actions for stocks: dated schedule entries for splits (a price and quantity scale factor) and ticker
  changes. Dividends only when a strategy needs them.

## 11. Who writes the catalog: the data flow

The user's stated flow (relayed by the Databento session):

- **Scope:** every instrument the catalog covers, live and in history back to 2024-09.
- **The live era, from a cutover date:** the CME box is the single writer. Every day after the close it reads the
  secdef and the CME Reference Data API and updates the records: new listings, dates, point values, and front-month
  flips as dated schedule entries.
- **History before the cutover:** the Databento session rebuilds it from Databento's data, with gaps (notice and delivery
  dates, front-month flips) derived and marked derived (section 8). After the cutover it pulls the box's records
  instead of deriving them, and keeps Databento's daily definitions as a cross-check on them.
- **Where the shared catalog lives is open:** today it is on this machine's `Z:`, which the box cannot see, and the box's
  `/mnt/S` is a different disk. For example, the box writes and the Databento session copies the records here daily,
  as it already does for the box's Products.json (section 13, decision 6).

## 12. Steps, owners and order

| Step | What | Owner | When |
|---|---|---|---|
| A | First rebuild the daily update binaries against the pushed `6ed75bc` library, or the next daily run re-saves files without `PointValue` and silently drops it. Then write `PointValue` into every existing catalog file, expired contracts included (dry run, backup), and have the daily import write it on every new contract from then on. Source: the CME box's Products.json (a copy at `S:\CME\Production\Config\<week>\Products.json`), covering 298 of our 307 roots; the 4 TTF roots take each contract's own size (`unit_of_measure_qty`: 672 for February, 743 for March); the 5 trade-at-settlement roots ZCT, KET, ZWT, SBT, BZT stay 0, so backtests refuse them until the user decides. Unblocks backtests, refused since P57. | Databento | now, on "implement" |
| B | Commit the HFT work in the tree: Currency move, fees, fee recording and the 128-byte position row, contract month, profit series, AggressorSide. | HFT | now, on "commit" |
| C | Before the first option or stock file: Option, Stock and Index symbol types and parsing; the dot fix in `TickHistory.FromFilePath`; option and stock catalog records with the tick-rule id; the folder layout. | HFT, then Databento | before collection starts |
| D | The restructure, each part a separate reviewable change: `MaturityDate` → `LastTradeTimestamp` (pure rename); definition structs and the one builder; names from the contract month; first position day; front-month schedule; the catalog-load skip fix; the `GetFuture`/`GetFutureChain` duplication (and whether its "first match" relies on header order); on the Databento side, deleting the amendment-rename machinery (Rename, Cascade and the load-time reconcile, about 70 lines) and with it the daily dairy renames (CB, CSC, DC, DY, GDK, GNF: 348 a day). Then one file-rewrite pass with a dry-run, one-to-one old-to-new map kept for rollback, taking each product's locks as agreed (the Update.lock gate, then Backtests.lock; a held product is requeued), so it never collides with a running backtest. C++ port and the CME box in the same deploy. | HFT, Databento, CME box | after A–C |
| E | When trading options or stocks: tick-band tables and band-aware rounding and validation; live Option and Stock headers; marking hidden executions; corporate-action replay; `QuantityTraded` as long. | HFT, CME box | when trading starts |

Note for A: the contract-month JSON fields (`ContractYear`, `ContractMonth`, `ContractDay`) are in the HFT tree but not
committed, so an update binary built against `6ed75bc` would drop them on re-save. Step A writes only `PointValue`; the
contract month waits for B.

## 13. Decisions for the user, with the HFT session's recommendation

The user decided on 2026-12-05: a full overhaul, ready for every future case, crypto perpetuals included; CME options and
Databento US equities are downloaded once ready.

1. **Layout. Recommended: the full definition/run-time split now.** It is an overhaul, the header layout changes in this
   deploy anyway, and it is the only version with one owner per field.
2. **Types. Recommended:** Index yes; a new `Perpetual` type (not `Swap`, kept for interest-rate swaps); crypto spot as
   `Forex`. The ~50 roots with no futures are spreads, not FX spot (checked): Spread gains ratio and cross-root legs
   and more than two legs, and an FX Link leg may be a spot reference. Their raw data is kept, so they convert once
   Spread supports them.
3. **What to collect. Recommended:** CME options as full order-by-order data from GLBX, the same feed and pipeline as
   futures, for the option products on futures we trade, not all of CME. US equities: **the user chose Databento's aggregated feed** (2026-12-05; activation pending with
   the account manager). Which dataset decides the design (checked by the Databento session with Databento's free
   metadata):
   - `EQUS.MINI`: consolidated top of book (mbp-1, tbbo, trades, bbo, ohlcv, definition) from 2023-03-28. **Already
     active on our key**, so probably not the one that needs activating. Named `Stock EQUS <ticker>`, 0.0001 grid. No
     order-by-order data, so no queue modelling: backtests of quoting stocks need a cruder fill model.
   - `EQUS.ALL`: every venue's own feed (about 19: Nasdaq, NYSE, Arca, the Cboe books, MEMX, IEX and others, plus the
     three FINRA trade reporting facilities) and a consolidated one, with order-by-order data and depth per venue,
     trading status and auction imbalance. **Not active on our key.** Each venue's book is its own instrument
     (`Stock XNAS AAPL`), the grid is the quoting step, and queue modelling works as for futures.
   - `EQUS.PLUS` and `EQUS.SIP` also exist and are not active.
   - **Decided 2026-12-05 (the user):** "we will download the consolidated MBP and trades for stock and then if we need
     to do an actual backtest that executes trades we will get the individual exchange". So consolidated top of book
     and trades now, from `EQUS.MINI` (exactly that, the cheaper dataset, from 2023-03-28), as `Stock EQUS <ticker>`
     on the quoting-step grid (0.01 at $1 and above), as files of the existing `MarketByPrice` (one level a side) and `Trade` types. Without order-by-order data there is no queue, so these files serve signals and research, not
     execution backtests. A venue's book from `EQUS.ALL` (`Stock XNAS AAPL`, about 19 venues, the FINRA trade reporting
     facilities trades only) is added when an execution backtest needs it. Activation is with the account manager:
     none of the equity datasets is covered by the subscription today, and every equities query is billed. Scope
     (which symbols) is still to choose, after a cost quote.
   - Open fact: whether `EQUS.MINI`'s consolidated trades include every venue, the three FINRA trade reporting
     facilities in particular (off-exchange, about 40% of volume). If not, volume-based signals built on it are biased.
     The sample settles it: one day of AAPL's trade volume from `EQUS.MINI` against `EQUS.SUMMARY`'s consolidated daily
     volume (the latter quoted at $0.0000016).
   - The user approved a one-day AAPL sample (about $0.06, trades and top of book from `EQUS.MINI`, the queryable one)
     to settle what the side field holds, whether sub-penny prints appear and from where, and whether quotes at $1 and
     above are all on a cent. **Start downloading raw files now, each after a cost quote** (Databento's
   cost query is free; every option product and the equity sample is priced and put to the user before anything is
   bought): raw is kept, so collection need not wait for the overhaul, and nothing is converted twice.
4. **Reused tickers. Recommended:** the first company in our catalog keeps the plain ticker; a later company reusing
   it gets `~<listing date>` (`Stock XNAS ABC~2027-03-15`). Names never change once written, and `~` is never part of a
   ticker.
5. **Order. Recommended:** A and B now. Then C and D as one overhaul (every type's definition, names, catalog records,
   dates, `QuantityTraded` as long, the tick-rule id and band timeline in the catalog), ending with one migration of the
   existing futures files. Then the downloaded option and equity data is converted straight into the final format.
   Band-aware rounding and live option, stock and perpetual order handling come when each is traded.
6. **Where the shared catalog lives. Recommended:** the box writes on its own disk and the Databento session copies the
   records to `Z:` daily, as it does for Products.json. Cutover once the box's records have matched Databento's
   cross-check for a week.
7. **Trade-at-settlement roots. Recommended:** a trade-at-settlement contract's point value is the value of 1.0 in its
   OWN quoting unit, checked against CME's contract specification before it is written. For the grain ones (ZCT, KET,
   ZWT, and SBT, whose underlying is ZS) that is the underlying's units, so 50 (the secdef matches exactly: tick 0.25,
   contract size 5,000). BZT, like GCT, is quoted in its underlying's ticks: about 10, not BZ's 1,000. CME's own
   tick-value field for BZT says 40 a point, which contradicts that, so BZT waits for the spec page.
8. **Inter-commodity spreads and FX Link (decision 2):** keep paying to download them, or drop them from the download
   config until Spread can convert them? Recommended: keep them only if a strategy will trade them soon; their 282 days
   already downloaded are kept either way.
