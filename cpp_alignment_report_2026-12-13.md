# C++ alignment report — 2026-12-13: generic ticks, the full trading status, algo behaviours, the order-built book

This handoff is for the engineer or agent who maintains the C++ CME server and the C++ `Client`. It lists what the C# commit
of 2026-12-13 asks of the C++ side, in the order to do it. The full text of each item (layouts, offsets, rules, examples) is
in `cpp_alignment_report_2026-10-12.md` under the same P number; this report does not repeat it. C# is the source of truth:
where the two reports differ, the 2026-10-12 item wins.

## 1. What to port, in order

| Item | What | Kind | Lockstep |
|---|---|---|---|
| P73 | Generic ticks: `TickType` 20 renamed `GenericTick` (value unchanged), `Settlement` (7) retired, `TickHeader` @2 = `GenericTickType`, one 64-byte record per type; the daily price band in `InstrumentHeader` (`UpperTicksBound` @68, `LowerTicksBound` @72, six fields after them move 4 bytes); `IsImpliedMatching` @67; `AuctionNoCancel` | MUST PORT | L18 |
| P79 | `TradingStatus` is the full list of exchange states (0-15; 3 `Auction` renamed `PreOpen`); CME's tag 326 mapping changes for five values; the gate is a per-venue rules table; `TradingStatusUpdate` = state @32, reserved @33-@37, reason @38; `ShortSaleStatus` enum (stocks only) | MUST PORT | with P73 |
| P80 | `GenericTickType.TickSize` = 103 (`TickSizeUpdate`, double @32). Live sends none: reserve the number | RESERVE | none |
| P75 | The `AlgoState` region (192-byte row, `OrderType` 21, `<server>/AlgoStates`, reset at `AllocatePosition`). **`AlgoBehaviourReason` was renumbered on 2026-12-13**: take the values from P75 as it stands now | MUST PORT | L19 |
| P74 | `AssetClass` on future (@153) and option (@155) headers, from MDP3 tag 462 | PORT | not lockstep |
| P76 | Trade rule corrections: implied lots exclude own-side legs; one order queue per event | MUST PORT | none (nothing reads the order list yet) |
| P77 | The order-built book's default width is `1 << 17`; drop CME's own constant | MUST PORT | none |
| P78 | An overflowing trade entry is published at once, its unlisted lots outright | DONE IN C++ (record only) | none |
| P81 | A position order ends the first time the position reaches its target, clipped to the strategy's position limit, and the strategy trades again from that pass (was: held at the target until cancelled) | MUST PORT | none |
| P82 | An algo's new order carries its real ClientId and StrategyId before the risk clip, so a reduce-only switch clips it instead of the client discarding it | MUST PORT | none |
| P83 | The instrument row in two halves: definition @0 (holding the row's type header), the type's definition @64, the run-time state @128 (P73's band now @140/@144), the type's state @200; `ProductGroupRoot` String8 (row, `MessageEfficiency` @52 now 96 bytes, `HolidayEvent` @88); tick bands moved out of the row into a new `<server>/TickBands` array, one row per `TickRuleType`, created last. Supersedes the row offsets in P73 and P74 | MUST PORT | L20 |
| C39 | The backtest's file reading and merge: one filling thread per tick file, the merge an array scan instead of a locked heap; same order | NOTHING TO PORT (C# simulator only) | none |
| C40 | A backtest's economic events come from `Z:\EconomicEvent\<yyyy-MM-dd>.economicevent` (Forex Factory history as JSON); live Calendar.exe unchanged | NOTHING TO PORT (C# only) | none |
| P84 | `Currency` gains INR 19, BRL 20, KRW 21, IDR 22, ARS 23, RUB 24, SAR 25, TRY 26 (appended; no layout change) | PORT | none |
| C41 | Every backtest server starts from the template server `S:\Servers\Simulation\CME_Template` (fees, exchange rates, message efficiency), copied by `Scenario` | NOTHING TO PORT (C# only) | none |
| P85 | A live server refuses to start unless the letterbox `<server>/CalendarHeader` (`int32 CalendarProcessId @0`) names a live process; Calendar.exe starts first and posts it; read, release, `kill(pid,0)` | MUST PORT | with the L20 deploy |
| P86 | The calendar check leaves `ServerContext.Connect`: a server that wants a calendar runs P85's check itself before posting its header (C# `Server.IsCalendarRequired`; CmeServer a setting of its own); Calendar.exe becomes `CalendarPublisher`, waits for any server header and exits with the server | MUST PORT | with the C# rename (C# built 2026-12-16) |
| P87 | The server's cancel injection queue is `InProcessSocket<OrderTarget>` (Socket library): the sockets' seqlocked ring over private memory sized `capacity + 2`, a spinlock for writers, written and read counts so the empty check skips the ring, a full ring makes the writer sleep 1 ms until the reader catches up; one per execution CoreGroup, `OrdersCapacity` values | MUST PORT | none (private memory) |
| P88 | `Quote::MicroPrice` multiplies in int64 (the int32 products overflowed); a `MarketByPrice` constructor that accepts Snapshot, Update, PartialUpdate and Delta and throws "Invalid mbpType" otherwise (C# had refused Delta); C# `CopyToSnapshot` now takes `ref Span<byte>` as C++ already did | MUST PORT | none |
| P89 | A refused AllocateInstrument/AllocatePosition replies with InstrumentId -1 (the request otherwise as sent) and the client throws "refused by server"; the server's success reply is its last step | MUST PORT | none |
| P90 | Sanitize refuses a non-ASCII name (C++ replaced per UTF-8 byte, C# per char: different regions); SIGTERM runs the exit chain (.NET 10 raises no ProcessExit on it) | MUST PORT | none |
| P91 | PinCurrentThreadToCore(Range)/SetThreadPriorityCritical return false when the OS refuses the affinity or the priority (printed, never thrown); C# strategy loop on its own thread (.NET threads take the main thread's affinity) | MUST PORT | none |
| C52 | C# `Json` resolver walks its contexts with no lock: the module-initializer lock inversion that hung Logging (A30) | NOTHING TO PORT (C# only) | none |
| P92 | `ThrowIfCalendarNotRunning`'s message tells the operator to start the environment's publisher (`CalendarPublisher Production\|NewRelease`) | MUST PORT (text) | none |
| P93 | `PositionOrderTarget::TryGetReferenceTicks` and `GetRemainingQuantity` extracted from `NewPeggedTargets` / `IsReached`, behaviour unchanged (the C# widget's ladder marks call them) | SHOULD MIRROR (structure) | none |
| C53 | Session events one folder per CME environment (`Z:\SessionEvent\CME\<environment>`, each from its own TradingSessionList.dat); `CalendarPublisher` takes the environment | NOTHING TO PORT (C#; CME reader done in CME 68ade25) | none |
| P94 | `Bitset<T>` generic over an unsigned integer; `Bitset64/32/16/8` its widths; `Bitset64` layout and behaviour unchanged, no narrow width used yet | SHOULD MIRROR (structure) | none |
| P95 | `AlgoState` 128 bytes: `IsOrderActive` (`Bitset64`) @8 in the first line; `Timestamp` @64 and `ReasonsByBehaviour` @72 (14 × `Bitset32`; was 16 × `Bitset64` @16) in the second; behaviours at most 14, reasons at most 32; the client's `Position` owns the row; new `Array14<T>` | MUST PORT | L21 |
| P96 | Positions have ids: new `OrderId` layout (position, isManual, isServerPosition), `PositionHeader` in two lines with order rows and leg positions, `ServerHeader` 321 bytes of capacities and counts, renamed and new tables, controls carry a template `OrderId`, `AllocatePosition` 360 bytes, the week's `.allocateposition` file, no ServerStrategy rows or socket; added 2026-12-25: an algo create always takes its own position, and a create never writes in a live or foreign order row | MUST PORT | L22 |
| P97 | One 16 MB ring per product group and MDP3 channel; `MarketDataChannelId`  in the definition; `ProductGroupId` int16; `IsImpliedMatching` ; 1,024 message-efficiency rows; added 2026-12-25: `Subscribe` throws inside a market-data callback | MUST PORT | L22 |
| P98 | Records begin with `Symbol` and `Strategy`; the server fills them into `AllocatePosition` replies and posts each to its audit; position lines rewritten at the cutover | MUST PORT | L22 |
| P99 | The CME server publishes every leg before its spreads; then a spread's header carries its legs' fees added up, each times the leg's contracts, at publishing (was: its root's file, as one contract) | MUST PORT | with the CME server's publishing order |
| P100 | A fill of an order made before the server started, sent again by CME, is booked to the positions its ids name, once per book, by the fill files; the CME server keeps its sequence number after `OnFill` | MUST PORT | with the CME server's sequence change |
| P101 | (status part reversed by P113) A spread has no algo switch: its status is the strictest of its legs', in each book; setting it sets its legs; a refused spread order stops both legs | MUST PORT | none |
| P102 | A fill whose order had already ended releases nothing and is booked once: `Fill::IsLate` @53, set by the server on every fill | MUST PORT | none |
| P103 | `FloorToTicks` / `CeilingToTicks` take a price within 1e-6 of a tick as that tick | MUST PORT | none |
| P104 | A product's spreads are published nearest first (first leg's last trade, then the last leg's); out of order throws; the caller sorts | MUST PORT | with the CME server's publishing order |
| P105 | Position rows are written by their CoreGroup thread alone: the admin and listen threads inject messages (`ControlPositionRows` 204, in-process); `ReadExecution` reads the injection socket and the clients with one helper | MUST PORT | none |
| P106 | A position in a CoreGroup with no thread, or a spread in another CoreGroup than a leg, throws at allocation: the server does not start; a client's ask is refused | MUST PORT | none |
| P107 | Every path allocates a spread's legs before the spread: a held spread no longer ends the first start of a week | MUST PORT | none |
| P108 | A missed fill that traded before the week whose ids the server holds is refused; a held position in an unlisted contract ends the start | MUST PORT | with the CME server's start-up and alert |
| P109 | `Json::Deserialize(json, path)`: an error reading a server's file names the file | SHOULD MIRROR | none |
| P110 | A late or refused fill stops the algo on its position: `Server.Alert`, `OnLateFill`, `ThrowFillRefused` | MUST MIRROR | none |
| P111 | A close is handled on the CoreGroup thread: `ControlSessionClosed` (`ControlType` 205), `Inject(instrumentId)` | MUST MIRROR | none: never on a socket |
| P112 | `isReserved` on `Server.OnOrderRejected` and `RiskLayer.OnOrderRejected` | MUST MIRROR | none |
| P113 | A spread's own algo status (reverses P101's); `StopAlgosSharingLeg`; `ControlFillRefused` (`ControlType` 206) | MUST MIRROR | none: never on a socket |
| P114 | Tick limits checked; `TickBandWidth` generic tick (104); `InstrumentState` 80 bytes with `TickBandWidth` @72, type state @208; `OutsideTickLimits` 61, loud; `PriceLimit` renamed `TickLimit`; amended the same day: `GetBestTicks` floors the implied bid, rounds the offer up, and counts a leg in the spread's unit | MUST MIRROR | L23 (the amendment: none) |
| P115 | Names: `TickRule*`, `TickBand*` -> `TickSizeRule*`, `TickSizeBand*`; the shared array `TickSizeBands`; `TickSizeRules/*.ticksizerule` | MUST MIRROR | L23 |
| C54 | Logging takes 8,192 links; a live series' ring is 64 KB; `ServerSocket.PollPids` asks about each process once a pass | NOTHING TO PORT (C# Logging; `PollPids` optional, the C++ server has 64 clients at most) | none |
| C55 | A spread's ladder shows its implied volume (`Spread.NewImpliedMarketByPrice`) | NOTHING TO PORT (C# GUI) | none |
| C56 | A spread's legs are added to the profit series with it (`ProfitSeries.Add`) | NOTHING TO PORT (C# strategy library) | none |
| C57 | The menus' icons are drawings; an IsFrontMonth column in Instrument Headers | NOTHING TO PORT (C# GUI) | none |
| C58 | Strategies build against PRODUCTION in place of Staging (`Strategy.targets`) | NOTHING TO PORT (C# build files) | none |
| C59 | Profit marked at the implied quote (`Position.ImpliedProfit`); implied volume on an outright's ladder; `Context.TryGetQuote` tries again while the row is being written | Only `Context.TryGetQuote`, ported on `position-ids`; the rest is C# strategy library, GUI and simulator | none |
| C60 | A ladder button for real and one for illustrative implied volume | NOTHING TO PORT (C# GUI) | none |
| C61 | A backtest strategy can limit its fills per session (`Strategy.SetRiskLimit`) | NOTHING TO PORT (C# strategy library) | none |
| C62 | A new ladder is 548 high, so two stack in a maximized workspace | NOTHING TO PORT (C# GUI) | none |
| C63 | The risk limit window says whether it edits or requests | NOTHING TO PORT (C# GUI) | none |
| C64 | A strategy workspace imports risk limits, and has no Requests tab | NOTHING TO PORT (C# GUI) | none |
| C65 | One implied button on the ladder, and one to collapse the empty prices (replaces C60) | NOTHING TO PORT (C# GUI) | none |
| C66 | Broken tick data is refused, not replayed (`RecordedMarket`, `TickHistoryCheck`, the tick file writer and reader) | NOTHING TO PORT (C# backtests and the converter) | none |
| C67 | The simulator fills each contract by its own match rule (`MatchRules`, `MatchRuleQueueManager`) | NOTHING TO PORT (C# backtests) | none |
| C68 | A tick file's end is found from its end (`TickHistory.Navigate`, `RestoreEnd`) | NOTHING TO PORT (tick files exist in C# only; the format is unchanged) | none |

P73 comes first: P79 and P80 are values inside its records. P75, P74, P76 and P77 are independent of it.

## 2. Changes since the items were first written

- **P73, price limits.** A side CME sends with no price is no bound: send that side's `PriceLimitUpdate` with `INT32_MAX`
  (upper) or `INT32_MIN` (lower), never skip it (decided 2026-12-13). Live never restates limits, and neither do backtests
  now (the 00:00 UTC restatement was declined on 2026-12-13), so nothing changes for the C++ there.
- **P73, where live limits come from (agreed with the CME session, 2026-12-15).** CmeServer builds the records from
  MDP3 limits banding (template 50; exchange time TransactTime, TradingDate 0) and from the instrument's join or recovery
  snapshot (template 52; TradingDate from TradeDate). It does not use the definition's tags 1149/1148, which come from a
  file staged weekly. A side is sent only when it differs from the last one sent; repeats and older snapshots are
  dropped. The server row starts unbounded and lives in the same process, so it always matches. C# needs nothing more.
  A price too large for an int32 tick count is sent as no bound. The server half writes the bounds at P83's @140/@144.
  The CME side is CME commit 17312af on master (local, not deployed), with P79 status and implied matching. The HFT C++
  port of 94a8148 (P83, P84, P81's clip, the roll reasons) is 5ec1136 on the C++ main (not deployed). CME on 5ec1136,
  building P83 rows from the CME definition, is CME commit aff9fa7 (local, not deployed). These three deploy together (L20).
- **P73/P79, the status record.** The 2026-12-09 version's `IsTrading`, `IsQuoting` and action bytes @33-@37 were deleted on
  2026-12-12. Your status message must keep bytes 33-63 zero; the reason @38 may stay zero (none).
- **P75, reasons.** `EndOfSession` and `EndOfWeek` are renamed `SessionClose` and `WeekClose`; `SessionOpen` and
  `DailyStopLoss` are new; all sixteen values were renumbered into groups (strategy, market, calendar, scheduled events,
  risk). A row's bits now mean other reasons than in the 2026-12-09 numbering. On 2026-12-14 `RollIn` 16 and `RollOut` 17
  were appended (the roll); nothing else moved.
- **P83 (2026-12-14) supersedes the header offsets above:** port P73's band, P73's `IsImpliedMatching` and P74's
  `AssetClass` at P83's offsets, in the same deploy (L20 joins the P73/P79/P75 deploy).
- **Catalog only, nothing to port.** The catalog record's `Schedule` is deleted; `MatchRule` is a fixed 20-byte catalog
  field. (The catalog's `TickBands` array was removed on 2026-12-14; bands are per rule, P83.) A backtest's front month now comes from last-trade
  dates (`ServerSimulator.SetFrontMonths`); live keeps CME's lead-month list (P47). The two can differ in a contract's last
  days (accepted).

## 3. Deploy

- **One deploy for P73, P79, P75 and P83:** the C++ server, every C# process on the box (Calendar.exe too) and every desk package together, with fresh
  shared memory (remove the old `InstrumentHeaders`, `MessageEfficiency` and calendar regions under `/dev/shm`). Why each matters:
  - P73 moves six header fields 4 bytes, and the Mirror's layout hash does not see it (the header is still 128 bytes), so
    an old and a new end connect and misread each other (L18).
  - A new C# client throws on the old `TickType` 7, so the settlement must arrive as a `GenericTick`/`Settlement` from the
    same deploy (L18).
  - An old C# client gates CME's `PreCross`, `Cross` and `NewPriceIndication` (now 9, 10, 12) as "nothing allowed" and
    refuses orders in them (P79).
  - Every C# context maps `AlgoStates`, which an old server never creates or resets, and a reader on the other reason
    numbering names the reasons wrongly (L19).
  - P83 moves every field of the instrument row and adds the `TickBands` array; the layout hash does change here, so old
    and new Mirror ends refuse each other (L20).
- **Not lockstep:** P74, P76, P77, P80.
- **Already on the box (ILink3 session, 2026-12-13, its user's go):** CME core group 5 is renamed `Crypto` to `Livestock`
  (segment 71, channel 352; `Livestock.coregroup` and `Livestock.ratelimit`), taking effect at the next restart. Segment 71's
  gateways still need a route from the box (root). A C# strategy asking for `Crypto` now fails `GetCoreGroupId`.

## 4. Verification

- **C#:** Data, Provider, Simulator, Strategy, Testing, Widget, Mirror, Workspace, Calendar and Logging build. Scratch
  harnesses checked every record size and offset above; the CME rules row against the old status switch (64 of 64
  combinations); an old catalog file loading with `Schedule` ignored; and the front-month rule against the old catalog
  entries (322 of 322 futures). Nothing in this report has run in a simulation or live.
- **C++, to report back:**
  1. Your status message zeroes bytes 33-63.
  2. What you send today for CME's workup states (tag 326 = 201, 202): C# has no state for them.
  3. CME's numbers for tag 1174 `NoCancel`, `ResetStatistics`, `ImpliedMatchingON` and `ImpliedMatchingOFF`, from your MDP3
     schema (C# has only Databento's names).
  4. Tag 327 (halt reason): what you map it to, if anything; C# keeps Databento's `StatusReason` numbers @38.
  5. After the deploy, one CME session's generic ticks read by a C# client: types, sides and `Ticks` as above.
