# Spec

Normative model for the server, strategies, and workspaces. Code comments stay one line and point
here; the reasoning lives here.

## Strategies and clients

- A **strategy** is a book. Every strategy is backed by exactly one algo client — there is no
  strategy without an algo client, with one exception:
- **Strategy 0** is the reserved **ServerStrategy** (`OrderIdAllocator.ServerStrategyId`). It has no
  algo. Its client-id bit is pre-set at server startup so the allocator can never hand id 0 to a
  connecting client, and so the slot stays addressable (`ThrowIfClientIdOutOfRange`, RiskLayer's
  `StrategyIdNotAllocated`).
- A manual order's id says so (`OrderId.IsManual`), which is what `IsAlgoOrder()` keys on: no
  pause gate, no algo attribution.

## Strategy 0 — the ServerStrategy

- **It has no position rows of its own (since 2026-12-25).** Its book is what the firm holds beyond its strategies: the
  server's position in an instrument less every strategy's (`Context.GetBookQuantity`). Example: the server is +5, S1 +3
  and S2 +1, so the ServerStrategy is +1. A server workspace's order books to the server's own position, once
  (`OrderId.IsServerPosition`).
- **Why:** it used to be given a position wherever any client held one, a third row to fill, file and load for a book that
  is already the difference of two others. Its detached client socket, which existed only so that Logging filed that row,
  is gone too: its fills are in the server's audit and fills, named by `"Strategy":"<server name>"`.
- **Its price** is not kept: where a price is needed (the transfer dialog's Avg button) the firm's average price stands in.
- **Name reservation:** `ServerStrategyName` is the Strategies folder under the server's leaf name. No client may take that
  name (`AllocateClientId` refuses it, `ReservedClientName`), so `"Strategy"` in a record is never ambiguous.
  (`<serverName>_GUI<n>` workspaces are unaffected; only an exact leaf match is reserved.)

## Positions, orders and their ids (2026-12-25)

Any number of instruments, within fixed tables: until 2026-12-25 one server had 64 instrument ids (a `Bitset64`), and a
position was found by client id × instrument id. The design's ten points were agreed with the user one at a time between
2026-12-21 and 2026-12-24.

### Two pools of positions

- **Two kinds, two id ranges.** A *server position* is the firm's in one instrument, at `ServerPositionId`; a *strategy
  position* is one strategy's in one instrument, at `StrategyPositionId`. Ids are handed out in order, 0 upward, and mean
  one thing for one server run (kept for the week, below). Tables by `ServerPositionId`: `ServerPositionHeaders`,
  `ServerRiskLimits`, `ServerRiskLimitRequests`, `ServerWorkingRisks`. By `StrategyPositionId`: `StrategyPositionHeaders`,
  `StrategyRiskLimits`, `StrategyWorkingRisks`, `PositionOrderTargets`, `PositionOrderStates`, `AlgoStates`.
  `ServerPositionIdByInstrumentId` finds the server's; a client finds its own by reading the rows once as they appear
  (`ClientContext.GetPositionId`).
- **`PositionHeader` is two cache lines, one job each (128 bytes).** The first says which position it is:
  `StrategyPositionId` @4 (−1 on a server position), `ServerPositionId` @8, `InstrumentId` @12, `StrategyId` @16,
  `AlgoStatus` @17, `OrderRowStart` @20, `OrderRowCount` @24, `LegPositionIds` @28 (6 × int). It never changes after
  allocation but for a switch and, once, the order rows, so any process reads it without waiting for the core that books
  fills. The second is what a fill moves: `OrderId` @64, `ExchangeTimestamp` @72, `NicTimestamp` @80, `Quantity` @88,
  `QuantityTraded` @92, `AvgPrice` @96, `RealizedProfit` @104, `ExchangeFees` @112, `ClearingFees` @120.
  A row is allocated when its type byte says so (`IsAllocated`): the row's sequence is on a line fills move.
- **Who makes one.** `AllocatePosition` on the admin channel: a strategy asks for its own, a GUI for its principal's (and a
  server workspace for any strategy's whose order it cancels). The server makes a strategy position only for the strategy
  itself, and the server's own for either; a strategy workspace cannot make one, because that would fix the strategy's
  number of order rows for it. Every process asks, whether or not the row is there: from then on the server reads that
  client's channel in the CoreGroup, and Logging learns the ids' names from the reply.
- **A spread names its legs.** Its row holds its legs' position ids, in its instrument's leg order: strategy positions in a
  strategy's row, server positions in the server's. The legs are made first.
- **Capacities** are numbers in `ServerHeader`, fixed while the server runs: 16,384 known instruments (live, the CME
  server's config: 262,144), 16,384 in use, 8,192 strategy positions over all strategies, 8,192 server positions, 65,536
  algo order rows, 1,024 product groups, 64 clients: 54 MB in all, 28 of it positions and orders. A full table throws,
  naming the number to raise.
- **The week's file.** `<server>/Positions/<Sunday>.allocateposition` has one line per position made, with its ids and order
  rows, beside the week's client and instrument files. `Server.LoadAllocatedPositions` replays it at startup, ids as
  written, before `LoadPositions` (which stays: a new week's file is empty). Why: a process that outlives the server still
  maps order rows, and ids handed out in another order would point an old row at another position. A contract no longer
  listed leaves its ids unused for the week. In C# nothing calls these; the CME server does.
- **A strategy that comes back starts as a new one does.** `Server.ResetStrategyPositions`, just before the server
  admits its name again (`Server.IsClientReady`): on every position it holds, its switch (Stopped in realtime), behaviours,
  order slots and position order start over; quantity, price and profit stay. Until 2026-12-25 a strategy that crashed
  while Live came back Live, because its rows outlived it.
- **Verified** in a live-mode test (scratchpad `idtest`: a Realtime server, two strategies, a server and a strategy
  workspace, a remote desk over the Mirror, a stand-in exchange): outright, spread and manual fills, transfers, both
  switches, requests, close-out, a restart with the week's file and a new week without it. A day's ZC backtest, outright,
  spread and both together, gave the same 144,890, 1,492 and 144,701 client events as before the change, byte for byte.

### Order ids

`localArrayIndex 6 | positionId 18 | clientId 6 | isManual 1 | isServerPosition 1 | generation 32` (low to high).

- The strategy and the instrument are not in the id: its position's row says them (`Context.GetStrategyId`,
  `GetInstrumentId`; −1 for an id that names no position, such as another system's order).
- `IsAlgoOrder()` is "not manual". `ClientId` is always who sent it.
- **Generation** starts at the milliseconds since Sunday 00:00 UTC × 4 + 1 (`OrderIdAllocator.GetFirstGeneration`; 0 marks a
  template). A process started later in the week starts above every generation an earlier one used, unless that one created
  more than 4,000 orders a second on average. Ids can repeat from one week to the next.
- A **template** id (generation 0) names a sender and a position. Controls carry one (`ControlAlgoStatus`,
  `ControlRiskLimit`, `RiskLimitRequest`, and two in `ControlTransferPosition`), as `PositionOrderTarget` always did, so the
  CoreGroup thread never searches for the row.
- **An algo's new order always goes out on its sender's own position** (`Position.TryAllocateOrderId`), whatever id it was built
  from: only the slot and generation are new, the rest is the position's template. Without that, an id copied from another
  strategy's order is refused `StrategyIdIsWrong`, and the refusal stops the strategy whose position the id names: the wrong one.
- A spread's **leg fill** carries its order's id with the leg's position in it (`OrderId.NewLegOrderId`). `IsSameOrder`
  compares everything but the position. Its slot is the spread order's: a leg fill never names a leg's order row.
- CME iLink 3's `OrderRequestID` is the id's low 32 bits and a 31-bit counter; all ones means cancel everything. The
  reserved instrument id 16383 is gone.

### Order rows

- **A manual order's rows are its client's:** 64 per client id, in `ManualOrderTargets` and `ManualOrderStates`. **An algo
  order's are its position's:** a block in `AlgoOrderTargets` and `AlgoOrderStates`, from `OrderRowStart`.
- **How many** is the strategy's to say: `GetPosition(instrument, orderRowCount)`, 1 to 64, 8 unless asked. It is the most
  orders the position may have working at once, cancels in flight included. It is fixed for the week the first time the
  strategy asks; asking for more later throws. A spread's legs get as many as the spread, unless a leg has a position
  already, which keeps its own.
- **A position the server loads by itself has none** until its strategy first asks (`LoadPositions` asks for 0). Otherwise a
  position held over the weekend would come up with 8, and its strategy could never have more while it held it.
- **Too many.** `Algo.Target` and `TryTarget` throw when given more targets than the position has rows, naming the number to
  ask for. A create with no free slot is refused `CantAllocateClientOrderId`; `TryTarget` sees it first
  (`Position.HasFreeOrderSlot`).
- **A create writes only in its own position's block, and never over a live order** (`Server.OnOrderTarget`). A slot past the
  block is refused `ClientOrderIdIsWrong` (`RiskLayer.ValidatePosition`). A create refused for its row, because another order is live
  there or the row is not its sender's (`OrderRejected.OrderRowNotOwned`), writes nothing in it: the sender gets the reject alone,
  with no InFlight and no Done. Example: S1 has rows 0 to 7, S2 8 to 15 with a live order in 8; an id of S1's with slot 8 is
  row 8. Until this guard, S2's row became the refused order's: its fill threw `unknown clientOrderId` and was not booked, its
  cancel was refused, and its reservation stayed for good. The C# client cannot send such an id; one that builds ids by hand can.
- **Close-out** of a gone client is its manual block, then the block of each position it holds. `Server.CancelAlgoOrders`
  reads only the blocks a switch governs; `Context.EnumerateOrders` the manual rows and then each governed block.
- **The Mirror** reads the algo rows in use now or at its last pass (`AlgoState.IsOrderActive`), and of the tables above only
  the rows handed out. A desk's copy can keep a stale Done row; no widget shows one.
- **Cost** (scratchpad `hotold`/`hotnew`: a create, ack, amend, ack and fill through a real client and server on one thread,
  six alternating runs on a desktop, before → after): a client's create 182 → 156 ns and amend 158 → 142; the server reading
  them 259 → 257 and 186 → 190; the client reading the acks 98 → 111 and 77 → 89; a whole outright order 1,478 → 1,497, a
  whole spread order 2,025 → 2,062, both within the runs' spread. No allocation. An ack is slower because its row and its
  position are found through the position's first line.

### One ring per product group

- **The rule.** Every instrument of a product group (tag 1151's `SecurityGroup`: CL, HO and RB are one) shares one broadcast
  ring per exchange channel: `{server}_{ProductGroupRoot}_{MarketDataChannelId}_data`. Until 2026-12-25 each instrument had
  its own 2 MB ring, so the grains' 3,374 contracts would have needed 6.7 GB.
- **One writer.** A ring's writer is the thread that reads its channel. `InstrumentDefinition.MarketDataChannelId` (@36,
  stamped by the live feed's header, 0 in a backtest) is in the name because four CME groups span two channels.
- **A reader passes over** the messages of instruments its process did not subscribe.
- **Subscribing on a ring already being read** (`InstrumentFeed.Subscribe`): read it to its end, each message to its own
  book; copy the new instrument's book; read on, and copy again if one of the messages was the new instrument's. Tested with
  a writer going flat out: 30 contracts subscribed while 60 were written all ended with the server's books.
- **Not inside a market-data callback.** `Subscribe` throws while a pass runs (`ReadInstrumentData`, `RaiseChanged`). A callback is
  called for a message in the reader's one buffer; subscribing reads the ring on, over that message, and the feed then finishes
  the trade with another message's bytes (in the test, that crashed the strategy). In a book callback it can lose another
  contract's change. Ask for instruments at startup or from a timer; a roll belongs in a timer.
- **Length.** A reader never notices being lapped, so a ring must hold what a stalled reader can miss. Measured through the
  backtest's server, in ring bytes, the worst one second: ES 1.8 MB (Fed day 2026-10-28) and 1.6 MB (payrolls 2026-12-04),
  NQ 2.6 MB (payrolls), micros 0.8 MB. The ring is 16 MB: six seconds of NQ's worst.
- The feed reads at most 256 messages of a ring per pass (64 per instrument before).
- `ProductGroupId` is a `short`: `MessageEfficiency` has its own 1,024 rows, where CME has 817 groups.

### Records name their symbol and strategy

- Every audit, fill and position line begins `{"Symbol":"…","Strategy":"…",`: the ids in it mean something only in the run
  that wrote them. A client's position file adds `"ServerName"`. Until 2026-12-25 the symbol was the first member of
  `OrderHeader`, which a position row no longer has. Older lines are not read for their symbol, so the Audit widget shows
  the records since the change and the Fills widget "???" for the older ones.
- Logging's tap learns a position's names from the `AllocatePosition` replies that pass through it; the server posts each
  position it makes to its own audit. `ControlTransferPosition` also names the `"ToStrategy"`.
- **A reader takes the symbol from the line, never from an id** (`Widget.InstrumentsBySymbol`). The Fills widget used to look
  a saved fill's instrument id up in the running server, so after a restart an old fill could show another symbol.
- An id can come back in a later week, so `OwnOrderAudit` forgets an order when it ends.

## Workspaces (GUIs)

- **Any number of workspaces may share a principal** (the server, or one strategy), on any mix of machines: each is a
  client in its own right, named `<principal>_GUI<n>` (on a remote desk `<principal>_GUI<n>@<machine>`, see "Remote
  workspaces") with its own client id, order slots and folder, booking to the principal. `ManualClient.Open` takes the lowest free number from 0, skipping a name a live GUI holds
  (`AlreadyConnected`); a name whose previous GUI's orders are still being cancelled (`NotReady`) is asked again once a
  second (a new number would take another client id for the week), for up to 5 s: a cancel normally completes in
  milliseconds, so longer means the exchange cannot confirm it, and a GUI must still open; at most 8 per principal. Why the lowest free
  number and not a name unique per launch: under `Persistance` a name keeps its client id for the week, so per-launch names
  would use up the 64 ids; numbered names use only as many as the most GUIs ever open at once. Saved layouts live under
  the principal, so every number shares them.
- A **server workspace** sends every OrderTarget with `StrategyId = 0`. It points at the
  ServerStrategy. It sees ALL orders, ALL positions, ALL risk limits across every
  allocated instrument of every strategy, and its position view is the sum over all strategies.
  It can cancel any client's orders and amend any manual (non-algo) order (global order-id
  addressing); its creates always book to the server's own position (strategy 0, the ServerStrategy). An algo's orders are cancel-only from a GUI
  (see "Manual orders" below).
- A **strategy workspace** shadows one algo client. Its ManualClient has its own client id — its
  order targets allocate in its own id space — and books manual orders to the principal strategy.
  It lists every order **booked to that strategy**, whichever client sent it: the algo's, its own, a sibling GUI's, a
  remote desk's through the Mirror (`WorkspaceContext.EnumerateOrders` walks every slot, filtered by the order id's
  `StrategyId`). Listing by client instead (the algo's slots plus this GUI's) hid a sibling GUI's manual orders for the
  same strategy: the position moved on their fills, but this workspace could neither show nor cancel them. A server
  workspace lists every client's orders. The Audit Trail still reads only this GUI's own audit folder.
- Allocating an instrument from a GUI (InstrumentHeaders right-click) allocates it to the GUI
  client, which is what makes the server open the instrument's data feed; by the union invariant it
  also provisions strategy 0.
- **An order shows from the click.** The order walk (`OrderEnumerator`) finds a slot by its target row, which the GUI
  writes as it sends. Until the server's state row is about that order (a fresh slot has none; a reused one still holds
  the previous order), the walk shows `OrderState.NewInFlight(target)`, the same Active/InFlight state the server then
  writes; a Create refused before the server saw it has its target marked Done and is not shown. Once the server's row is
  the order's, that row decides, and Done is not shown. On a remote desk the target row is written by the ManualClient
  beside the server, so the order shows once that row returns (see "Remote workspaces").
- **Another client's order shows once the server has it.** The walk shows an unanswered order only for the workspace's
  own GUI client (`inFlightClientId`); another client's (the algo's, a sibling GUI's, a remote desk's) is listed from the
  server's first state row about it. Why: a cancel from this GUI travels its own channel, so it could reach the server
  ahead of the other client's Create and be dropped, leaving the order working while the operator thinks it cancelled. Its
  own orders need no such wait: its cancel follows its Create on the same channel. Hiding the order, rather than guarding
  each action (context menu, Cancel All, amend, ladder), means no widget can act on it too early. The cost: another
  client's order is invisible for the microseconds before the server reads it (longer in a paused simulation).
- **Every grid column sorts (2026-10-26).** A header click sorts its column, a second click reverses it. Each column names
  its key (`SortMemberPath`): the grids use compiled bindings, from which the DataGrid infers none. A column that shows
  formatted text sorts by the number behind it (prices by ticks or price, `AvgPrice`, `EfficiencyRatio`,
  `DurationSeconds`), since "10,000" sorts before "9,000" as text. The DataGrid finds the key by name (reflection), which
  AOT trimming strips, so `Workspace.csproj` roots the `Widget` assembly (`TrimmerRootAssembly`); before, no column sorted
  in a published desk Workspace (a sort by name left the rows as they were, without an error), though it did under the
  debugger. `Timestamp` implements `IComparable` because the grid compares cell values as objects. Avalonia has no
  unsorted state: a widget's own order (Orders by symbol and price, Fills newest first) returns when it is reopened. A row
  whose value changes in place keeps its place until the next click; added and removed rows land in order. Fills and the
  Audit Trail sort the rows loaded so far (older pages load as the grid scrolls).
- **Chart sessions (2026-10-24).** A chart's right-click menu has *Add Session* with a tick-box per `Session.AllWithHours`
  (every coded session but Perpetual, which is always open). A ticked session is shaded in its own pale colour across
  every panel, behind the series, from each open to its close (`Session.EnumerateOpenIntervals`: the session's time
  zone with its daylight saving, and its weekend close); the shading runs past the data to the session's next close, so the
  session open now shows. A saved layout keeps the ticked sessions by name. The hours are `Session`'s weekly schedule: no
  holidays or early closes, and most non-US sessions are coded 10:00-16:00 local as placeholders.
- **The ladder shows its instrument's trading status (2026-11-12).** A ladder's header is two rows: the instrument picker
  with the exchange's status for it (`InstrumentState.TradingStatus`) beside it, then the position and PnL beneath.
  The status is bold, and coloured as a traffic light: green `Open`, amber `Auction`, red `Halted`, gray `Closed` and
  `Unknown`. `Unknown` is shown as itself rather than hidden or read as closed, because an unstamped header and a closed
  market are different facts and only one of them is a bug. Why in the widget and not the frame's title bar: the phone
  hosts the widget without a `WidgetContainer`, so a title-bar status would never reach it. A ladder opens from the
  Widgets menu with no instrument and its picker already filled, as it does on the phone, as well as from an Instruments
  or Positions row's right-click, which hands it one. The refresh pass that already
  runs ten times a second reads the status byte and posts it with the position and PnL, so no timer, thread or channel is
  added; a pass that skips because the book row is unwritten skips the status too, which is right, since the whole widget
  is stale in that window.
- **Floating PnL sits beside PnL (ladder 2026-11-16, Positions 2026-11-17).** The ladder header's second row is three columns: `Pos:`,
  `PnL:` and `Flt:`. `PnL:` stays `Profit.Total` (floating plus realized); `Flt:` is `Profit.Floating`, the open position
  revalued at the mid, which is the figure a trader watches while a position is on and the one that moves with the book
  the ladder is already showing. Both come from the single `Position.ImpliedProfit` (see "Implied quote") the refresh pass already reads, so no row,
  timer or thread is added, and both are written by `Widgets.ShowProfit`, which is where every profit figure on the
  screen gets its two decimals and its colour. The position column
  is narrowed to `4*` against the money columns' `5*`: a position is a handful of digits where either money figure may run
  to a signed thousands number. Holding with no quote shows `NaN` in both money columns, unchanged and for the reason in
  "A flat position with no quote is worth zero, not NaN".
  The Positions title bar carries the same pair, as the sum down its own `Profit` and `Floating` columns: `PnL:` is every
  row's total added up and `Flt:` every row's floating, both from the one `WidgetPosition.Refresh` the pass already makes,
  so the widget walks its rows once and gains no read. One holding with no quote turns that column's total `NaN`, which
  `PnL:` has always done and is the same fact surfacing in the same place. Between them sits `Rlz:` (2026-11-20), the sum
  down the `Realized` column from the same pass, so the bar reads total, banked, open: `PnL:` is `Rlz:` plus `Flt:`.
  A missing quote does not turn `Rlz:` `NaN`, since a realized figure does not depend on one. The ladder header has no `Rlz:`.
  A spread's row is shown but left out of all three sums (2026-12-28): its legs' rows already hold its profit, so adding it
  counted the price profit twice.
- **DataGrid scrollbar (2026-11-27).** Every widget's grid takes its styles from one file, `Widget/DataGridStyles.axaml`:
  Avalonia's Fluent DataGrid styles plus one setter that keeps the rows out of the horizontal scrollbar's row
  (`PART_RowsPresenter` `Grid.RowSpan` 1, was 2). Why: the theme laid the rows over that row, so the bar covered the
  bottom 16 px of the rows; scrolled to the end, the last row sat under it. Tested off-screen on a 30-row grid
  scrolled to the end: the last row's bottom was 16 px under the bar's top before, and is now just above it. A grid
  with no horizontal bar loses nothing: that row is then 0 px high. A new grid widget includes this file, not the
  Fluent one.
- **DataGrid headers (2026-12-17).** The same file sets `DataGridSortIconMinWidth` to 0 and the header padding to
  12,0,12,0 (was 12,0,0,0). Why: the theme kept a 32 px slot for the sort arrow at the right of every header, sorted or
  not, which the user saw as dead space ("remove that dead space") and which cut names short (Risk Limit Requests'
  "MaxOrderQua…"). The right gap equals the left (the user: "make the dead space equal on the left and the right, where the
  left is the good reference"); a sorted column's arrow takes its own width inside them.
- **Menu icons (2026-12-30).** The menus' emoji (Create Order 📝, Open Ladder 🪜 and so on) are drawings, one per emoji, in
  `Widget/EmojiIcons.axaml`; `WidgetMenus.NewEmojiIcon` looks one up by its emoji. Why: they were text in a named emoji font,
  and the phone showed none of them, because Android gives its emoji font no name to ask for it by. A drawing needs no font, so
  a desk and a phone show the same icon. The drawings are Microsoft's Fluent Emoji, flat style (MIT licence, named in the
  file). An emoji with no drawing there shows no icon, so a new menu icon adds its drawing to the file.
- **IsFrontMonth column (2026-12-30, the user).** The InstrumentHeaders grid shows, after Contract, whether a future is its
  product's front month now (`FutureHeader.IsFrontMonth`); blank for any other type.
- **Alerts widget (2026-12-09).** `AlertsWidget` lists today's alerts (by UTC date, the day `AlertWriter` files them under),
  newest first by alert time. It reads `Alerts/<yyyy-MM-dd>.alert` in two folders: the principal's, which holds its algo's
  alerts, and this GUI's own `<principal>_GUI<n>`, which holds the GUI's own (a server raises none). Every second it reads
  what each file gained, at most 64 MB a pass, since a simulation's alert day reaches 2 GB. A file is indented JSON objects
  one after another, not one per line, so `LogReader` cannot frame it, and an alert still being written waits for the next
  pass. Each column is the text Logging wrote, so a renamed enum value (files hold the action `Amend`, now `Replace`) still
  shows. When a Logging is killed mid-alert, the next Logging on that day appends straight after the torn bytes (two files of
  2026-10-01). The widget skips the torn alert and goes on from the next `{` whose next line holds `"Header"` two spaces in.
- **Algos widget (2026-12-09).** `AlgoWidget` (menu "Algos", also on the phone) has one row per position the workspace's
  strategy holds, refreshed every 250 ms:
  - AlgoStatus: the risk switch on the position (Live, ReduceOnly, Stopped), as the Positions widget shows it.
  - Behaviours: `AlgoState.BehavioursString`, each behaviour the strategy's code has on, with its reasons (see "Algo
    behaviours"). Timestamp: when a reason last changed, to the millisecond; "—" never.
  - PositionOrder: the Send Order widget's Position-tab status line. Both call `Context.NewPositionOrderStatusText`.
  Each row is copied with `TryCopy`, so a row being written keeps its last value and nothing waits. A server workspace lists
  nothing: strategy 0 has no algo, which is also why its Send Order Position tab is disabled. Every column sizes to its
  content and the grid scrolls sideways, since behaviours with their reasons run long; the widget opens 1280 px wide.
  Rows grow to show an exception's whole stack trace. Not shown: a remote desk's stand-in alerts, which go to
  `<server>/LocalMirror`.

## A trade moves the book (2026-12-02)

The exchange sends a trade ahead of the book message that tells the same change. The book used to wait for that book
message: on the NQ day 2025-11-25 a traded level changed in the same read as its trade for 20.4% of traded prices, and
otherwise a median 11.6 µs later (90%: 35 µs). The book now takes a trade's lots off the moment the trade arrives, so a
strategy sees the level lowered then. Worked example, exchange 12:32:58.665_514_241: a sweep of ten ask levels arrives
at 12:32:58.666_083_449; the removals arrive at .666_104_322. The ten levels used to change at the second time, 20,873
ns late; they now change at the first.

- **A Trade** is one matching event in one packet: every price one aggressor traded at with the lots there, one level
  per price. So a Trade has one aggressor (`Direction`: +1 a buyer took asks, -1 a seller hit bids, 0 none), one
  exchange timestamp and one NIC timestamp. A matching event too big for one packet comes in two packets and is two
  Trades. Layout `[ TickHeader | Direction | LevelsCount | levels ]`, packed, 37 bytes plus 8 per level. The one-price
  64-byte Trade is gone; `TickType.Trade` keeps its value 0 and is no longer an `IsTick` record.
- **`MarketByPrice64.OnTrade`** is the one rule, used by the server and by every client: on the side the aggressor
  traded against, each traded price the book holds becomes its quantity less the traded lots, never below zero. A price
  the book does not hold is left out; a trade with no aggressor moves nothing; a trade older than the book is refused,
  as a book message is. It returns false when nothing changed.
- **The server** (`Server.OnTrade`) applies the trade to its own book under the row's lock, throws the levels' change
  away, and broadcasts only the trade.
- **A client** (`Client.OnTrade`) raises the instrument's `TradeChanged`, then applies the same trade to its own book
  with the same function and marks the book changed. No book message is sent for a trade: a client works the change out
  itself (the user's design, 2026-12-02; an earlier draft broadcast the trade and its change, one message more per
  trade).
- **The book message is still the truth.** The book message of the same exchange time states the levels' totals and is
  applied as it always was, so where a trade was bigger or smaller than what left the book the book message puts it
  right.
- **Tick history.** `TickHistoryWriter.WriteTrade` and `TickHistoryReader.ReadTrade` write and read the new Trade, its
  header and levels delta-coded as a book message's are. A Trade file written in the one-price form cannot be read by
  this code (it gives garbage records, then throws): such a file must be written again.
- **Merge order.** `Data.TickMerge` merges the file queues by `TickMergeKey`: exchange time, and at one exchange time a
  trade ahead of anything else. `DataSimulator.TryPeekNext` uses the same key (`TickMergeKey.FromTickHeader`), so the
  simulator's look-ahead names the event the merge hands out next.
- **The files a backtest opens are sorted by path.** Their order came from a hash map keyed by path, and .NET hashes a
  string differently in every process, so the order changed from run to run; it decides which of two files' records of
  one exchange time goes first. Found because the Trade-file backtest gave 159,236 or 159,486 lots from the same
  binary and files, by whether the Trade file happened to be opened before the book file.
- The simulator's side (one Trade per aggressor per recorded message, printed lots, the book message after a trade
  states every price the trade named) is in Simulator/spec.txt "A trade moves the book".

**Checked** on the full NQ Dec25 day 2025-11-25, with and without orders, order-file and Trade-file routes, and a
pick-off stress (2,523,218 traded prices):

- The server's book before each trade is what the simulator had published; after the book message that follows a trade
  the level is what the simulator means to show; no trade or book message is lost or out of order.
- A client's book equals the server's after every read (80,779,510 reads, 0 differ), and the book equals a
  book-messages-only book at the end of every exchange event (35,052,031 events, 0 differ; the stress has 1, a level 62
  prices from one book's best and 64 from the other's).
- The strategy called right after each trade alone, before any book message: 380,089 times without orders, 325,074
  with; every traded price is its old quantity less the traded lots and no other price changed.
- With both halves switched off the run is the untouched code's, to the last fill.
- All six orders the three files of a Trade-file backtest can be opened in give one result.

**Accepted:**

- **A level can step back up.** Bid 99621, exchange 06:25:58.483_226_907, 3 lots: the trade takes 3 (book shows 0), the
  first book message has removed only 2 by then and states 1, the next states 0. For 15,283 ns the book shows 1 where
  the answer is 0. 315 times that day (median 11 µs); before this change a level was behind its trade 329,479 times
  (median 14 µs).
- **A trade can be bigger or smaller than what leaves the book.** Of 414,450 traded prices in the recording the printed
  lots equal the removed lots in 98.83%; in 0.38% the trade is bigger, in 0.78% more is removed. The level is off by the
  difference from the trade until its book message.
- **A traded price the book does not hold is not lowered** (the 64-price book: a level 64 or more prices from the best).
- **Not tested live, not benchmarked.** The trade handlers allocate nothing (the levels' change is built on the stack).

## Own orders (2026-11-30)

A backtest replays the market as recorded, and on a day we traded live the recording holds our own live orders: the
simulated strategy queues behind its live self and is filled only by what the live one left. To reconcile a backtest
with live trading the simulator takes our own live orders out of an instrument's recorded MBO.
`DataSimulator.OwnOrderAuditDirectoryPaths` names the live strategies' folders, or a folder above several (their GUIs'
folders sit beside them and hold the manual orders). Left empty the feed is as recorded and nothing changes: the same
backtest gave the same 230 fills, each at the same time, price and quantity.

**Finding our orders** (`OwnOrderAudit`, `OwnOrderFilter`, at the clock's start). The tick history's PriorityId is
minted by the converter, not the exchange's order id, so an order is found by what it did: every exchange event of
ours in the audit trails (an ack, a cancel, a fill) carries the exchange timestamp of the MBO messages holding the
record it caused, to the nanosecond, and side, price and quantity pick the record.
- A new order is its Add, less what it traded on arrival. A cut at the same price is the Reduce of its id; any other
  replace is a Cancel and an Add; a cancel is the Cancel of its id; a fill is the Reduce or Cancel of its id.
- An order resting since before the scan is named by its Cancel's side, price and quantity. A fill whose order no
  trail acked (a manual order from a GUI whose trail is elsewhere) is named by its removal's side, price and quantity.
- Two prints can fill one order in one exchange event, which the recording then removes once: that removal covers both
  fills. Two fills alike in every field are two fills within one trail, and one fill when two trails hold it.
- The scan starts a day before the window, for the orders resting at its start; the audit is read a day earlier
  still, because a replace is told from a new order by the order's earlier ack.
- An event of ours with no record stops the run (`DataSimulator.NewOwnOrderFilter` throws): one of our orders would
  stay in the feed as the market's. So does a list of folders holding no audit file of the window.

**One exchange event** is every message with one exchange timestamp: one aggressor's doing. Its prints come first and
its removals after, usually in later messages (three in four of the events holding our fills), and now and then a
later message holds a print after the event's first removals (13 messages in 1,475,808 trade events of five products).

**What the simulator is given** (`OwnOrderFilter.Apply`, on the clock thread's own copy of each message). Our Adds,
Reduces and Cancels are gone. A print that filled our resting orders becomes an `OwnMakerTrade` carrying how many of
its lots did: a fill's lots belong to the prints they fell in, counting the event's removals at that price and the
prints' lots in the order they came. A print whose aggressor was our order becomes an `OwnTakerTrade`. Both kinds exist
in memory only, never in a file; a recorded `Trade` is never read for our lots.

**The rule** (user, 2026-11-30):
1. All our orders come out.
2. A print that filled our resting order is kept whole whenever another order rested at its price or better: that
   demand was there without us.
3. When our order was the best price on its side, `ExchangeSimulator.IsOwnInsideTradeKept` decides. True (the
   default): the print still fills simulated orders, as it filled us. False: our lots of it never happened (the print
   is cut by them, and dropped when nothing is left), which measures the fills we only got by being there.
- "The best price" is judged against the recorded best bid and ask from just before the exchange event
  (`InstrumentSimulator` notes them when the exchange timestamp changes), not at the moment our order is hit: by then
  a sweep has taken the levels above it and every fill would look inside. Alone at its price but behind better-priced
  orders is therefore not inside: the aggressor went through those first, and the print is kept.
- With the switch off, a sweep that went on to worse prices still fills a simulated order at our price, through its
  later prints. The switch removes only the fills where the aggressor stopped at our price: the pick-off case.
- A second aggressor with a later exchange timestamp, arriving after the first cleared the level above us, finds us
  the best price: the switch applies to it.
- A print of our own aggression fills nobody and prints nothing. It only gives back what the simulator's own taking
  masked on that side (`ReleaseMask`), as any recorded trade in that direction does.

**Queue counting** (`QueueManager`). A recorded print of Q lots is followed by Q lots of fill-removals, which a queue
skips because the print already took them. With our order gone the recording removes only Q less our lots, so the
queue skips that many (`_traded`). When the print took more of the market queue here than that (the simulated order
stood further back than the live one, or was smaller), those lots are still in the recording: `_tradedAhead`
remembers them, and removals ahead of our orders (by PriorityId against the first simulated order's) are skipped for
them, not taken off a second time. A removal behind our orders is never skipped for them.
- Worked example, bids at 100: A 2 lots, ours 1, B 3. A seller hits 4: A 2, ours 1, B 1. Without us the feed says
  print 4, then A -2 and B -1. A simulated lot where ours stood fills 1 and the 3 removals are skipped. A simulated
  lot at the back: the print takes A 2 and B 2, the 3 removals are skipped and 1 lot is remembered; when B later
  cancels the 2 the recording still shows, 1 comes off.
- A simulated order one tick better than the live one takes the live order's lot through the print and leaves no
  Ghost: the recording removes exactly what the simulated market queue gave up.

**Measured** (16 to 27 November 2026, all 3,376,051 of our order events found). Lots of our resting orders filled by
an aggressor's print, and of them the lots filled while we were the best price: MGC 2,496 / 91, MES 851 / 444,
MNQ 919 / 467, MBT 400 / 141, MNK 449 / 280. The MGC ladder on 2026-11-24 (live 248 fills, +1,374 ticks x lots at the
last mid): as recorded 230 fills, +864; our orders out and the switch on 246, +1,118; the switch off 244, +1,066.

**Accepted:**
- Prints with no aggressor (spread legs) fill nobody in the simulator, ours or not, so the live fills they gave us are
  not reproduced: 138 of gold's 2,634 maker lots, 108 of them on the roll day 2026-11-25.
- A print larger than the removals after it (it also traded with implied liquidity; 5.5% of gold's traded prices on
  2026-11-24) leaves a skip that takes the next removal at that price. That is as it was, and is not about our orders.
- The lots our own aggression took cannot be put back in the recorded book.
- An order of ours with no exchange event in the scan (resting untouched since more than a day before the window), or
  in no trail given, stays in the feed.
- A fill of an order no trail acked that shares its exchange event with another removal of the same side, price and
  quantity names the first of them.
- A queue keeps totals, not orders: the lots `_tradedAhead` remembers are squared by the next removal ahead of our
  orders, which may be another order's than the ones the print took. The lots ahead can then read too many, by no
  more than that, until those orders go.

## Pick-off (2026-11-28)

A backtest filled our resting orders only through what that instrument's own recorded data did. Quoting MNK (5 ticks
wide) one or two ticks inside, off NKD (2 ticks wide), we took every fill and were never hit by the fast takers who
live trade MNK the moment NKD moves: the backtest showed a profit that live trading does not. The simulator now models
that taker, per instrument, set up by the scenario:

- `InstrumentSimulator.ExchangeQuote` is raised when an instrument's recorded best bid or ask changes, at that event's
  exchange time. `SetPickOffFairValue(price)` tells another instrument's simulator what the taker values it at.
- The taker then trades against any of our orders `PickOffEdgeTicks` (default 1) or more through that fair value,
  strictly inside the recorded book (the recommended choice, taken when the user said implement without choosing,
  2026-11-28; at a recorded price the recorded trades already say whether takers came). It fills our orders only, and the trade print carries only what
  filled. It checks when the fair value moves, when the instrument's own book moves, and when an order of ours rests.
- The scenario's fair value is its own choice; for MNK off NKD it is NKD's mid (their mids matched: median 0 ticks).
- **Accepted:** the taker is instant, so our cancel never wins the race; it takes all our mispriced quantity.
- **Measured** on one day, quoting one tick inside a wide MNK book: +1,030 ticks x lots with the taker off, -972 with it
  on (2,653 of 3,180 lots picked off). Details in Simulator/spec.txt.

## Pro rata matching (2027-01-02)

Grains, SOFR and fed funds futures, the 2-year note and many calendar spreads do not fill a price first in, first out. The
simulator fills each contract by its own rule, the catalog's `MatchRule` (see "Match rule"); before, it filled every contract
FIFO. There is no switch (the user's): to see a contract filled FIFO, give its details a FIFO rule.

**CME's steps** (CME Client Systems Wiki, "CME Globex Matching Algorithm Steps" and "Supported Matching Algorithms", read
2026-12-31). An aggressor's lots at one price pass through the rule's steps in order; what a step does not give goes on.

| Rule | Steps |
|---|---|
| Fifo F, FifoLmm T on a future | FIFO |
| Allocation A (SR3) | top order, pro rata of 2 lots or more, FIFO |
| ProRata C (6S calendars) | pro rata, FIFO |
| Configurable K (ZC) | top order, FIFO percent, pro rata on the rest, leveling, FIFO |
| ThresholdProRata O, with LMM Q on a future | top order, pro rata, FIFO |
| FifoTopLmm S on a future | top order, FIFO |

- **Whole price taken:** an aggressor of the price's whole quantity or more fills everybody, whatever the rule.
- **Top order:** `TopPercent` of the lots, rounded down, to the order holding TOP, up to `TopMaximumLots` over its life.
- **Split (K):** the FIFO percent of what is left is rounded up; pro rata gets the rest.
- **Pro rata:** each order's working lots over the price's, times the lots to share, rounded down; below
  `ProRataMinimumLots` it is 0. The working lots are those left after the steps before.
- **Leveling (K):** the lots rounding left go one each to the orders pro rata gave nothing, the largest first, the older of
  two alike. Then FIFO.
- **Lead market makers:** CME says no future has one, so a future with an Lmm rule fills by its other steps.
- **No settings:** A and C then fill by the standard ones, and the run says so: pro rata of 2 lots or more, and for A a top
  order of 100%, which is SR3's row on CME's sheet, taken for the rest (0SR, TI3 and RP have none).

**What it cannot fill by stops the run** before the contract's first recorded message: `NotImplementedException` with the
contract, its `MatchType` and the reason, and exit code 1. Any contract the run has market data for counts, traded or only
watched. `MatchRules.GetNotImplemented` decides it: V or an algorithm it does not know; an option with a lead market maker's
step; K with no FIFO and no pro rata percent (GCT, HGT, SIT, 0ZQ and 6H among the futures); O, Q or S with every setting 0;
settings without a `MatchType`; and any rule but FIFO on a history without a market-by-order file, as price totals do not tell
order sizes. Unknown with no settings is a record written without a match rule: it fills FIFO, and the run says so.

Any backtest that fails while it starts now ends with exit code 1 (`DataSimulator.ClockStarted`). Before, it ended with 0 and
no fills, which a script takes for a result.

**Worked example, ZC** (top 100%, FIFO 40%, pro rata 60%, leveling). Bids at one price, oldest first: 10 lots (made the
price, so it holds TOP), 30, 100, 3, ours 20, 40. A seller hits 50.
1. Top order: 10 to the first. 40 left.
2. FIFO: 40% of 40 is 16, to the 30, which has 14 left. 24 left.
3. Pro rata on 24. Working lots: 14 + 100 + 3 + 20 + 40 = 177. The 14 gets 14 x 24 / 177 = 1.9, so 1; the 100 gets 13;
   the 3 gets 0.4, so 0; ours gets 20 x 24 / 177 = 2.7, so 2; the 40 gets 5. That is 21; 3 left.
4. Leveling: 1 to the 3-lot order, the only one given nothing. 2 left.
5. FIFO: 2 to the 30.
Ours fills 2. FIFO alone gives it 0: 140 lots are ahead of it.

**Our share from the recording.** A FIFO queue needs only the lots ahead, so it keeps the market as merged blobs. Shares go
by order size, so a contract with such a rule keeps every recorded order (`MatchRuleState.Orders`), and
`MatchRuleQueueManager`, which takes `QueueManager`'s place for it, holds each order at our price by itself, ours among them in
time order. A recorded print is shared among all of them (`MatchAllocator`), so the lots we get are lots the others do not.
- Each recorded order carries two numbers: the lots it has here and the lots the recording says it has.
- **Ghost** is where it has more here: its fill went to us. It is the sum over the orders and fades with the side's activity as
  on a FIFO contract, the youngest order's first. With `MaskMade` off there is none: the recording's removals apply, less what
  the trade already took here.
- Where it has fewer here, the trade took more from it than the recording did; its next removal is charged to that first.
- A print's removals are skipped within its own exchange event only: what is left of a print larger than its removals belongs
  to nobody.
- Masks, own orders, crosses and the pick-off call the same `OnTrade` as before. A cross is shared by the rule too.
- Queue position is still published in time order. On these contracts it is what the FIFO steps go by, not the whole share.

**Top order.** `TopOrder` holds it, one a side: the order that last improved that side while the contract is Open, ours or a
recorded one, of `TopMinimumLots` or more.
- A recorded order is judged against the best price from before its exchange event, so an order replaced at its own price or an
  iceberg's next lots take nothing; and against our own orders and Ghost, so with us at the better price it is not TOP.
- Ours is judged against the market's best, our other orders and the price it leaves. A replace to a larger size or a price
  that improves nothing loses TOP, a reduce keeps it.
- An improving order too small for TOP leaves it to the next one at that price that is large enough.
- Cancelled or filled, TOP passes to nobody. A close clears it. A run's first snapshot does not say who holds it.

**Measured on recorded data** (scratch, 2026-10-15). Real orders of other people, one alive at a time, were taken out of the
recording with "Own orders" and sent as ours at the same nanosecond; orders whose fill the recording leaves unclear were left out.

| Contract | Orders | Lots really filled | Wrong lots, FIFO | Wrong lots, its own rule |
|---|---|---|---|---|
| ZC Dec 2026 | 2,631 | 3,359 | 11.8% | 0.2% |
| ZS Nov 2026 | 5,131 | 4,308 | 5.3% | 0.1% |
| ZW Dec 2026 | 3,294 | 2,316 | 3.8% | 0.3% |
| ZT Dec 2026 | 12,076 | 22,465 | 11.5% | 0.4% |
| SR3 Mar 2027 | 4,053 | 28,823 | 14.2% | 0.2% |

- FIFO contracts are untouched: MNK and MNI (the Nikkei strategy), MES, GC and 6E give every book and fill as before, and GC
  runs as fast.
- 16 contracts and calendars with a rule of their own: 99% to 100% of their recorded trades are shared exactly as the exchange
  shared them, order by order.
- It proves the queue and the rule. It does not prove Ghost: how a maker whose fill went to us behaves is in no recording.

## Tick history lock (2026-11-27)

Backtests read the Databento tick history all day, and the daily update must append to the same files. Windows refuses
a writer while a reader holds a file, so the update failed product by product, and a backtest that started while a
file was being written died. Agreed with the Databento pipeline's session (`C:\Home\csharp\HFT\Databento`) and owned
by one class both sides use, `Data.TickHistoryLock`.

- **Per product folder, two empty files, held as open handles** (Windows releases them when a process dies; no
  stale flag): `Update.lock` is the gate, `Backtests.lock` the room. Both are made on first use and never deleted.
  `TickHistorySearch` lists only `*.zstd`, so they are invisible to it.
- **A backtest** (`DataSimulator.ClockStarted`) works out the files it will open. The folders holding at least one of
  them that is not ReadOnly are its locked set (a ReadOnly file is delisted and never written again). It takes them all
  or none (`TickHistoryLock.EnterBacktest`): for each folder the gate must be open and the room opens shared. On any
  refusal it lets go of the others, prints one line naming the folder, and retries every second, so it never waits
  holding a folder an updater waits for. A backtest of the past locks nothing and never waits.
- **When the clock stops** (`ClockStopped`, which `Clock.Start` raises in a `finally`, so also after a run that threw)
  the backtest stops its file workers (`TickQueueManager.Stop`, which returns once none is reading), closes every file
  and lets go of its folders. Before, nothing closed the files until the process exited, so a strategy left open with
  its Workspace blocked the update for as long as it stayed open. The queues' rings stay allocated, as before.
- **The updater**, per product: downloads with no lock; closes the gate (`TryCloseGate`); tries the room alone
  (`TryEnterUpdate`), and while backtests still hold it keeps the gate closed and moves on to other products; once in,
  writes renames, book, status and delists in one burst and disposes. The wait is bounded by the longest backtest that
  started before the gate closed.
- **The reader opens with `FileShare.Delete`**, so the update can rename a delisted file that a backtest of the past
  is reading (it holds no lock). A folder swap still needs every reader gone; the updater retries it.
- **The writer registers its exit action after it opens its file**: a file another process held used to throw at the
  open with the exit action already registered, which then failed at exit on a writer with no file.
- **Left as it is:** a backtest lists its files before it locks, so a rename by the update in those seconds makes it
  throw at start when it opens the old name (it never runs on wrong data); with the Databento side's net-rename change
  that only happens on a real CME maturity amendment. A backtest built before this change takes no lock; the updater's
  retry waits it out.
- **Tested 2026-11-27** on a scratch simulation reading a copy of one NKD contract's files (book file ReadOnly, status
  file writable, as on `Z:`), with a fake updater on `TickHistoryLock`: gate held 20 s as the backtest started, it
  printed its waiting line and began 1.8 s after the gate opened; while it ran the updater could not take the room
  and the writer's open was refused; once its clock stopped, process still alive, the updater took the room and the
  writer's open succeeded. With both files ReadOnly and the gate held 60 s, the backtest started at once and printed
  no waiting line. The protocol itself was proved earlier on the share with killed processes (a killed updater freed
  the waiting backtest in 0.4 s, a killed backtest freed the updater in 0.3 s).

## Backtest file reading and merge (2026-12-15)

A backtest reads each tick file on a background thread into that file's ring, and the clock thread merges the rings
into exchange-time order. Measured on one day of ES, NQ, MES and MNQ (2026-12-10, December contracts, 8 files, 3.0 GB
compressed, 199.5 M events), the clock thread is the limit, not the disk or decompression: the run needs about 9 MB/s
of file against at least 100 MB/s from one disk, and the heaviest file (MNQ) takes about 20 s of decompression on its
own thread in a run of several minutes. The merge was the largest single cost on the clock thread, about 700 ns an
event (about 140 s of a 340 s day).

- **One thread per file** (`Data.TickQueueManager`). Each file queue has its own thread, which tops its ring up and
  sleeps 1 ms while the ring is full, until the file ends or `Stop`. It replaced a pool of up to 16 workers sharing a
  semaphore and a locked list. A worker that found a ring full put it back at once and took the next, so the pool spun:
  about 4 cores per backtest (406% CPU), with the workers reading counters on the same cache lines the clock thread
  writes. Now 131%. A full ring needs nothing until the clock thread reads it, so the sleep costs nothing; it relies
  on `Sleep(1)` sleeping about 1 ms (LowLatency's timer resolution and its opt-out of the Windows 11 background
  throttling). A backtest over hundreds of files starts as many threads, nearly all asleep (accepted).
- **The merge scans an array** (`Data.TickMerge`). Each file queue sits in a small array with its front event's key;
  the earliest is found by a linear scan, on the clock thread only. It replaced `LockedPriorityQueue`, a seqlocked heap
  built for several writers, which had one. The order is unchanged: by `TickMergeKey` (exchange time, a trade first),
  and at an equal key the queue keyed first goes first, as the heap's insertion-order tie-break did. Since files are
  opened sorted by path (Simulator/spec.txt), a tie resolves the same way in every process. A queue that reaches the
  end of its file leaves the array by a swap with the last entry; the order never depends on the slot.
- `Tools/Collections/LockedArrayList.cs` had no other user and is deleted.
- **Measured (2026-12-15, the ES/NQ/MES/MNQ day, files cached):** the full backtest 236.5 and 258.5 s before, 141.1 and
  137.8 s after, run back to back, 179,630,058 book changes in all four. The merged event stream is identical byte for
  byte (199,461,254 events, 11.49 GB, one SHA-256 over every event in order, old heap and new scan). BenchmarkDotNet,
  2 M events from 8 pre-filled queues: 92.1 ns an event for the heap, 28.8 ns for the scan, no allocation.
- **Not changed, the next costs on the clock thread:** the exchange simulation (about 90 s of the day: building the
  book from orders, trades, queue positions), the strategy reading its data (30-55 s), the server publishing books
  (about 25 s); and every event passes through the clock loop twice, at its exchange time and at its NIC time.

## The era rule (algo tick consistency)

Position and order state are updated by separate messages (Fill, then OrderState), and in realtime
they can be applied on a different thread than the one running the algo. A tick therefore cannot
get an atomic snapshot of both — and no write ordering fixes that; it only picks which half is
stale. The two failure directions are not symmetric:

- actives/fills **fresher** than the position used for targets → the amend total
  (`working + filled`) comes out too large → **amend up, exposure grows**. Unsafe.
- position fresher than the actives used for amends → under-quote by the skew → amend down,
  corrected on the next tick. Safe.

**Rule: the actives an amend is built from must never be fresher than the position its targets came
from.** Implemented by `Algo.SnapshotActives()` — capture the actives at the top of the tick,
BEFORE reading position (`GetPositionQuantity()` bundles the ordering); `Target()` zippers against
the snapshot. Fills landing after the snapshot can only under-quote, and the in-flight remainder is
absorbed at the venue by In-Flight Mitigation, which is mandatory (IFM=Y hardcoded on every
cancel/replace). No alarm sits behind those two: a `Done` with `|QuantityFilled| > worst` would
apply a negative release silently (see Open items).

`Target()` / `TryTarget()` fall back to snapshotting on entry for un-migrated callers — era-unsafe
but identical to pre-snapshot behaviour. They consume the snapshot flag at the very top, before the
paused early return and before any validation throw, so a stale list can never be zippered by a
later call: a tick that returned early (paused) or threw (self-crossing targets, an unsupported
`TimeInForce`) leaves no snapshot behind, and the next call takes a fresh one.

The client's `RiskLayer` copy (see "Risk layer: one code, a server copy and a client copy") is not
part of the snapshot and needs no era handling. It moves only when this client's `ReadSocket` folds
a message, on the strategy thread between ticks, so it is constant for the length of a `Target`
call except for that call's own sends, which it counts as they are made. Its `Position` and its
reservations move in the same message (see "RiskLimit is config, WorkingRisk is the live
numbers"), so a fill is room-neutral there whenever it arrives.

### One strategy run per pass

`Client.ReadSocket()` is two phases. Phase 1 folds every queued message — fills, states, position
rows on the execution channels, then every delta on every subscribed instrument ring — into the
images and only marks which books and positions changed. Phase 2 raises `QuoteChanged` /
`MarketByPriceChanged` once per changed book and `PositionChanged` once per changed position, on
the final state. Strategies subscribe to those as before; a pass with three deltas on one book
raises `QuoteChanged` once, after all three, never on a state the next message in the same buffer
has already superseded. `QuoteChanged` compares the quote against the start of the pass, so a
quote that moves and moves back within one pass is not a change. Trades still fire per print
(`TradeChanged`), and `MarketByPriceDelta` still
fires per delta for consumers that need every one (ladders, queue tracking). Each instrument ring
is read at most 64 times per pass so a saturated feed cannot starve phase 2; the remainder is
picked up next pass, still coalesced. The server side does the same thing one hop up: the book
builder folds every packet the NIC has queued and publishes one tick per touched instrument.

### Cancel-pending orders are not free capacity

`Position.ActiveTargets` is the *expected future state*: an order whose cancel is sent (a Cancel
target, or an amend down to at most the filled quantity) is not in it, because its future is
"gone" and the zipper must never amend it. But it is not gone yet: the exchange holds it until it
acks, and the server's `RiskLayer` keeps its worst-case quantity reserved until the exchange
reports `Done`. Until 2026-09-09 the algo saw only the empty side, Phase 7 created a replacement,
and the server counted both — `PositionExceedsRiskLimit`, instrument paused. 2026-09-08
(SandP500_Testing on CME_NewRelease): RTY, NQ and NKD each did exactly that, ~400 µs after a
cancel-all, on the first quote back from a book clear.

**Rule: a cancel frees nothing until its `Done`, on the client as on the server.** The enumerator
hides an order as soon as its cancel is sent, and the client's own `RiskLayer` copy keeps that
order's worst case reserved in the client's `WorkingRisk` until the same `Done` that releases the
server's. A replacement therefore sees exactly the room the server will see: `TryTarget` clips it
to that room, and strict `Target` sends it as asked, so the client's own `ValidateOrder` refuses it
with `PositionExceedsRiskLimit` and the algo pauses. The same check covers an amend-up of a live
same-side order while another order's cancel is pending, which the old per-side lock did not.
(From 2026-09-09 to 2026-10-04 this was a lock instead: the enumerator reported
`IsPendingBuyCancel` / `IsPendingSellCancel` and Phase 7 created nothing on such a side. Both the
flags and the lock are gone; the reservation check replaces them exactly.)

The order is hidden even before the server has read its Create. Until then the state row still
holds the slot's previous order, so the cancel test uses `filled = 0` unless the state row is this
order (full `ClientOrderId`, generation included): the previous order's fills are not ours and must
not turn a fresh Create into a phantom cancel. (Before 2026-10-04 a cancel sent behind an unread
Create was still yielded as active, and the zipper could amend it again.) A rejected cancel
flips `targetRejected`, the order reappears as active, and Phase 5 re-cancels it.

Related: the server's `TargetIsActive` no-op check applies to Replace and Reduce only, never to
Cancel. A Cancel is built as
`working + filled` at the active's price, i.e. it equals the active's profile: the acked one once
the state row is current (`stateIsTruth`), otherwise the latest in-flight amend's own. With the check
applied to cancels every first cancel of an acked order was refused (69 of 69 on 2026-09-08) and
only the client's Seq+2 retry got through — one round trip later, on the next quote. The paused
branch's `CancelAllOrders` builds the same shape (`NewAmend(active, ticks, 0)`). It used to send
`Quantity = filled`, which for an unfilled order is 0 and has no side, so a cancel racing the last
fill came back `OrderNotFound | QuantityNotValid | SideNotValid` and re-paused the algo.

### In-Flight Mitigation is always on

Every iLink session this platform trades on runs with In-Flight Mitigation enabled, tag 9768 = 1,
and the whole order model assumes it. `OrderState.QuantityFilled` is cumulative over the life of the
order across every cancel/replace: a replace never restarts it, a fill after a replace adds to it,
and the server's `WriteOrderState` keeps the larger of the stored and reported values only as a guard
against a stale message, never to bridge a reset. Without IFM CME restarts `CumQty` at zero on each
non-IFM modification, the risk layer's `Done` release of `worst - QuantityFilled` would over-release
by everything filled before the replace, and the position ledger would lose those fills. The
simulator is IFM-like by construction. A C++ session that cannot get IFM must normalise `CumQty`
to cumulative in the adapter before the state reaches the server; it must never pass a reset through.

### Acceptance before trade: OrderRisk depends on it

**Contract: the exchange acknowledges an order or a replace before it reports any trade it
causes.** A marketable create arrives as `Acked` then its fills; a marketable amend arrives as
`Acked` with the new quantity then its fills; a remainder rests at the limit with no further
acknowledgement. As we understand iLink 3, the New or Modify execution report always precedes the
trade reports (still to be confirmed by CME, see "CME confirmations pending", item 3), and the
simulator honours it in `Enqueue`, which sends the `Acked` state before
`Take` trades. Any adapter that sits between a venue and the server must preserve this order and
must never coalesce an acceptance into a fill or a cancel; if a venue ever does, the adapter
synthesises the acceptance, the risk layer is not the place to cope.

The risk layer's arithmetic is built on the contract. `OnOrderState` has two branches. On `Acked`
it retires the pending target, records the acked quantity in `OrderRisk`, and applies the change in
worst case around that (`max(acked, max in flight)` before and after). On `Done` it releases what
remains, measured from the worst case `OrderRisk` itself holds (`GetAbsWorstOrderQuantity() -
|QuantityFilled|`), and zeroes the row. Only `Acked` retires an amend.

**Contract on the shape of a state.** Two rules follow from how `OnOrderState` reads a state, and an
adapter (C# or C++) must keep both:

- **A `Done` state never carries reason `Acked`.** The `Acked` branch is tested first, so a state
  that is both `Done` and `Acked` takes only the `Acked` branch: it never releases the rest and never
  zeroes the `OrderRisk` row, and the reservation leaks. A terminal state carries a terminal reason.
- **Every state carries the order's own signed profile, terminal states included** (the FIX shape).
  Both branches take the release side from `OrderProfile.Side` (`Buy ? 1 : -1`), and `Side` is the
  sign of the quantity, so a `Done` or `Acked` carrying a zero-quantity profile would be released on
  the short side.

What a violation costs changed on 2026-10-04. Before, the acked quantity came from the message, so
a fill carrying a quantity the server had not seen acknowledged leaked the difference into the
working aggregates for good. Now the acked quantity lives in `OrderRisk`, so an ack that rides
inside a Fill or a Done is simply not seen: that target stays in flight, its worst case stays
reserved (over-reserving, and holding one of the 29 in-flight slots) until `Done`, and `Done`
releases exactly what the order holds. The sum of every delta applied for an order is zero whenever
the fills this `RiskLayer` saw sum to the `Done`'s `QuantityFilled`, acked or not. The contract still
matters, for timely release: without the `Acked` a reservation shrinks only at `Done`. Whether CME
can ever send an amend acknowledged only inside a fill is one of the open CME confirmations (it
does not happen on CME as we understand it, nor in the simulator).

That was not hypothetical. Until 2026-09-22 the simulator matched first and acknowledged only the
remainder, so a marketable amend that filled on arrival produced a `Fill` with the new quantity and
no `Acked` at all. Over one simulated day of `Make`'s ladder that was 1,316 orders, twelve of which
leaked, enough to leave 10 long and 20 short reserved with nothing working. The fix was in the
simulator, not the risk layer. A variant that reconciled on any quantity change regardless of
reason was tried and reverted: it was correct, but it hid the sequence violation instead of
surfacing it, and it made the code say something other than the rule.

**The check.** A fill whose quantity differs from the last acknowledged quantity is a contract
violation. The per-order ledger replay from the client's audit reports both that count and any
order whose reserve and release do not net to zero; run it on every simulated day that touches the
order path, and expect zero of each.

### OrderRisk: in-flight quantities are a scanned array, not a bitset

Per order slot each `RiskLayer` (the server's, and each client's for its own orders) reserves the
largest quantity that could end up working: the acked quantity or any unacked amend, whichever is
bigger (`OrderRisk.GetAbsWorstOrderQuantity()`). Amends
are pipelined, so the unacked set is a multiset — the same quantity at two prices is two entries
and one ack retires one of them. Until 2026-09-09 that multiset was a `Bitset64` over quantities
plus 56 byte counters, which is the only reason order quantity was capped at 55: the cap was the
64-byte budget, not a risk decision.

It is now a count (@0), a cached max (@2), the last acked quantity (@4, 0 until the first ack) and
29 `ushort` entries (@6..63) in the same 64 bytes. The worst case is `max(acked, max in flight)`.
`Ack` removes one matching entry and records the acked quantity; `Reject` only removes. Holding the
acked quantity in the row (since 2026-10-04; it used to be passed in from the `OrderState` row)
makes each `RiskLayer` copy self-contained: the client computes worst from the acks it applied
itself, not from a shared state row it reads at a different time and that may still hold the slot's
previous order. One entry was given up to keep 64 bytes. Add appends and raises the max; remove
scans for one matching entry, swap-removes it, and rescans for the max only when the max itself
left. The scan is fine because the in-flight count on one order is one to three in practice (a
same-profile amend is refused while one is active, an order with a cancel sent is never amended
again) and the worst case is a 29-entry scan. Measured against the bitset over 1M
order lifecycles it is within 1 ns per lifecycle. Every SIMD layout tried was 2× slower: a 2-byte
lane store followed by the 64-byte reload `RiskLayer` makes right after every `TryAdd`/`Ack`
defeats store forwarding, and the horizontal max ran on every query. A pessimistic high-water mark
is faster still but over-reserves during pipelined amend-downs and collapses on a stray ack — the
multiset's tolerance for an ack it never reserved is deliberate and kept.

Limits: quantity 1..65535 (`QuantityNotValid` outside), 29 in-flight targets per order
(`OrderRisk.IsFull`; `TooManyActiveTargets` on the 30th). What happens at the cap is in "The
29-amend cap". `RiskLimit.MaxOrderQuantity` remains the operative per-order bound; `Algo.NewAmend`
still clamps to `OrderRisk.MaxOrderQuantity`. The differential test against a plain list, re-derived
for the acked field and the 29-entry cap, is in `cpp_alignment.md` §6 and
`cpp_alignment_report_2026-10-04.md` §6.2; it supersedes §6 of
`cpp_alignment_report_2026-09-10_orderrisk.md` and its op counts.

### Order rate limit: the one limit whose default is the exchange's own number

CME Globex throttles order entry per session and publishes two lines: messages other than cancels
are rejected past the first and the session is terminated past the second, at 500 and 750. Cancels
are counted separately with their own, higher, pair. We deliberately do not split the buckets: one
combined window sized at the tighter line can never breach either. A cancel, or a Reduce verified
against the order's current state (`OrderProfile.IsReduceOf` the server's `OrderState` profile:
same price and side, less quantity), is counted in that window but never refused by it
(`SendOrder` rather than `TrySendOrder`): both only take risk off, and a throttle that holds one
back turns a pause into a book of orders nobody is watching, which is what the first test on a new
CME release did with the limit set to 10. A Reduce that cannot be verified — one queued behind an
unacked Replace, so the state row still shows the pre-Replace profile — is throttled like any
Replace, so mislabelling an amend as a Reduce cannot skip the throttle. So what the combined window
costs is create and replace throughput while cancels and reduces are flying, which is the right
thing to give up. The throttle is server-only: the client's `RiskLayer` copy does not run it, so
`TryTarget` cannot see it (see Accepted residuals).

CME's page does not settle whether the window is one second or three. The application section reads
like a count within an interval, while the mass quote and admin sections say MPS. Three seconds is
the stricter of the two readings, so a production file should say 3 seconds and sit under the
reject line rather than on it. That is safe under either reading, and only loosening it needs an
answer from the GCC.

The number lives in a file, not in code, because New Release, Certification and Production publish
different limits and the server directory is the environment:
`S:\Servers\Realtime\CME_NewRelease\RateLimits\SandP500.ratelimit` holds one static JSON `RateLimit`,
the whole file, read when the server context loads the CoreGroup's file; the defaults without one are
those of `.risklimit`. One file per CoreGroup, named by the CoreGroup's name, since a
CoreGroup maps to an iLink session and that is the scope CME throttles. With no file the default is
the same as every other limit: `GetMaxLimits` in simulation and `GetMinLimits` in realtime, so a
production server nobody configured refuses every create, replace and unverifiable reduce with
`TooManyOrdersPerSecond`,
the same refusal an unset risk limit gives, until the operator writes the real number for that
environment. `GetMaxLimits` is `int.MaxValue` in a 1 second window, which leaves only the burst cap
below, 255 sends in one 32 ms bucket. The ring is not persisted: it is a few seconds of state and is
rebuilt empty on load.

The window is `RollingRateLimit`, 64 bytes, so that it can sit in a shared array and the GUI can show
CoreGroup, Duration, Limit and Count from another process. The id is `RateLimit.RateLimitId`, generic
on purpose: the risk layer happens to key it by CoreGroup, the struct does not know that. The array is
`Context._rateLimits`, one row per CoreGroup, server-written like `_riskLimits` and reached through
`GetRateLimit`; it is named for the rate limit rather than the rolling model because another model
could occupy the same 64-byte row later, cast by the caller. The server writes the file's `RateLimit`
into the row when it loads the CoreGroup; the risk layer takes the row by ref with no seq bump (unlike
the working-risk aggregates, which live on the seq-bumped `WorkingRisk` row). Count is not
state and must not be
published as a number: it is a function of the ring and of the reader's clock, and a published
integer freezes the moment the algo stops sending. So the ring itself is what is shared, and every
reader derives Count at its own `Clock.Now` with `GetCount`, which mutates nothing.

To fit 64 bytes the exact timestamps are replaced by 32 byte-sized buckets. The trap in any bucketed
count is that it under-states: the newest bucket is only partly elapsed, so N buckets of width
Duration/N cover less than Duration and a message can drop out of the sum while still inside the
true window. That is the unsafe direction for a throttle. The buckets are therefore Duration/31 wide,
so the 32 of them span one bucket more than Duration and the count covers a superset of the window.
It can over-state by at most one bucket, about 97ms of a 3 second window, and never under-state.
A bucket refuses at 255 rather than wrapping, which makes 255 messages in one bucket the burst limit.
`Total` carries the sum of the buckets incrementally, so a send is one compare against it and never
loops; a reader starts from `Total` and subtracts only the buckets that expired since the writer last
rolled, usually none. Summing the 32 bytes was 16 ns and was the entire cost of a send.
The property that matters, that no true window ever contains more than Limit admitted messages, is
what the test checks; the over-count is the price of the 64 bytes.

### CoreGroups are named by the server, not by an enum

A CoreGroup is an execution channel, a server thread and, on CME, an iLink session. Its id is a
small integer everywhere: `InstrumentState.CoreGroupId`, the socket channel index, the audit
channel, the `RateLimits` row. Its name used to be a `CoreGroupId` enum in Data, which meant the
platform knew CME's grouping (S&P 500, Equity, Forex, Crypto) and nothing else's. A Eurex, NYSE or
Binance server has its own natural split, so the name is now data the server publishes: the
`CoreGroups` shared array, one `CoreGroup` row per id, loaded by the server context when it opens
for write from `<server>/CoreGroups/<CoreGroupName>.coregroup`, one static JSON `CoreGroup` per
file. Static, whole-file JSON rather than the appended-line form of `.risklimit`: a CoreGroup, like
a rate limit, is never amended at runtime, so there is no last line to win. The row carries the name and the
cores the group's threads pin to (`ServerCoreId`, `MarketDataCoreId`, `StrategyCoreId`,
`ReservedCoreId`), chosen for the machine the server is on. `ServerHeader.CoreGroupIds` still says
which ids exist, because channels and threads are built from it before the context exists; a file
whose id is not in it fails the load loudly. Each group's rate limit is read right after its row,
by name, which is why the name has to exist first.

Each server keeps its own enum for its own groups, as a convenience for naming them, and the enum
stays on that server's side: a CME server files the four CME groups, a NYSE server its stock groups,
and the C# simulator seeds one file called `Simulation` if none exists. Clients choose a group by
name. `Scenario.CoreGroupName` is a string; after connecting, the scenario looks the name up in the
server's array, which throws if no such group exists, and pins its strategy thread to that row's
`StrategyCoreId`. The Testing scenario keeps a `CMECoreGroupId` enum only because it is a CME
strategy and prompts for one of CME's groups. The GUI shows a rate limit's CoreGroup by looking its
id up in the same array.

### The ring's channel layout is constant (2026-11-07)

Every client ring has eight channels per direction, one per possible CoreGroupId (0 admin, 1 to 7 execution), each one
hugepage (`SocketChannel.ChannelLength`), whether the server has that group or not: `SocketChannel.ChannelLengths`, the same
array for every socket on every server (the audit and ServerStrategy sockets, a strategy's, a GUI's, a Mirror stand-in's).
Until then the array was built from the server's `CoreGroupIds`, highest set bit plus one, by whoever mapped the ring: the
client from the header it read before connecting, the server and Logging from the header the client sent at its first
attach, which the week's `Clients` file replayed at every restart. Adding a group mid-week (Metals, 2026-11-06) made the two
differ: a reconnecting client built six channels per direction over a ring the server and Logging held as five, so its
sixth channel, the new group's requests, was the server's first reply channel (written by both, read by neither), every
reply it read was one channel off, and nothing reported it: the server answers a known name before it reads the request's
lengths (`AllocateClientId`), and `Memory.CreateOrOpenShared` grew the file silently. With a constant layout there is nothing
to compute, so no two mappers can differ, and a new group changes no ring: the server reads a client's channel for a group
once that client allocates in it (`_clientIdsByCoreGroupId`), the client drains the channels of its own instruments' groups
(`Client._coreGroupIds`), and Logging walks all eight (a channel nobody writes costs one header read per pass). A ring is
32 MB (was 20 or 24); the box has over 3,000 free hugepages. A region built by another build is refused, not grown:
`Memory.CreateOrOpenShared` throws on an existing file of another length, naming both and the cure (stop every process that
maps it, delete the file). Transition: one stop of everything that maps the rings (GUIs and strategies, the Mirror, Logging,
the server), delete the rings under `/dev/hugepages`, move the week's `Clients` file aside, start again; never again for a
group added later. Why not compare and rebuild on re-attach: a ring's layout cannot change under Logging, which keeps the tap
it built at the first announcement (`OnDirectSubscribed` refuses a second), and a rebuild would drop the writes Persistance
exists to keep.

### Risk-limit edits are requests; the CoreGroup thread owns the row

There are two levels of limit, both `RiskLimit` rows the server owns: the firm's, one per server position
in `ServerRiskLimits`, and each strategy's, one per strategy position in `StrategyRiskLimits`
(see "Two levels of risk limit"). The request names the row by its position (`ControlRiskLimit.OrderId`).

A `RiskLimit` row (28 bytes) is operator config only: `MaxOrderQuantity`, `MaxPositionQuantity`,
`MaxFillsPerSession` and the edit `Timestamp`. The risk layer's live numbers are on a separate `WorkingRisk` row (see
"RiskLimit is config, WorkingRisk is the live numbers"). Until 2026-09-10 the GUI edited by sending
the whole row back on the admin channel, and the admin thread wrote it whole while the CoreGroup
thread was reserving and releasing in the same row (the aggregates sat on `RiskLimit` then);
copying the live aggregates across before the write only shrank the window in which an edit rewound
a reservation. Since 2026-10-04 the aggregates are not on the row at all, so an edit cannot touch a
reservation.

**Rule: a client sends `ControlRiskLimit` (config fields only) on the instrument's execution
channel, and only the CoreGroup thread writes the row.** `ReadExecution` applies the request in
place under the row's seq bump and stamps `Timestamp`. The server never writes `.risklimit` files: it posts the row to
its audit channel and the logging server appends it through the same path helper the server reads
back at allocation. A crash between the post and the append can lose that one line — the row in
shared memory is the truth while the server is up, and the logging server flushes its writers
after every batch it drains, so the window is one poll pass (100 ms live). A `.risklimit` line now has no
`WorstLong/ShortWorkingQuantity` properties; older lines that carry them (or the removed
`StrategyId`) still parse, because unknown JSON members are skipped.

Lowering a limit takes effect on the next check, on both sides. Past the limit `ValidateOrder`
still lets an order keep its worst (a cut always passes), so working orders are never forced off by
an edit; `TryTarget` cuts an order back within the new limit the next time it reduces or reprices
it (an order the zipper keeps as is is never clipped). Both rows live in shared memory, so a
strategy sees an edit of its own limit as soon as the server writes it. A limit lowered between
a client's check and the server's read of the order can refuse that order at the server and pause
the algo (accepted; see Accepted residuals).

`ControlAlgoStatus` follows the same rule: it travels on the instrument's execution channel and
`ReadExecution` applies it, so the local position row's status has the same single writer as its
fills. The admin thread's only remaining row writes are a new position's, before anyone can find it
(see "A position has one writer"). One consequence for GUIs: the
server polls a client's execution channel only for CoreGroups that client has allocated in, so a
workspace allocates the instrument to its manual client before sending a control for it.

### Algo stop: two switches, the strategy's and the server's master (2026-10-15)

The switch's off position was named `Paused` until 2026-12-07 and is `Stopped` now (value 0 unchanged; `AlgoStatusJsonConverter` still reads "Paused" in older records and from the C++ server until it ports P67), so that "paused" is free for an algo's own gates. Older sections that say an algo "pauses" mean its switch is set to Stopped.

An algo may trade an instrument only while neither of two switches is Stopped: its strategy's own (`AlgoStatus` on the strategy's
row in `StrategyPositionHeaders`) and the server's master for that instrument (`AlgoStatus` on the server row in
`ServerPositionHeaders`). `Context.CanAlgoTrade(strategyPositionId)` is the one check; the algo (`Position.CanAlgoTrade`
in `Algo.Target`), the client's risk copy and the server's risk copy all use it, so a stopped algo sends nothing, and an
order that races a stop is refused `AlgoIsStopped` at the server.
- **An outright and a spread each have their own switches (the user's, 2026-12-29).** A mixed strategy runs separate algos on its outrights and its
  spreads, and a failed order of one must not stop the others. So a refused spread order stops the spread alone, not its legs or its other spreads;
  a refused March order stops March alone. For one day (P101, 2026-12-28) a spread's status was the strictest of its legs' and stopping it stopped them.
  - Accepted: stopping March by hand leaves Mar/May trading March until it is stopped too. Stop All names every row and stops everything.
  - The same for the server's master: March's stops March in every strategy, Mar/May's stops Mar/May.
  - A spread's order asks its own two switches and never a leg's. Its position limits and its reduce-only room are still its legs'.
  - **The one exception is a fill that cannot be right** (see "A fill after its order ended"): it makes the position wrong in each contract it trades, so
    `Server.StopAlgosSharingLeg` stops every position of that book that shares a contract with it.
- **Reduce only (2026-12-07).** A switch can also be `ReduceOnly` (2): the algo keeps trading, but an algo order is accepted only
  if, with every working lot on its side filled, the position it is checked against moves toward flat and no further: a buy's
  room is `max(-Position, 0) - WorstWorkingLongQuantity`, a sell's `max(Position, 0) + WorstWorkingShortQuantity`, per leg as
  the position room is (`RiskRoom.Reduce` in `RiskLayer.GetAbsAllowedOrderQuantity`). It is a risk switch, owned by the risk
  layers, and separate from anything an algo decides for itself.
  - Each risk layer checks the position it holds: a client's is its strategy's own, so either switch makes it reduce that;
    the server's is the firm's, so only the master makes the server refuse what would grow the firm's position. A strategy's
    own reduce-only is therefore checked by its client only, as its own risk limit is.
  - `TryTarget` clips an algo's orders to the room, so an algo quotes only the reducing side, down to flat, with no algo code.
  - **On a spread it reads the legs' positions, never the spread's**, and every leg must move toward flat and not through it (the user's, 2026-12-29).
    Example: March +1, May -5: selling 1 Mar/May gives 0 and -4 and is sent; selling 2 gives -1 and -3 and is cut to 1, as the second lot only turns March over.
    March +3, May 0: selling 1 is refused, as it opens May. Lots already working count as filled.
    A refusal is `PositionNotReduced` (48), discarded like `AlgoIsStopped`: it never stops the algo.
    A new order is clipped with its real ids: `Algo.NewOrder` starts from `Position.NewOrderId`, because the clip finds the
    strategy's switch from the position. Until 2026-12-14 a new order went to the clip with
    0/0, read as the ServerStrategy, so the clip skipped the room; the client then refused the order `PositionNotReduced`,
    discarded, on every pass, and after the switch's cancels a reduce-only algo sent nothing at all.
  - Turning a switch to ReduceOnly cancels the algo orders it governs at once, as a Stop does (`Server.CancelAlgoOrders`):
    a working order could otherwise still grow the position. The algo sends again what the room allows on its next tick.
  - Manual orders are never checked: they are how an operator gets out. The Positions widget sets it per row, for the rows
    selected with Ctrl or Shift (right-click one of them: "Stop 3 Algos" and so on, since 2026-12-17), or for all rows (▼,
    beside ▶ and ■, Unicode from `AlgoStatusIcons` so the title bar and every menu show the same symbols). The title-bar buttons
    stay All: a click on a row also selects it, and Stop must stop everything every time. At startup a strategy's switch is
    Stopped in realtime and the master Live, whatever the file says.
- A strategy workspace's Stop/Resume turns its strategy's switch, as before. A server workspace's turns the master: its
  control names the server's position. Stop All in a server workspace stops every algo.
- The master is a kill switch: Live at every start, whatever its file says (`ServerContext.AllocateServerPosition`). Its
  changes go on record as a fill's server row does, on the audit channel to `<server>/Positions`.
- A user's Stop (the control, from either workspace) also cancels at once, on the server, the working algo orders it
  stops: every strategy's on the instrument for the master, that strategy's for its own switch (`Server.CancelAlgoOrders`,
  2026-10-20). Algo orders only: a manual order, a GUI's booked to a strategy or the
  ServerStrategy's, is never cancelled. The cancel is numbered as a GUI's cancel of an algo order is
  (`OrderTarget.s_foreignCancelSeqJump`, see "Manual orders"), so the algo's own cancel on its next tick, or a racing
  amend, finds the order gone and is discarded (`StateIsDone`); a Create still unread is refused `AlgoIsStopped`. A stop after an algo
  order's reject cancels nothing: the algo cancels its own on its next tick, as before. Without this a quiet or stuck
  algo's orders kept working until its next tick.
- A refusal for `AlgoIsStopped` alone is discarded (`OrderRejected.IsDiscarded`), so it never auto-stops the strategy:
  turning the master off and on leaves every strategy's own switch as it was.
- Every context maps `ServerPositionHeaders` (read-only in a client).
- Cost: one more byte read per algo decision and per algo order check. The server rewrites the row on every fill of the
  instrument, so a client reading it each tick costs that fill's write a cache-line transfer (measured on the CME box at
  about +330 ns on the first write after a read); a Local Mirror already reads every row each pass. If it shows in fill
  latency, the master moves to a row the server rarely writes.

### Two levels of risk limit: the firm's and each strategy's (2026-10-15)

Each `RiskLayer` checks one limit, its context's own, through the same `Context.GetRiskLimit(instrumentId)`:

| Where | Exposure (`WorkingRisk`) | Limit (`RiskLimit`) |
|---|---|---|
| Server | every order on the instrument, firm-wide | the firm's, `ServerRiskLimits[serverPositionId]` |
| Strategy process | its own algo orders | its own, `StrategyRiskLimits[strategyPositionId]` |

So the firm's limit is the master: a strategy works within its own limit, and the server refuses whatever would take the
firm past the firm's. Example: firm limit 10, strategy X's 4, strategy Y's 8. X asks for 5 and its clip sends 4; Y then
asks for 8, which passes its own check (8 <= 8), and the server refuses it (4 + 8 > 10), which pauses Y.
- **Manual orders get only the firm's limit.** A client checks only its own algo orders (see "Why the client keeps its
  own copy"), and the server checks only the firm's. Strategy 0 (the ServerStrategy) has no strategy limit: its orders are
  manual, and its edits address the firm's row.
- **No cross reads.** A strategy never reads the firm's exposure (the server writes it on every order, so reading it would
  cost the server a cache-line transfer per write), and the server never reads a strategy's. Declined 2026-10-15: clipping
  a strategy to the firm's room as well, and the server checking strategy limits (which would cover manual orders booked
  to a strategy, at an estimated +5–10 ns per order).
- **The server owns every row.** `ServerContext.AllocateInstrument` loads the firm's row from `<server>/RiskLimits`;
  `AllocateInstrument(clientId, instrumentId)` loads the strategy's from `<strategy>/RiskLimits` (`RiskLimit.FromFile`:
  with no file, Max limits in a simulation and Min in realtime, as the firm's). A GUI client gets a row too; it is never
  read.
- **A backtest strategy sets its own limits** (2026-12-14). With Max limits `TryTarget` clips nothing, so a strategy
  that relies on the clip calls `Strategy.SetRiskLimit(instrument, maxOrderQuantity, maxPositionQuantity, maxFillsPerSession)` after it gets
  the instrument's position (the allocation seeds the row from the file, which would overwrite an earlier call). In a
  simulation it writes the strategy's own row in place, before the clock starts, with no record (a backtest leaves no
  `.risklimit` file behind); live it does nothing, the limits being the operator's files. The one exception to "only the
  CoreGroup thread writes the row": nothing else runs yet. It replaced `Scenario.SetRiskLimit`, which wrote the firm's
  row, so the strategy's own clip never saw the limit; the firm's row stays Max in a backtest. Checked 2026-12-14 in a
  scratch backtest of `TemplateStrategy1` (ZC Mar27, 2026-11-02 to 11-04): a ladder of 3 under a limit of 1 traded 433
  lots and never held more than 1, with no reject.
  `maxFillsPerSession` was added 2026-12-30 (the user's; left out, there is no fills limit). It stops a haywire algo, not a position: once
  the lots are used up the algo cannot exit either until the next session, so set it well above a normal day. Checked 2026-12-30, the same
  strategy and days under 3 lots: no limit 1,692, 1,686 and 2,081 lots a session; a limit of 50 exactly 50 in each, filled plus working never
  above 50, and no order refused for a limit.
- **Edits** carry `ControlRiskLimit.StrategyId`, the workspace's principal (`Context.StrategyId`): 0 edits the firm's row,
  any other id that strategy's. `Server.OnControlRiskLimit` writes it on the CoreGroup thread and puts it on record with
  `WriteToRecord`, as the master switch is: the firm's on the audit channel (Logging keeps `<server>/RiskLimits`), a
  strategy's on its execution channel (Logging's tap keeps `<strategy>/RiskLimits`; the strategy ignores the message). An
  edit of a strategy that is not connected writes the row, but its record can be lost (out of contract: a strategy workspace
  edits its own running strategy).
- **Out of contract, not checked:** the server applies the `StrategyId` a request names, so a request carrying 0 from a
  strategy workspace would edit the firm's limit, and one left at -1 throws on the CoreGroup thread and cuts that read pass
  short. The widget always sends its principal's id, on the box and on a remote desk (the Mirror passes the request through
  unchanged), so only a crafted packet on the unauthenticated Mirror link or a broken Workspace build could send either;
  the link's whitelist and VPN are the protection, as for orders and pause controls. The guard if one is wanted: the Local
  Mirror's stand-in refuses a control whose `StrategyId` is not its GUI name's principal (C#-only, about 4 lines).
- **A spread's own limits are never read** (2026-12-28): each check is per leg, against the leg's limits. So the Risk Limits widget has no row for a
  spread, and a position order's target on one is clipped to the tightest of its legs' limits, each divided by the leg's contracts in one spread
  (`Context.GetMaxPositionQuantity`); before, it was clipped to the spread row's. Example: March 7, May 5: a Mar/May target stops at 5.
- **The Risk Limits widget** shows the principal's own rows: a server workspace the firm's limits and exposure, a strategy
  workspace the strategy's, on the box and on a remote desk alike (all four arrays are under the server's name, so the
  Mirror copies them).
- Two arrays, named like the position rows, because the server writes both; `RiskLimits` was renamed `ServerRiskLimits`.
- Cost: the client's check reads a different row through a virtual `GetRiskLimit` (as `GetPositionHeader`); about 1–2 ns
  per leg, no allocation.

### Max fills per session (2026-10-15)

`RiskLimit.MaxFillsPerSession` caps the lots filled on an instrument in one session, buys and sells both counted:
`WorkingRisk.FillsThisSession` adds `|fill quantity|` in `RiskLayer.OnFill` for an algo order's fill only
(`OrderId.IsAlgoOrder()`), on both sides: the server counts every strategy's algo fills against the firm's limit, a
strategy its own against its own. A manual fill, ServerStrategy or booked to a strategy, never counts (decided 2026-10-16),
though it still moves the position. `RiskLayer.OnSessionClosed` zeroes it
at the instrument's `Closed` status, on the server beside the message-efficiency day's end and in each client for its
own copy. The check is strict, assuming every working algo lot on both sides fills: the fills room is
`MaxFillsPerSession - FillsThisSession - WorstWorkingFills` per leg, where `WorkingRisk.WorstWorkingFills` is the working
algo orders' worst case, both sides summed, kept in the same `ApplyWorstQuantityDelta` as `WorstWorkingLong/ShortQuantity`. An
order may carry its current worst plus that room, so an amend is measured by its delta (amending a working buy of 10 to
20 needs room 10). `ValidateOrder` checks the position room first (`PositionExceedsRiskLimit`) and then, for an algo
order only, the fills room (`TooManyFillsPerSession`, value 57, renamed from the never-raised `TooManyOrdersPerSession`);
`TryClipToRiskLimit` clips to the smaller of the two. `GetAbsAllowedOrderQuantity(target, isFillsRoom, isWithinLimit)`
holds both rooms.
- **A manual order is never limited by fills** (decided 2026-10-16): its fills do not count, its working lots do not take
  fills room, and it is never refused `TooManyFillsPerSession`. Why: an algo that runs away and uses up the fills is
  exited by hand, and that exit must go through. Example: limit 10, an algo filled 10: every algo order is refused, a
  manual sell of 10 is accepted (the position limit still applies to it, as to any manual order).
- The count is never persisted (accepted 2026-10-15): a server restart in a session starts it at 0, so the cap is
  granted again; a strategy restart resets only its own copy. The design parked for it: the count on the server's
  position row (posted on every fill), zeroed at `Closed`, and dropped at load when the row was last written before
  `Session.CME.GetLastClose`.
- A `.risklimit` line saved before 2026-10-15 has no `MaxFillsPerSession`, so it loads 0 and refuses every order until
  the limit is set: set it on every instrument before deploying.
- Renamed at the same time: `WorstLongWorkingQuantity`/`WorstShortWorkingQuantity` to `WorstWorkingLongQuantity`/
  `WorstWorkingShortQuantity` (2026-10-16; briefly `WorstLong/ShortQuantity`), and `ApplyWorstWorkingQuantityDelta` to
  `ApplyWorstQuantityDelta`.
- The Risk Limits widget shows `Position`, `FillsThisSession`, `WorstWorkingLongPosition` (= `Position +
  WorstWorkingLongQuantity`, the position if every working buy filled), `WorstWorkingShortPosition` (the same for the
  sells) and `WorstWorkingFillsThisSession` (= `FillsThisSession + WorstWorkingFills`, the session's fills if every
  working algo lot filled); the three raw worst quantities are columns a user turns on.
- `Client.IsDiscarded`, whose simulation-only carve-out discarded a refusal for `TooManyOrdersPerSession` alone, was
  deleted: with 57 renamed it would discard `TooManyFillsPerSession` in a simulation. Both callers use
  `OrderRejected.IsDiscarded`, so the refusal pauses the algo in a simulation as in realtime.

## Risk layer: one code, a server copy and a client copy

### Why the client keeps its own copy

`RiskLayer` is built on the base `Context` and runs the same code in two places: on the server over
the `ServerContext` (source `Server`, every order on the instrument) and in every client over that
client's own `ClientContext` (source `Client`, only its own orders). Each side keeps its own
`OrderRisk` rows, one per order row (`Context.GetOrderRow`), in a plain array inside its `RiskLayer`: only that
`RiskLayer` reads or writes them and no other process needs them (shared memory under each context's directory until
2026-10-16; the Mirror skipped them anyway, since they were never stamped). Its `WorkingRisk` rows are its own too, but under the
server's name, two arrays named like the position rows: the server's in `ServerWorkingRisks`,
each strategy's in `StrategyWorkingRisks`, which each strategy writes (as it writes its
order targets) and the Mirror copies to a remote desk (2026-10-16; until then a strategy's were under its own
directory, which the Mirror does not copy, so a remote desk could not see a strategy's exposure).
`GetWorkingRisk(instrumentId)` picks the context's own, as `GetRiskLimit` does. The limit rows (each side reads
its own, see "Two levels of risk limit"), the order rows and the position rows stay the one
server-wide set.

The client needs the numbers so the algo can clip a target to what the server will accept (see
`TryTarget`), and it needs its own copy rather than the server's rows for two reasons: reading the
server's rows would be reading something another thread is writing (cache lines bouncing between
the CoreGroup thread and every strategy thread, and torn reads), and the server's rows reflect sends
the client has made but the server has not read yet, so they would be the wrong numbers anyway. The
server never depends on the client doing this: it validates every order independently.

On a client the copy covers algo orders only. `ValidateOrder` with source `Client` returns after the
header and seq checks for a manual order: a manual order's position sits on another strategy's row,
which the manual client does not track. The rate limit is server-only on both counts.

### RiskLimit is config, WorkingRisk is the live numbers

`RiskLimit` (28 bytes: `Header`, `InstrumentId`, `Timestamp`, `MaxOrderQuantity`,
`MaxPositionQuantity`, `MaxFillsPerSession`) is configuration, written only by operator edits. The live numbers are a
separate row, `WorkingRisk` (24 bytes: `Header` with `OrderType.WorkingRisk = 17` @0, `Position` @4,
`WorstWorkingLongQuantity` @8, >= 0, `WorstWorkingShortQuantity` @12, <= 0, `FillsThisSession` @16, >= 0, `WorstWorkingFills` @20,
>= 0), one per instrument per
context, never persisted. The split is what lets the same `RiskLayer` run on both sides (each side
has its own `WorkingRisk` and reads its own `RiskLimit`), and it means an edit cannot rewind
a reservation.

`WorkingRisk` carries its own `Position` rather than reading the position row, because position and
reservations have to change together, in the same message that caused them. A fill moves `Position`
by the fill and releases the same quantity from the reservation, so it is room-neutral. If the
position came from the server-written row instead, the client would see the position move as soon
as the server wrote it, while its own reservation is released only when it reads the `Fill`: for
that interval the fill is counted twice. With the reverse ordering it is counted zero times, which
is looser than the server. One row moved by one `RiskLayer.OnFill` cannot be out of step with
itself.

Seeding: the server writes `WorkingRisk { Position = server-wide position }` when it first
allocates an instrument; a client writes `WorkingRisk { Position = its own strategy's position row }`
on every process start (see "Client restart"). The server also writes that same strategy row when it allocates the
instrument to the strategy (`AllocateInstrument(clientId, instrumentId)`, 2026-10-16), so the row is readable before the
strategy first runs, for example after a server restart replays the allocations (a Risk Limits grid, on the box or a
remote desk, would otherwise have nothing to read); the two writes never overlap, since the server seeds before it
replies to the allocation and the strategy reseeds after. On a reconnect the allocations survive (the client is only
Detached), so only the instruments the new process asks for are reseeded; one it does not ask for keeps the dead
process's last row, worst-working quantities included, though the server has since closed those orders (accepted
2026-10-16; the declined fix: the server reseeds every allocated row of the strategy when `IsClientReady` admits it).
After that `Position` moves only in
`RiskLayer.OnFill`, for every fill, a legged instrument's own fill included (accounting only); only
an outright fill of an order this `RiskLayer` reserved releases a reservation. On a client that is
`isReserved = (fill's ClientId == own ClientId)`: a fill of a manual order booked to the strategy
moves the position but releases nothing, because this client never reserved it.

Every `WorkingRisk` write is seq-bumped (`AcquireLock`/`ReleaseLock`; single writer, so two
volatile stores), so `Read()` and the TCP mirror see untorn rows. `OrderRisk` rows are private to their `RiskLayer`
(see above), written by plain ref. `ServerWorkingRisks` was `WorkingRisks` until 2026-10-16.

The shared arrays are created grouped by concept (positions, limits and exposure in server/local pairs, then orders,
then the rest). Creation order is each array's id between the two C# Mirror ends and nothing else, so it may change
freely: the layout hash refuses two different builds, and both ends ship together. (Until 2026-10-16 every new array
was appended last to keep the others' ids, which bought nothing and scattered the pairs.)
While a Local Mirror runs, its pass reading a strategy's row costs that strategy's next write to it one cache-line
transfer (about +330 ns measured on the box), at most once per pass, as the server's own row already pays.

Reservations are per leg (an outright is its own single leg, weight +1).
`ApplyWorstQuantityDelta` applies an order-unit delta to each leg as `legSide = orderSide ×
sign(weight)` and `legDelta = delta × |weight|`. The sign is applied exactly once, there: a buy
calendar reserves its back leg short. Signing anywhere else as well squares it away and drives the
short aggregate positive.

### The client copy is never looser than the server — and where it can be

By timing, the client is always at least as tight as the server:

- it counts its own sends in `ValidateOrder` before the server has read them;
- it learns of every reduction (an `Acked` that shrinks the worst case, a `Done`, a server or
  exchange reject) after the server has applied it, because it reads the server's forwarded message;
- a fill is room-neutral on both sides (see above).

What the client cannot see is everyone else on the instrument. The server's room is
`MaxPositionQuantity` minus the server-wide position and the reservations of every order on the
instrument; the client's is the same limit minus its own strategy's position and its own
reservations. With other strategies, manual orders booked to this strategy, or the ServerStrategy on
the same instrument, the server has less room than the client sees, and the server refuses (and
pauses the algo) an order the client thought fit. That is accepted (see "Manual orders" and
Accepted residuals). So "never looser" holds exactly when this strategy's own orders are all that is
on the instrument, and otherwise only up to what the others use.

### The echo gate: an OrderState applies risk once

The client feeds `RiskLayer.OnOrderState` only on a real risk event for one of its own active algo
orders: the state's full `ClientOrderId` (generation included) matches the slot's target row, the
slot is still active, and either the state is `Done` or it is `Acked` with a `Seq` newer than the
last ack applied for that slot (`_ackedSeqs[slot]`, reset to 0 on every Create). Anything else the
execution channel delivers for the order — a repeated reason, a state for the slot's previous
order, a state after the slot's `Done` — would apply a reduction twice and make the copy looser than
the server. The risk call runs before the client's own `Done` handling, so the slot is still active
for the `Done` itself and freed straight after; a later echo of it fails the active test.

Rejects are fed the same way: a server or exchange reject of the slot's current algo order is passed
to `RiskLayer.OnOrderRejected` before the discard check, so a discarded reject (`TooManyActiveTargets`,
`TooManyOrdersPerSecond`, ...) still releases what the client reserved when it sent the target.
`OnOrderRejected` releases nothing when the caller says the target was never reserved (`isReserved` false: the server's own refusal by `ValidateOrder`,
and no other) and for a rejected Cancel (a cancel never reserves, and its
profile — working + filled at the active's price, which is the in-flight Replace or Reduce's own
profile while that amend is unacked — could match an in-flight entry exactly and remove it
wrongly). Until 2026-12-29 it took every reject with its own side's source for one that reserved nothing. The adapter refuses inside the `OrderTarget`
callback (its session down) with the source Server, but the server had accepted that target and reserved it: with 2 working, a refused amend to 9 counted 9
until the order ended, and each such refusal kept one of the order's 29 target slots.

### The position check, and the within-limit clip

One function holds the room arithmetic for both the check and the clip:
`GetAbsAllowedOrderQuantity(target, isFillsRoom, isWithinLimit)` is the largest `|order quantity|` (filled
included) the order may carry; with `isFillsRoom` it measures the fills room instead (see "Max fills per
session"). For each leg, with `room = MaxPositionQuantity - Position -
WorstWorkingLongQuantity` on the long side and `MaxPositionQuantity + Position + WorstWorkingShortQuantity` on the short side
(64-bit), it allows `worst + room / |weight|`, and the minimum over legs wins. `worst` is the
order's current `GetAbsWorstOrderQuantity()`, or 0 for a Create (the row still holds the slot's
previous order until `ValidateOrder` resets it). Since the room already counts this order's own
worst, `|q| <= worst + room / |w|` is the same as "what `TryAdd` would add fits the room".

The difference is what happens past the limit (`room < 0`):

- **`ValidateOrder` (both sides), `isWithinLimit = false`:** a negative room counts as 0, so an order
  may keep its worst and any cut passes. An order already over the limit (after a lowered limit, or
  room taken by others) must never be refused for shrinking, and strict `Target` must be able to
  keep what it has. The check is pure — per-leg `MaxOrderQuantity` on the working quantity, then the
  room check, then the `OrderRisk` reset on a Create, then `TryAdd`, then the delta applied — so a
  refusal needs no back-out. (Before 2026-10-04 it was `TryAdd`, a tentative per-leg check, and
  `Reject` to back out; an over-limit side then refused even a zero-delta cut.)
- **`TryClipToRiskLimit` (client, `TryTarget` only), `isWithinLimit = true`:** past the limit the
  order is cut by the overshoot, rounded up to whole orders per leg (`ceil(overshoot / |weight|)`).
  A size within the limit passes the client's own check, and the server accepts it whenever the
  client's room is no larger than the server's. By timing that always holds for this strategy's own
  orders; it does not hold when others use room on the instrument (see "The client copy is never
  looser than the server — and where it can be"), and the server rate limit and a limit lowered in
  flight are not seen either (see Accepted residuals). In those cases the server can still refuse
  the clipped order, and a non-discarded refusal pauses the algo. The clip also caps at 65535 and at `filled + MaxOrderQuantity /
  |weight|` per leg (the per-order check solved for `|q|`), and returns false — nothing workable
  fits — when the allowed size is at or below the filled quantity (an amend down to the filled
  quantity would be a cancel) or when the order already has 29 targets in flight. It only ever
  lowers the quantity and is idempotent, so the algo can clip in Phase 2 and again in `Send`.

Example: limit 10, position 0, one acked buy of 8 working (worst 8), and the operator lowers the
limit to 6. Room = 6 - 0 - 8 = -2. `ValidateOrder` allows `8 + 0 = 8`: keeping 8 or reducing to 7
both pass. `TryClipToRiskLimit` allows `8 - 2 = 6`: `TryTarget` repricing the order to 8 at a new
price sends 6 (and reports a miss). Asking for 8 at the same price sends nothing, because the zipper
keeps an active no larger than its target as is and never clips it; the clip applies only to an
order that is repriced or reduced, or to a Create. The keep-or-cut rule is what keeps strict `Target` from pausing on an edit; the clip is what
brings `TryTarget` back within the limit.

The cost of the clip, accepted: several orders cut in one call are each cut by the whole overshoot.
A cut does not lower the worst until its ack (`worst = max(acked, in flight)`), so the next order
still sees the same negative room. Two acked buys of 6 with the limit at 10 (room -2), both repriced
(or reduced) in one call, are both cut to 4: 8 working instead of 10.

### Reduce vs Replace

`OrderTargetAction` is `Create 0`, `Replace 1` (the old `Amend`, same wire value), `Cancel 2`,
`Reduce 3`. A Reduce is less quantity at the same price and side: it keeps queue priority and never
adds risk. `OrderProfile.IsReduceOf(other)` decides it — same ticks, same sign, strictly smaller
`|quantity|` — and the sender labels the amend with it (`Algo.NewAmend` against the active's
profile, `SendOrderWidget` against the order state's). Anything else, including an unchanged size
at the same price, is a Replace and loses priority.

Where the label matters:

- **Rate limit (server):** a Reduce that is `IsReduceOf` the server's current `OrderState` profile
  is counted but never refused, like a cancel; any other Reduce is throttled like a Replace (see
  "Order rate limit").
- **Queue position (client):** an in-flight amend keeps the order's confirmed queue position only
  when it is an explicit `Reduce` one seq ahead of the state; a Replace takes the book estimate of an
  unconfirmed order. An order the exchange has not confirmed (a pending Create, or an in-flight
  Replace) is assumed to join behind everything resting at its price: it reports the client book's
  quantity at that price as `QuantityAhead` and 0 behind, as the server's InFlight seed does (until
  2026-10-04 it reported `int.MaxValue`). The two can differ by market data in flight between the
  server's book and the client's. `QuantityAhead` and `QuantityBehind` are one queue observation:
  `Server.OnQuantityAhead` writes them with one 64-bit store and no lock, and
  `Position.ActiveTargetsEnumerator` reads them with one 64-bit load, so a reader never pairs a new
  ahead with an old behind. They must stay adjacent and 8-aligned at `OrderState` @56/@60.
  `QuantityAhead = -1` means the exchange does not know the position: the CME server sends it below
  the 10th level of a book CME publishes 10 levels deep (`Mdp3::QueueTracker::UnknownQuantityAhead`).
  The algo sorts it to the back of the queue (`Algo.GetPackedActiveKey` masks it to `0x7FFFFFFF`);
  the ladder shows "?" and sorts it last the same way (until 2026-12-17 it showed `Math.Abs`, "1").
- **Validation:** every check that applied to Amend applies to Replace and Reduce alike (header,
  `TargetIsActive`, `SideNotValid`).

The simulator, like CME, decides reduce versus reprice from the price and quantity change itself,
not from the action byte. An exchange adapter maps Reduce to the venue's quantity-down modify.

### A position has one writer: its CoreGroup's thread; the others hand it over (2026-12-28)

**Once a position is out, only its instrument's CoreGroup thread writes its rows** (its `PositionHeader` and its `PositionOrderTarget`; the user's
rule). The admin and listen threads inject a message instead, and that thread reads it as it reads a client's.

- **Why.** A shared row's `AcquireLock` is not a lock: it reads the sequence and writes it plus one, so that readers see a write in progress. With two
  writers both can be inside at once. HFT_cpp forced it 200,000 times: the spread's status stayed wrong 2,747 times, and the row's sequence was left odd,
  after which every `Read` of the row waits for good and the strategy, the GUI or the server hangs. In C# 300,000 resets against a busy core thread left a
  row that way too. Rare in real use: both had to write one row in the same few nanoseconds. A stronger lock (HFT_cpp's first proposal) was not taken: it would
  cost every fill.
- **Who wrote besides it.** The listen thread, resetting a returning strategy's switch and position order; the admin thread, giving a loaded position its
  order rows, and working a new spread's status out again. A user's position order was always right: the GUI sends it on the execution
  channel. A new position's rows are written by the admin thread before its count or id is out, so nobody else can reach them.
- **Now.**
  - `Server.ResetStrategyPositions` (listen thread) injects what a user's clicks send: a `ControlAlgoStatus` for each position whose switch is on and a cancelling `PositionOrderTarget` where one works. It does not wait. The core thread reads its clients' list, then the
    injection queue, then the clients, so it has handled both before the new process's first order: an order sent at once is refused `AlgoIsStopped`.
    The new process may read the old switch for a moment. Why not refuse the connect until the reset is applied: a refused connect ends the strategy's start.
  - `Server.AllocatePositionRows` (admin thread) injects a `ControlPositionRows` (`ControlType` 204, never on a socket: a client that sends one is ignored) with the block of
    order rows. The strategy waits in `Client.AllocatePosition` until its row shows them, and says so every 3 s: a core thread that does not run keeps it there.
    At startup no core thread runs yet and the week's file can name a position twice, the second time with its rows, so
    `LoadAllocatedPositions` reads the queue itself after each line; unread, it filled at 4,096 messages and the server's start hung.
  - The two rows an algo writes (`PositionOrderState`, `AlgoState`) are still reset by the listen thread: their writer is gone.
- **A position with no core thread stops the server's start** (the user's, 2026-12-28: "the server should fail loudly and not start"). `Server.AllocatePositionRows`
  first checks (`ThrowIfNotServed`) that the instrument's CoreGroup has a thread, and that a spread's legs are in its own CoreGroup, as its fills and its switch
  write their rows. While the server starts (`LoadAllocatedPositions`, `LoadPositions`) the exception ends the start, naming the contract and what to configure; a client's
  ask is refused and the server goes on. It counts every position the week's file names, flat ones too, so a segment cannot be taken out in mid-week. Before, a
  position's second line in that file ended the start with a null reference (found by HFT_cpp). An instrument that is only read needs no thread. HFT_cpp counted no
  served spread with an unserved leg on 2026-12-28 (17,358 in Production); about 50 have a leg on another market-data channel, which must be configured with theirs.
- **One read path.** `ReadExecution` reads the injection queue and every client's channel with one helper, `ReadMessages(source, isInjected)`, and one handler,
  `OnExecutionMessage`. They differ in two places: an injected order target is put on record by the server, as Logging's tap sees only what clients send, and only an
  injected `ControlPositionRows` or `ControlSessionClosed` counts.
- **Checked** on a live-mode server with its core thread running, three times: 300,000 resets against clicks, position orders and position changes (no row left
  mid-write, no change lost); 25 restarts of a Live strategy with a position order working (Stopped with none each time, no start refused, no first order
  reached the exchange); 10 more with the core thread held still while the strategy came back and sent three orders (none reached the exchange); 40 spreads
  allocated while their legs were being switched; a loaded position given its order rows; and a week's file naming one position 5,001 times.

### Client restart: the server admits a client once its previous orders are Done; the client skips the backlog

- **The server decides** (`Server.IsClientReady`, asked by `ServerSocket` only for a name no live process holds). While any
  of the name's orders is still working, the connect is refused `NotReady` and `TryCloseOutOrders` runs again: the cancel
  on close can fail (iLink down, a no-cancel phase). "Working" is the server's `OrderState` row being Active once that row is
  about the order; before the server has read the order, the client's `OrderTarget` row. The target row cannot decide once
  the state row is the order's: `TryCloseOutOrders` stamps it Active and nothing stamps it back, so a process that died with a
  working order would be refused forever after the exchange cancelled it.
- **Once admitted, its algos start over** (since 2026-12-25; see "Two pools of positions"): stopped in realtime, no
  behaviours, no position order.
- **`Server.TryCloseOutOrders` closes out a gone client's order rows in one walk**, its manual block and its positions' blocks (on close, and as `IsClientReady` on every
  reconnect attempt): it cancels what is working, marks a Create the server never read Done, and repairs a target row the
  client left mid-write (odd seq: readers would skip it forever and the next process's seqlock would run inverted), marked
  Done with no cancel when the slot is not working (its torn id may name no instrument). True once nothing waits on the exchange. Its target stays Active (with
  `Cancel`) while the exchange may hold the order, which the vendor's replay-on-ack reads to cancel a still-InFlight order.
  It reads the state row with `TryRead` (waits out a write in progress: the CoreGroup thread is alive and may be writing
  that order's ack or fill; a torn read could skip a live order), and the gone client's target row plainly.
- **The cancel needs no wait.** Nothing left unread in a closed client's ring is ever processed (reads stop at Detached).
  A Create the CoreGroup thread was already handling at the close is finished within its pass, and the close's cancel,
  on that CoreGroup's injection queue, is drained at the start of the next pass, so it always follows the Create: it
  cancels the order, or is refused harmlessly if there was none. Draining only decides the bookkeeping below. Never wait
  for it on the listen thread: with the simulation clock paused the CoreGroup threads do not run, and every connect and
  dead-client check would stop.
- **The injection queue is the sockets' ring (2026-12-16).** Each execution CoreGroup's queue is an
  `InProcessSocket` (Socket/InProcessSocket.cs; of order targets only until 2026-12-28, now of any message up to its largest, a
  `PositionOrderTarget`): a `WriteOnlySocket` and a `ReadOnlySocket` over one block of
  private memory, so it uses Protocol.cs's seqlocked ring: the writer marks an entry odd, copies it, then publishes it even,
  and the reader takes an entry only once it is published whole. Writers serialise on its spinlock. Until 2026-12-16 it was
  a `ByteQueue`, a single-threaded class: the writer advanced its count before copying the cancel in, so the CoreGroup
  thread could send a half-written one (a two-thread test: 4,173 of 5,000,000 torn; the ring: 0), and a queue that grew
  freed its memory under the reader. Found by HFT_cpp's reconciliation (its B20). The ring holds 4,096 values of 128 B
  (512 KB per CoreGroup); a longer close-out waits on it.
  - **Counts.** Each write bumps `WrittenCount` after it publishes; the reader bumps `ReadCount` after each value it reads.
    The reader looks at the ring only when the two differ, because the ring's own empty check costs 2.67 ns on every
    CoreGroup loop: 0.37 ns empty with the counts (the old queue's 0.18 ns, same run).
  - **A full ring makes the writer wait** (the user, 2026-12-16; it briefly overwrote the oldest instead). Nothing is
    ever overwritten unread, so no cancel depends on the close-out's retry. The ring is full only when the CoreGroup
    thread has stopped reading, and then nothing is sent either way. The writer is the listen thread, normal priority on
    the housekeeping cores, which it shares with Logging and the Mirror: it waits with `Thread.Sleep(1)`, not a spin.
    Nothing waits on the listen thread, so the wait cannot deadlock, and the server's `Join(500)` on it bounds a shutdown.
  - **Two spare entries.** The ring's last entry only ever holds the wrap marker, and each write also clears the next
    entry's header, so a ring of N entries holds N − 2 unread values safely; it is sized `capacity + 2`. Without them a
    test hung: the writer cleared the oldest unread value's header, and reader and writers waited on each other.
  - Verified: three unpaced writers and one reader that pauses 50 ms every 200,000 values, 6,000,000 values: 0 torn,
    0 out of order, all read; the same with a 16-value ring (60,000 values) to hit the full boundary constantly.
- **A Create is "unread" only once the client is drained.** At close a CoreGroup thread may be part-way through a Create it
  read just before the client was marked Detached; until it has finished, that Create's row keeps Active + Cancel. The proof
  is a handshake, not a timing margin: `OnClientClosed` bumps a drain request with `Interlocked.Increment` (a full fence, so a
  thread that reads the new request also sees the client Detached) and records it for the client; each CoreGroup thread, at
  the end of a `ReadExecution` pass, reads the request (one cached read per pass) and acknowledges it, writing only when it
  moved. Once every CoreGroup thread has acknowledged a request at least as new as the client's, everything read from it has
  been handled, and later passes cannot read it. Cost: nothing extra per pass but that read; per close, one fence on the
  listen thread and one cache miss and write per CoreGroup thread. While the simulation clock is paused the threads do not
  run, so a name with an unread Create stays `NotReady` until they do.
- **A Create the server never read is closed out**: its target row Active while the state row is still the slot's
  previous order. With the client gone its ring is never read again, so it can never reach the exchange; the cancel sent for
  it is refused (the state row is another order's) and nothing marked it back, so the name stayed `NotReady` forever. Its
  target is stamped Done (which also hides it from the order walk) and does not count as working. The cancel is still sent:
  at close the CoreGroup thread may be mid-way through a Create it read just before, and then the cancel finds its order.
- **The server's cancels are audited on the client's channel.** The client never sent them, so no tap would record them and
  its audit file would show a Done/Canceled with no cancel before it. The CoreGroup thread writes each injected cancel to the
  client's server-to-client channel before sending it, so the Logging tap records request, then reject or Done, in order.
  A client ignores an `OrderTarget` there (only its previous process's cancels arrive that way, and `Recover` skips them).
- A name that is Open (connected and trading) is refused `AlreadyConnected`, its orders untouched; one still closing is
  refused `Closing`, and `Connect` asks again every 100 ms.
- **Then the client skips the backlog** (`ClientSocket.Recover()` after building its context): everything queued is about
  the previous process's finished orders, already in the position rows `WorkingRisk` is seeded from. No wait is needed: the
  server writes each order's row and its ring message microseconds apart on one thread, and `Recover` runs milliseconds after
  admission.
- **`OrderRisk` rows start empty with each process:** they are a plain array in its `RiskLayer`, allocated at startup;
  a validated Create resets its slot's row anyway, so nothing of a previous order is ever read.
- Instrument allocation then only rewrites `WorkingRisk { Position = own strategy position row, reservations 0 }`; with no
  Active orders zero reservations is exact. The region can outlive a process (the GUI maps it), so it is rewritten on every
  allocation rather than trusted.
- Accepted residual (unchanged): a manual order booked to this strategy carries another client's id; if it fills during
  the client's startup its fill can be counted twice (operating rule: no manual orders on an algo while it starts).

### A strategy ends when its server goes (2026-10-23)

- **Why:** a server that shuts down clears every client's instrument allocations (`ServerSocket.Dispose` → `DeallocateClient`),
  which is right, but nothing told the strategy. Its timers kept reading books no longer allocated: MicroOutright's
  once-a-second Profit series raised "instrumentId has not been allocated" every second until someone stopped it, and after
  a restart the strategy carried on with state from before it.
- **The rule:** `Client.IsServerAlive` is false once the server the client connected to has exited, or its header names
  another process (a restarted server); the same test `RemoteClient.IsSessionEnded` makes for a desk, inverted. In realtime a
  `Scenario` checks it once a second on the clock thread (a `TickTocker` made before the strategies', so it runs ahead of
  their timers); when it turns true, one alert ("server … has stopped or restarted; … ends") and a flag the strategy thread's
  loop ends on. The loop then disposes the `AlertManager` (sending that alert) and runs the exit actions. The strategy is
  started again by hand once the server is up, so every start is fresh; after a server restart its algos come back paused.
- **Why a flag, not an exit from the clock thread:** the exit actions include stopping the clock, which waits for the clock
  thread to end; only the strategy thread may run them.
- **Cost:** one `volatile bool` read per pass of the strategy loop (never written until the end); one process-alive system
  call a second on the clock thread; nothing allocated until the alert.
- **Not built:** reconnecting in place (every strategy would need a teardown of its timers and series, and its own state
  reconciled with the new server). An unattended restart, if wanted, is the same end plus an exit code and a restart loop
  around the process; MicroOutright would then take its environment and CoreGroup as arguments instead of console prompts.
- **Residual:** a strategy timer that fires in the same second, before the check, can still raise one last error.

## Algo: Target and TryTarget

### Strict Target fails loudly; TryTarget never sends a refusal it can see

`Algo` is a convenience class with two entry points over one implementation:

- **Both modes keep the session rule** in `Send`: nothing the exchange's session would refuse is sent
  (`RiskLayer.MaySend`, see "Session state is the exchange's TradingStatus"), and the miss is noted.
  Best effort is about the risk limits, not the exchange's rules.
- **`Target(ref targets)`** — strict. It sends what was asked (after the zipper) and skips the slot
  and risk checks in `Send`. Anything the client's own `ValidateOrder`, the server or the exchange
  refuses comes back as a reject, and a reject that is not discarded pauses the algo, so a strategy
  bug fails loudly. Existing strategies call this.
- **`TryTarget(ref targets) -> bool`** — best effort on the risk limits. It never sends anything it
  can see the limits would refuse: a Create needs a free order slot of its position
  (`Position.HasFreeOrderSlot`); every non-cancel is clipped by `TryClipToRiskLimit` to the biggest
  size within the limits, or dropped when nothing workable fits.

`TryTarget` returns false when any target was not sent exactly as asked: an order dropped or cut in
`Send`, a Phase 1 reduce cut further or turned into a cancel, a Phase 2 target retired with a
remainder, or the algo paused. Under `IsOneOrderPerPrice` the remainder of a partially matched
same-price target is dropped by policy and is not a miss. `true` says nothing about what the server
or exchange will do with what was sent: the server rate limit, the session-close race, room used by
others and a limit lowered in flight are all invisible to it (see Accepted residuals).

Both modes keep the guards that make a target list meaningful: more than 64 targets throws,
self-crossing targets throw (IOC targets included in the bounds), a `TimeInForce` other than `Day`
or `ImmediateOrCancel` throws, and a zero-quantity target is dropped (it has no side). While paused
both send the Phase 5 cancel for every active, through `Send`, in the mode of the call; nothing is
validated while paused.

The mode is per call: `_isBestEffort` and `_isTargetAchieved` are set at entry, and `Send` and
`CancelAllOrders` (both private now) follow the call that runs them.

### Phase order

One call sends in this order:

1. **Phase 1** (zipper, inline): same-price matches. An active no larger than its target is kept as
   is (never clipped); a larger one is reduced to the target.
2. **Phase 2** (reprice): each unmatched target takes unmatched same-side actives in price order,
   largest first at one price. A passive reprice is sent inline; a reprice to a more aggressive
   price is delayed.
3. **Phase 5**: cancel every active left unmatched.
4. **Phase 7**: create the remaining targets; one that would cross our own resting opposite side is
   delayed.
5. **Phase 6**: send the delayed orders (aggressive reprices, crossing creates).
6. **Phase 8**: send the IOCs.

Reductions (Phase 1) and passive reprices (Phase 2, which may grow) are sent inline, before the
Phase 5 cancels; the cancels go before the Phase 7 creates; only what moves more aggressive or
crosses is held back to Phase 6, and the IOCs go last. In `TryTarget` each
send is clipped against the client copy as it stands at that moment, which already counts every
earlier send of the same call; a cancel sent in the same call frees nothing (its `Done` is still to
come), so its room is not available to a create in that call.

### Largest first when repricing

A reprice gives up the order's queue position whichever active is moved, so among our unmatched
actives at one price Phase 2 moves the largest first (`GetLargestActiveKeyIndexAtPrice`; ties go to
the one nearest the front). The largest active carries the most of the target within its own
reservation. Across prices the price order is unchanged.

Example (harness F9/F10): limit 12, position 0, two acked buys at P: a 1-lot at the front and a
10-lot behind it (worst long 11, room 1). The target is 11 at a new price Q. Front-first, the 1-lot
is repriced: it may carry `1 + 1 = 2`, so `TryTarget` sends 2 at Q and cancels the 10 — 2 lots
working where 11 were asked — and strict `Target` sends 11, which the client refuses
(`PositionExceedsRiskLimit`) and the algo pauses. Largest-first, the 10-lot is repriced: it may carry
`10 + 1 = 11`, the Replace fits in both modes, and the 1-lot is cancelled.

### When nothing fits: cancel

In best effort a level never stays above its target:

- **Phase 1 reduce:** the reduce is clipped; if nothing workable fits it is replaced by the Phase 5
  cancel shape (working + filled at the active's price). The target is consumed either way, so the
  level is not re-created as a new order in that call.
- **Phase 2 reprice:** if the clip fails the active is left for Phase 5 to cancel, and the same
  target tries the next unmatched same-side active (the largest at the same price, then the next
  price). With none left it becomes a Phase 7 Create, which `Send` clips or drops.

The usual reasons nothing fits are a position already past a lowered limit by more than the cut,
and the 29-amend cap.

### The 29-amend cap

An order can have 29 targets in flight (`OrderRisk.IsFull`); the 30th `TryAdd` is refused with
`TooManyActiveTargets`, which is in `OrderDiscarded`.

- **`TryTarget`** sees `IsFull` in `TryClipToRiskLimit` (false for any non-Create), so the order is
  cancelled. Phase 1: the reduce becomes a cancel and the target is consumed, not placed in that
  call. Phase 2: the active is left for Phase 5, and the target is placed on another unmatched
  same-side active or, with none left, as a Phase 7 Create.
- **Strict `Target`** sends the amend; the client's own `TryAdd` refuses it and, being discarded,
  it is dropped silently — no reject written, no pause — and the next tick retries once acks have
  freed a slot. Never pausing on this is deliberate: 29 amends in flight on one order is a burst, not
  a bug, and pausing a healthy algo in the middle of one is the larger risk. The position check runs
  before `TryAdd`, so a 30th amend that also breaches the limit is reported as
  `PositionExceedsRiskLimit`, which pauses.

### TimeInForce: Day and IOC only

`Target` carries a `TimeInForce` (default `Day`), copied onto every Create and amend. The algo
models resting `Day` orders and `ImmediateOrCancel` orders only; any other value (`GoodTillCancel`,
`FillOrKill`, `OpeningAuction`, `ClosingAuction`) throws `NotImplementedException` in
`Target`/`TryTarget` before anything is sent. The check is in the algo, not on the wire.

### IOCs: never active, sent last, free for all

An IOC never rests, so it never takes part in the zipper. Targets with `ImmediateOrCancel` are taken
out in the validation pass (they still count for the self-cross guard), are not aggregated (two IOC
targets at one price send two orders), are not matched against anything, and are sent as Creates in
Phase 8, after everything else in the call, so this tick's cancels and amends reach the exchange
first. `ActiveTargets` never yields an IOC, so there is no match-off against IOCs already in flight:
each call's IOCs are free for all. An IOC's reservation stays in the client's `WorkingRisk` until its
`Done`, like any order. In best effort an IOC goes through the same session, slot and clip checks.
The simulator acks an IOC, takes what it can if it is marketable, and eliminates the remainder at
once; an IOC and any marketable order publish queue position 0/0.

## Manual orders

A manual order is one whose `ClientId != StrategyId` (`IsAlgoOrder()` false): a GUI's order booked
to a strategy, or to the ServerStrategy.

- **An algo's orders are cancel-only from a GUI.** `ManualClient.Amend` throws
  `InvalidOperationException` for a Reduce or Replace of an algo order, and the ladder, orders grid
  and send-order widget offer Amend only for manual orders (the throw is a backstop). A GUI amend of
  an algo order would be undone on the algo's next tick, and the algo's `RiskLayer` copy cannot see
  it (the GUI never writes the algo's target row). A cancel may always intervene.
- **`ManualClient` owns seq numbering.** A cancel of an algo order is numbered existing target seq +
  1,000,000, as `Server.TryCloseOutOrders` does, so it never collides with the algo's own next seq; any
  action on a manual order (amend or cancel) is existing seq + 1; the caller's seq wins only if
  larger. The widgets used four ad-hoc offsets (+1,000,000 on the ladder's cancel, +10,000 + age in
  seconds on the orders grid's cancel, +1000 on the send-order cancel, +1 on the send-order amend)
  and no longer add any.

  What makes the jump legal, and what follows it. The server's seq check compares a target only with
  the owner's target row (the shared row the owning client writes before it sends) and
  refuses only a lower seq (`TargetIsStale`); there is no `seq == previous + 1` rule, so gaps are
  legal (`Server.TryCloseOutOrders` relies on this too). The GUI never writes an algo's target row, so
  the server never sees the GUI cancel's seq: the algo's own next amend of that order passes the seq
  check against its own row and is refused only once the order is `Done` (`StateIsDone`, discarded,
  no pause), at the server or, if it gets to the exchange first, as `OrderNotFound` alone, which
  `Server.OnOrderRejected` turns into `StateIsDone` when the state is `Done`. The seq that matters is
  the exchange's: the simulator refuses a target whose seq is not above the order's stored seq
  (`SeqOutOfOrder`, not discarded), which is what a GUI cancel at `+1` could have collided with. The
  stored seq advances for every target that passes the `SeqOutOfOrder`, `NotInSession`,
  `StrategyIdNotValid` and `InstrumentIdNotValid` checks, including an amend then refused
  `TargetIsActive` or `SideNotValid`.
  The forwarded reject reaches the algo client's `OnOrderRejected` like any server reject, which
  releases what that client reserved for the amend. A C++ manual client numbers the same way and
  refuses non-cancel targets on algo orders; a C++ server keeps the "lower is stale, gaps are legal"
  rule.
- **A manual order's refusal never pauses the algo.** Both server pause sites pause only when the
  order is an algo order. `Server.Reject` (a server or exchange refusal) still forwards the reject
  and, unless it is discarded, raises it for alerting. A reject a client writes to the server (a
  client-side refusal) is raised by the client itself in `Client.Reject`, which sends it; the
  server's handler for it only applies the pause gate, and forwards and raises nothing.
- **Manual orders may use room the algo cannot see.** A manual order is risk-checked only on the
  server, against the server-wide room. Its reservation is not in the algo client's copy, and its
  fills move the algo client's `Position` without a release. So a manual order booked to a strategy
  can leave the algo believing it has room the server no longer has, and the algo's next order is
  refused and pauses it, in either mode. Accepted: trading manually on an algo's book is the user's
  responsibility.

## Position transfer (2026-10-30)

A server workspace moves part of one book's position on an instrument into another book: the ServerStrategy or any strategy,
either way, while everything runs. For an exit booked to the ServerStrategy by mistake, and for handing a strategy's open
position to another strategy.

- **GUI.** Positions widget, right-click a row, "Transfer Position…", offered in a server workspace only. The dialog
  (`TransferPositionDialog`, resizable) opens on the row's instrument, with a dropdown of every instrument the server trades
  (picking another refills both books, the quantity and the price); then From and To side by side, each the ServerStrategy (listed as "Server") or a strategy trading the instrument (never
  a GUI, which books to one of these: `ManualClient.IsGuiName`), each with its position below; then Quantity in lots, always
  in the direction of From's position, and Price with Avg (From's average price) and Mid (the book's). It previews both
  books after the transfer through `PositionHeader.OnFill`, the server's arithmetic, and re-reads the rows four times a
  second, since a fill or an algo switch can change either book while it is open.
- **The price decides who gets the profit.** At From's average price From realizes nothing and To takes over the original
  cost: the result follows the position (the mis-booking case). At the mid From realizes its open profit and To starts at
  the market (the strategy-to-strategy case). Example: the ServerStrategy +2 ES at 6810.25, TRStratA −2 at 6800; transferring 2
  at 6810.25 leaves both flat, the ServerStrategy realizing 0 and TRStratA (6800 − 6810.25) × 2 × 50 = −1,025.
- **Wire.** `ControlTransferPosition` (`ControlType.TransferPosition` = 202): `FromOrderId` and `ToOrderId`, each a template id
  with the requesting GUI's ClientId and one book's position (the server's for the ServerStrategy), Quantity signed as From's
  position, Price. It travels as the other controls do: on the
  instrument's execution channel, through the Mirror from a remote desk (`LocalMirror` hands it to the stand-in).
- **Server.** `Server.OnControlTransferPosition`, on the CoreGroup thread that owns both rows: two fills of
  `FillType.Transfer` (= 3), `-Quantity` to From and `+Quantity` to To, at one price and one time and with one FillId (the
  time's nanoseconds), each order id carrying the GUI's ClientId. Both rows are locked before either moves (from then to,
  released in reverse, as `Server.OnFill` does with its two rows), so no reader sees one book moved and the other not; then
  each is written as `Server.OnFill` writes a fill: the fill and the row on the book's execution channel, the fill in the audit.
  **The ServerStrategy's book has no row**, so a transfer from or to it is one fill, the other book's (since 2026-12-25). With
  the firm +5 and S2 +1, transferring 2 to S2 makes S2 +3, and the 4 left over become 2 by themselves.
  The firm's row is not touched, nothing goes to the exchange, the server's RiskLayer is not called, and no count moves: the
  strategy client's `RiskLayer.OnFill` neither releases (the GUI's ClientId is not its own) nor counts a session fill (not an
  algo order), and `Client.OnFill` skips message efficiency for a Transfer fill.
- **One check, two users.** `Context.CanTransferPosition` is the rule: From and To differ, both trade the instrument, Quantity
  is non-zero, on From's side and no more than From holds, Price is finite, and no algo is live on either book (the ServerStrategy
  has none). Both sides apply it and fail silently, for now (2026-10-30, the user's call; error handling to come): the dialog
  shows no preview and its Transfer button does nothing; the server returns early, moving nothing, and only a race between
  two GUIs gets that far. A second click on a whole-position transfer finds nothing left to move and is dropped, so no record
  of past transfers is needed.
- **Verified 2026-10-30** (scratchpad `transferrig`: a Realtime server, two strategies and the ServerStrategy seeded through
  their position files, the real Workspace as a server workspace): ServerStrategy → strategy beside the server, and strategy →
  strategy from a remote desk through a Local and a Remote Mirror; rows, both strategies' own risk copies, the fills each
  strategy received and the audit's fills all as above; a live algo refused in the dialog; an over-sized request refused by
  the server with nothing moved. That run had the since-removed refusal messages and throw; the checks are unchanged.

## Position orders (2026-12-07)

A strategy workspace tells a strategy's algo to trade one of its positions to a given size, with a ladder that creeps in toward
the market. While the target works it replaces the strategy's own targets; once the position first reaches it, or it is
cancelled, the strategy trades again (hand-back on reaching it: the user's, 2026-12-14; until then the algo held at the target
until someone cancelled it).

- **Two rows per position, one writer each.** `PositionOrderTarget` (`OrderType` 19, 64 bytes) is written only by the server, on
  the instrument's CoreGroup thread. `PositionOrderState` (`OrderType` 20, 64 bytes) is written only by the strategy's algo. One
  row of each per strategy position, in `<server>/PositionOrderTargets` and
  `<server>/PositionOrderStates`. One row per position means at most one target at a time:
  a new one replaces the old. The server writes both blank when it makes the position, and a returning strategy's working target is cancelled before its
  first order (see "A position has one writer"), so a row never hands its last owner's target to a new algo.
- **They reuse `OrderHeader`.** Its `OrderId` is a template id, as on a position row: the sending GUI's manual client, the
  strategy and the instrument. The server sets `Seq` to the row's `Seq` + 1 for each target it accepts and stamps both timestamps.
  The state copies the target's header: its `Seq` is the revision the algo has seen (`IsConfirmedBy`), and its `NicTimestamp` is
  when the algo wrote it.
- **Status reuses `OrderStateStatus`.** On the target, `Active` means the algo works it and `Done` means there is none (a cancel
  is a target with `Done`). On the state, `Active` means the algo is still trading toward the target; `Done` means the position
  has reached the target, or the algo has seen the cancel.
- **Wire.** The GUI sends the target on the instrument's execution channel
  (`ManualClient.OnPositionOrderTarget`). A remote desk sends it the same way, through the Mirror to the stand-in.
  `Server.OnPositionOrderTarget` drops a target that fails `IsValid`, numbers and stamps it, writes the row, and writes it
  on record on the strategy's channel. The LoggingServer tap puts it in the audit, and the strategy's client ignores it.
- **`IsValid`.** A cancel is always valid. A working target needs `QuantityPerLevel > 0`, `CreepInterval > 0` and `TicksFrom >= 0`.
  The widget greys out Send Target on the same check.
- **The algo.** On every `Target`/`TryTarget` call it reads the target row's sequence. When that has moved, it copies the row
  with `TryCopy`, which never waits: during a write it keeps its last copy for that pass, so a server that died mid-write cannot
  hang it.
  - With an `Active` target, the algo builds the ladder (`PositionOrderTarget.NewTargets`) and sends it through the strategy's
    path best effort (`TargetCore`, as `TryTarget`): risk clips it and never rejects it. The algo switches still apply: a stopped
    algo cancels everything.
  - Its state stays `Active` until the position first equals the target, then turns `Done`, and from that pass the strategy's
    own targets run, as after a cancel (`Algo.Target`): its orders replace the ladder's in the same zipper, with no cancel in
    between. The target stays `Active` on the server's row, but its revision is done: a later fill that moves the position away
    does not restart it; a new target (a new revision) does. A target the position already stands at ends at once.
  - The target itself is clipped to the strategy's own position limit (`MaxPositionQuantity` of its risk limit row, a spread's legs' rows,
    `PositionOrderTarget.GetTargetPositionQuantity`), read on every pass: MNQ's target 10 against a limit of 3 trades to 3 and
    ends there (the user's, 2026-12-14). The reached check, the ladder and the status line all use the clipped target. The
    ladder's orders are then clipped by the risk layer as any `TryTarget` order is (working orders count against the room).
  - With a `Done` target, the algo writes its state as `Done` for that revision, and the strategy's own targets run.
  - The state row is written only when its revision or status changes.
- **The ladder (`Pegged`).**
  - Remaining = target − position; its sign is the side.
  - The reference (`TryGetReferenceTicks`) is our side's best price (a buy pegs to the best bid, a sell to the best ask), or
    for `Mid` the mid rounded away from crossing. While that side of the book (both sides, for `Mid`) is empty, the algo sends
    nothing.
  - The nearest level is `max(0, TicksFrom − elapsed / CreepInterval)` ticks from the reference, where elapsed counts from the
    target's `NicTimestamp`. So an edit, which the server stamps again, restarts the creep.
  - `QuantityPerLevel` lots go at each tick further out, and the last level holds the rest. The ladder stops at the list's
    capacity (64, the algo's order cap), so the lots beyond it wait until levels fill.
  - Example: the strategy holds −3 and the best bid is tick 1,000. Target +1, 1 per level, 3 ticks from, 60 s creep, `Best`:
    remaining 4, so it buys 1 at each of 997, 996, 995 and 994. 90 s later 2 lots have filled (position −1, remaining 2) and the
    creep has moved one tick: 998 and 997. At +1 the state turns `Done` and the strategy trades again.
- **GUI.** In the order widget's Position tab (strategy workspaces only: the ServerStrategy has no algo), also opened by the
  "Position Order" on a row of the Positions or Algos widget.
  - On opening, the tab shows the working target to amend; with none, it fills the target with the position now, so a stray
    Send changes nothing.
  - Exit Position sets the target to 0. Send Target sends it `Active`; Cancel Target sends it `Done`.
  - The Create and Position tabs' instrument list reads "Symbol | Pos: quantity", the principal's position now (the user: "like
    when amending order"), as the Amend list reads "Symbol | Px: price  Qty: quantity"; each refresh pass (100 ms) updates the
    numbers in place, so the selection stays. The selected instrument is bold in the box; the open list's lines stay normal.
  - Layout: Target and Per Level side by side over Ticks From and Creep (s); then Reference beside the status line; then Exit
    Position, Send Target and Cancel Target in one row. The free height is shared evenly above, between and below the rows
    (the user: "evenly fill the empty space"). Narrower than 340 pixels (a phone, beside the 170-pixel ladder) the same grid
    puts each label above its input and the button words may wrap: one layout, a `ContainerQuery` on the form. A
    one-setting-per-row layout for the phone was tried on 2026-12-17 and reverted the same day ("we discussed this before").
  - The ladder beside the tab shows the typed target as the algo would trade it if sent now (before any creep), from the
    algo's own `NewTargets` and `TryGetReferenceTicks`. The reference is a border round its price in the price column, in the
    side's colour (bid blue buying, ask purple selling); a `Mid` whose true mid falls between two prices (an odd spread) is
    instead a line on their shared edge, across the price column only. Every price the ladder would put an order at has its bid
    cell (buying) or ask cell (selling) in a lighter shade of that cell's colour. A
    click sets Ticks From to the clicked price's distance from the algo's reference, 0 at or past it; Create and Amend still
    take the clicked price. At the target, or with that side of the book empty, there are no marks and a click does nothing.
  - Example: YM bid 47,596, ask 47,600, buying 4 at 1 per level, 3 ticks from. `Best`: a border on 47,596 and the bid cells of
    47,593 to 47,590 shaded; a click on 47,594 sets Ticks From 2. `Mid`: a border on 47,598, orders 47,595 to 47,592. With bid
    47,599: the line falls between 47,599 and 47,600, while the algo's mid, rounded down for a buy, is 47,599, so the orders
    are 47,596 to 47,593.
  - The ladder has no centre lock (the ➖ toggle was removed on 2026-12-17, the user: "completely remove this button"): the
    wheel scrolls it and a middle click centres it.
  - The status line reads both rows: no target; sent and waiting for the algo (shown for as long as the strategy is not
    running); working, as "#N: buys K to position T" (K the lots still to trade, T the clipped target; "sells" when the position
    is above it); done at the target, the strategy trades; cancelled.
- **Cost on the hot path.** With no target, one read of the row's sequence and a compare per `Target` call; no allocation. While
  a target works: a 64-byte copy when the row changes, the ladder build and a `Clock.Now` per call; still no allocation.
- **Residuals.**
  - The creep advances only when the strategy calls `Target`, so a strategy that calls rarely creeps late.
  - A server or strategy restart allocates the position again (`LoadPositions`, or the client's reconnect, which clears its
    position set), and the allocation resets both rows. Any working target ends, and the strategy trades on its own again. This
    matches the restart rule for the algo switch: nothing re-arms itself (a realtime strategy starts Stopped).

## Algo behaviours (2026-12-09)

A strategy's code labels what its algo is doing and why, so a trader watching a ladder can see in the AlgoWidget why a side
pulled or widened. The strategy's own code pulls or widens, and `SetBehaviour` records that it did. An algo may also act on a
behaviour its strategy turned on: `Algo.IsBehaviourActive` says whether any reason holds it on, and `TemplateLadderAlgo` rests
nothing while Pull is on and only its exits (the levels that take the position toward flat) while ReduceOnly is on. So a
strategy stops its algo only through a behaviour, never through an unlabelled flag: `TemplateStrategy0` pulls around soy
reports and weather runs for `ReportEvent` and `WeatherEvent` (2026-12-09; before, `Requote` took an `isPaused`). A widening
the strategy does itself is labelled the same way: `TemplateStrategy1` sets its ladder's `TicksBetweenLevels` to 2 and `Widen`
for `VolatilitySpike` while the second month's one-second volatility is above 6 ticks.

- **The call.** `Algo.SetBehaviour(AlgoBehaviour, AlgoBehaviourReason, isActive)` turns one behaviour on or off for one reason
  and returns `isActive`, so a rule reads as one `if`. A strategy calls it every pass with the rule's condition, so a reason
  clears itself once the condition is false. The template strategies do it this way, as they price:
  `bool isQuoteInvalid = _templateLadderAlgo.SetBehaviour(AlgoBehaviour.Pull, AlgoBehaviourReason.InvalidQuote, !isSecondQuoted || !isFrontQuoted);`
  and `Wait` for `Initializing` while their statistics warm up. Either way they `return` a NaN price, and the algo, handed it
  by `Requote`, builds no ladder and still calls `TryTarget`. Sending no targets cancels what is working; skipping `TryTarget`
  would leave those orders in the market while the label says Pull.
- **One writer per reason.** The strategy owns the template's InvalidQuote, because it sees every book it prices from;
  `TemplateLadderAlgo` checks its own book without a label (2026-12-09). Why: when the algo also wrote InvalidQuote from its
  own book alone, an unquoted front month had the strategy set the bit and the algo clear it on every book change, two row
  writes a pass and a widget showing no Pull.
- **Several at once, each with its own reasons.** The row holds, for each behaviour, a `Bitset32` of the reasons holding it on.
  A behaviour is on while any of its reasons is set. Why not one reason set shared by every behaviour: say Pull is on for both
  InvalidQuote and SessionClose. When the quote comes back, clearing InvalidQuote must leave Pull on for SessionClose, and the
  widget must be able to say which reason holds which behaviour. `AlgoState.BehavioursString` shows it as
  `Pull(SessionClose) | WidenExits(VolatilitySpike, EconomicEvent)`, in the `|` style of a reject's reasons.
- **Behaviours** (`AlgoBehaviour`, at most 14; 16 until 2026-12-21): Pull, PullBids, PullAsks, PullExits, Widen, WidenBids, WidenAsks,
  WidenEntries, WidenExits, ReduceOnly, HedgeOnly, Wait and Creep.
  - Entries add to the position and exits reduce it.
  - There is no PullEntries, because that is ReduceOnly.
  - Wait means "does nothing for a while", and what that means is the trader's choice.
  - Creep steps toward its price a tick at a time.
  - This ReduceOnly is the strategy's, acted on by its algo (`TemplateLadderAlgo`). The risk switch's ReduceOnly on the
    position is separate, and the RiskLayer enforces it (see "Algo stop").
- **Reasons** (`AlgoBehaviourReason`, at most 32; 64 until 2026-12-21), in groups since 2026-12-13 (the user: logical order; renumbered, so the
  widget lists them in this order too):
  - the strategy: Initializing 0 (its statistics are not yet initialized);
  - the market: InvalidQuote 1, LiquidityGone 2, VolatilitySpike 3, BidAskForecast 4, DailyPriceBands 5;
  - the calendar: SessionOpen 6, SessionClose 7, WeekClose 8 (renamed from EndOfSession and EndOfWeek), Holiday 9,
    FlatBy 10 (a contract the strategy trades or prices from is near its flat-by);
  - scheduled events: EconomicEvent 11, ReportEvent 12, EarningsEvent 13, WeatherEvent 14;
  - risk: DailyStopLoss 15 (the strategy's loss today has reached its daily stop);
  - the roll (2026-12-14, appended rather than renumbered into the calendar group, so a row written before keeps its
    meaning): RollIn 16 (the contract being rolled into, the position moving onto it), RollOut 17 (the contract being
    rolled out of, the position moving off it).
  A working position order is not a reason:
  the widget reads that from the position's `PositionOrderTarget` row.
- **The row.** `AlgoState` (`OrderType` 21, 128 bytes, two cache lines, one job each):
  - first line: `Header<OrderType>` @0 (4 bytes), 4 reserved, `IsOrderActive` @8 (`Bitset64`, the slots of the position's
    order block in use, see "Order rows"), 48 reserved;
  - second line: `Timestamp` @64 (when a reason last changed), then `ReasonsByBehaviour` @72 (14 × `Bitset32`, indexed by
    behaviour). Why together: the timestamp and the behaviours are written and read together, so one line serves both.
  - Until 2026-12-21 it was 192 bytes: 16 × `Bitset64` of reasons by behaviour, 128 bytes for a table of 13 behaviours × 18
    reasons. 32-bit sets and 14 behaviours fit the table and its timestamp in one line. The shared-memory entry (64-byte
    frame header + row) went from 256 to 192 bytes. Every process that maps `<server>/AlgoStates` (server, strategies,
    Workspace, Mirror, C++ server) deploys together; the Mirror's layout hash changes with it (L21).
  - Declined the same day: one 64-byte line with the table turned round (20 reasons × `Bitset16` of behaviours) and the
    order slots in it. It halved the entry to 128 bytes, but needed `Array20`, a private reason count per behaviour for
    `IsBehaviourActive`, and a reversed `BehavioursString`, about 35 lines more for the same speed. The user chose the
    simpler two lines; the cost is 64 bytes more per position (at 64 clients the region reaches the 2 GB limit at about
    174,000 instruments instead of 262,000).
  - There is one row per strategy position in `<server>/AlgoStates`.
  - The strategy's `Position` owns it (`Algo.SetBehaviour` and `IsBehaviourActive` call it): it writes the row when a reason
    changes, and stores `IsOrderActive` in place at every Create and Done (`Client.Create`, `Client.OnOrderState`).
    Why in place: one aligned 8-byte store, which a reader's copy never sees torn, costs about 0.6 ns where a row write
    costs about 5.6, and it touches only the first line. Why in this row: the widget can show an order the algo sent that
    the server never answered, and the Mirror reads only the order rows in use.
  - The server resets it when the position is made and when its strategy is admitted again, so a restarted strategy starts
    with no behaviours and no order slots, as it starts with no position order.
- **Cost on the hot path.** Measured with BenchmarkDotNet in a scratch copy, through a real `SharedArray` row, 8 rules a
  pass, on a desktop (2026-12-21, 192-byte row before, 128-byte row now):
  - a pass when nothing changes: 4.96 ns before, 4.42 ns now (one bit test a rule);
  - a pass with one flip: 8.57 ns before, 9.57 ns now (`Clock.Now` and the row write);
  - `IsBehaviourActive` × 8: 3.03 ns before, 3.89 ns now (one 4-byte compare a behaviour);
  - a Create and its Done: 0.98 ns for the two in-place stores of `IsOrderActive`;
  - no allocation.
  - The flip and `IsBehaviourActive` gaps are where the JIT placed the benchmark's loop, not the row: the code is the same
    loop (the new row tests a bit with fewer instructions and copies 128 bytes instead of 192), only the old loop got an
    alignment pad, and with loop alignment off (`DOTNET_JitAlignLoops=0`) the new row is equal or faster in all three.
  - A narrow set's bit test goes through `uint` (see "Bitset"); through generic 16-bit math it was 0.5 ns slower.
  On the box, the first write after the widget has read the row costs more (a reader on another core), but that happens only
  on a change. A rule that flips every pass writes every pass, and nothing smooths it out.

## Spreads must be two-leg +1/-1 calendars

`Spread` builds its risk legs as +1/-1, so any other shape (a butterfly, a ratio spread) would be
mis-risked. `Client.GetInstrument` throws `NotImplementedException` for a spread that is not
`LegCount == 2 && |weight0| == 1 && weight0 == -weight1`, before onboarding its legs and before
sending the allocate request. The check was first put in `Context.CreateInstrument`, but that runs
on the server's admin thread, and an exception there killed the whole server process. The server
does not check, so every client — a C++ one included — must refuse the shape itself.

## Fill span

`Server.OnFill(ref OrderState, Span<Fill>)` takes one fill event as one call: the order's state and its fills together,
never as two calls (splitting them once let a position pass its risk limit live). `fills[0]` is the order's own
instrument; for a spread that is the spread's id, units and price, which only count volume and move the spread's own row: its position,
and since a row banks whatever fills it, the same profit and fees as its legs' rows together, so never add it to them
(`RiskLayer.OnFill` releases nothing for it). For a spread, one fill per leg follows: the order's `OrderId` with only
`PositionId` rewritten to the leg's (from the spread position's `LegPositionIds`), quantity = spread quantity x leg weight,
price = the leg's price as received. An
outright's span is `fills[0]` alone. This is the contract for every adapter: the CME router builds it from
`ExecutionReportTradeSpread` (the spread first, then the legs), and the simulator builds the same span.

## Duplicate fills are dropped by cumulative quantity

iLink may resend an execution report (`PossRetransFlag`). A resent fill must not move position or
release risk twice. `Server.OnFill` drops the whole fill event — no stamping, locks, state write,
position, risk, forwarding or audit — when the event's cumulative `|QuantityFilled|` does not exceed
the order row's. That needs no extra state, and it rests on two assumptions, both to be confirmed
with CME:

1. the session delivers an order's fills in order;
2. the adapter always sets the event's `OrderState.QuantityFilled` to the cumulative filled quantity
   (`CumQty`, which In-Flight Mitigation keeps cumulative across replaces).

A corollary of the first: `WriteOrderState` keeps the larger filled quantity from any state, so a
non-fill state (a terminal cancel, say) whose `CumQty` already includes a fill not yet delivered
would make that fill look like a resend. In-order delivery rules that out. If CME says either
assumption does not hold, the fallback is a recent-set keyed by `FillId` (ExecID), on both the C#
and the C++ server. Drops are not counted or logged. A fill resent to a restarted server is the next section's.

## A fill after its order ended (2026-12-28)

A fill can arrive after the order's row says Done: the exchange reports the order cancelled, and then a trade it made first. The position must take
it, but the order's reservation is gone already: its Done released it. Until 2026-12-28 the fill released it a second time, and the row kept its old
filled quantity, so the same fill sent again was booked again. Example: a buy of 4 is cancelled with nothing filled, then its fill of 4 arrives:
position 4 and reserved -4, on the server and in the strategy, which would have let the next orders go 4 past the limit; sent again: 8 and -8.

- **`Fill.IsLate`** (@53, a reserved byte before; the fill stays 64 bytes) says that nothing is reserved for the fill. `Server.OnFill` sets it on every
  fill of the event, both ways, from the row before it writes the state: an order's normal last fill ends the order itself, so it is not late.
  `RiskLayer.OnFill` releases nothing for a late fill, on the server and in the client.
- **The row stays as the order ended it**, status, reason and `Seq`, and takes only the larger filled quantity, so the same fill sent again is dropped as
  any repeat is (see "Duplicate fills are dropped by cumulative quantity").
- **The client** gets a second Done with that quantity. `Position.IsRiskEvent` keeps it from the client's `RiskLayer`: the first Done freed the slot.
  When the strategy uses the slot again already, the id no longer matches its target row and the state is ignored.
- **The algo stops on the position (the user's, 2026-12-29).** No exchange that keeps its order can send such a fill: iLink delivers in sequence, and
  a cancel's report comes after the fills made before it. So a late fill is booked, and then the algo is stopped with its orders cancelled on every
  position of the same strategy that trades one of the fill's contracts (`Server.StopAlgosSharingLeg`): the position may be wrong there, and each of them
  works from it. A spread's fill stops the spread, its legs and the strategy's other spreads on them; a March fill stops March and its spreads.
  `Server.Alert` is raised with the text. Other contracts, other strategies and manual orders go on; a person resumes. Example: strategies 1 and 2 trade
  March corn; 1's buy of 4 is cancelled, then its fill of 4 arrives: 1's March goes up by 4 and 1 stops on March and on its March/May spread; its May,
  its wheat and all of 2 trade on.
- **A fill that is refused** (`ThrowFillRefused`: an order this server does not know, or one that is not its event's) stops the same positions, when the event's
  order names one, and throws; the caller alerts. It injects a `ControlFillRefused` (`ControlType` 206, never on a socket), because an unknown id can name a
  position of another CoreGroup's thread.
- **A manual order of a server workspace** names the firm's position, so its late or refused fill turns the master switch: every strategy stops in that contract.
- **`OnMissedFill`** sets it too: nothing is reserved for an order from before the server started. The client keeps its own check beside it
  (`Generation` against its first), because the mark says what the server had released, not what this client process ever reserved.
- **On file:** a fill's JSON has `IsLate` after `FillType`. A line without it reads as false.
- **Not covered.** If the server's row already holds the slot's next order, a late fill of the old one throws, is booked nowhere, and stops the algo on that position:
  the row cannot tell it from a repeat. It needs a new order on that slot to reach the server between the cancel and the fill. And a Done that
  already carries the filled quantity must not come before its fill, which would then be dropped as a repeat: the adapter's ordering.
- **Checked** with a server and a strategy, spread legs and the reused slot included: 27 cases, and 20,000 random orders, cancels, fills and late fills
  (6,691 ordinary, 1,724 late) with both reservations and both positions against a model. The code before fails 22 of the 27.

## A fill the last server missed (2026-12-28)

A server that dies can leave fills undelivered. iLink sees the gap in sequence numbers after the next logon and CME sends them again, but
the new server's order rows are empty, so `Server.OnFill` threw `unknown clientOrderId` and the position stayed wrong until corrected by
hand. Now `OnFill` hands a fill whose order row does not hold it to `OnMissedFill`, which books it from its ids alone.
- **Which orders.** Only one made before this server started, on positions it restored (`LoadAllocatedPositions`): its generation is
  below `_firstGeneration`, the generation of a process started when the server was. `Client` calls `OrderIdAllocator.RaiseGeneration()` as it
  connects, so a process older than the server (a Workspace, a strategy that was waiting) still makes ids above it. Any other
  unknown order throws and stops the algo on the position it names (see "A fill after its order ended"): in one run a fill always finds its row, so this is
  a repeat of a replaced order's or a bug.
- **Only this week's fills (the user's, 2026-12-28).** A fill that traded before the week whose position ids the server holds began (Sunday 00:00 UTC of the date
  given to `LoadAllocatedPositions`) throws and is not booked: order ids and position ids start over each week, so last week's name another position now. Example: position 5
  was corn on Friday and is gold on Monday; a corn fill missed on Friday and sent again on Sunday would have moved gold. The message names the fill, its price and time, and
  the position is corrected by hand. A fill with no exchange time counts as earlier: nothing shows that it is this week's.
  This is asked first and stops nothing: the position its id names now is another.
  A server started on Sunday before 17:00 Chicago holds last week's numbers, and one started later the same day begins the new week's: a fill between the two is of this
  week by the rule above and still of the old numbers. `_weekBegin` does not catch it. CmeServer's `_numberedFrom` (when the week's file was begun) does, and is the only guard: keep it.
- **What is booked.** The strategy's row and the server's, the risk layer's position and session fills, the records and `Fill`. No order state: there
  is no row. No release of reserved risk, on the server or the client (`isReserved` false): nothing was reserved in this run.
- **Never twice.** `LoadAllocatedPositions` reads the fills each restored book's file holds, the server's and the strategy's apart, and
  each missed fill booked is added. A resent fill goes only to the book that lacks it, so a crash between the strategy's record and the
  server's is made good too. The key is the order id (with the leg's position in it) and the fill id: CME repeats a fill id on other
  orders (164 of 6,398 in Production, 2026-12-16 to 12-24), and order id with fill id never (HFT_cpp's count).
  One lock guards the two sets: several CoreGroup threads can book missed fills at once.
- **The files are complete by then.** Logging drains a dead server's rings and drops its links before it accepts the next server's, and
  the constructor waits for that. A fill line newer (by NIC time: a resent fill keeps its first exchange time) than its book's last
  position line is not counted as booked: the crash fell between the two lines, and the restored position lacks it. It is printed.
- **The adapter's part.** It must keep the sequence number it asks from only after `OnFill` returned, or a crash in between loses the fill for good;
  a repeat is harmless.
- **Residuals.** Two fills of one book with one NIC stamp, split by the crash: the second counts as booked. A server started before Sunday 00:00 UTC
  sees ids made after it as older than itself (generations restart then): only an unknown order's fill is affected. A power loss
  can lose lines of either file.
- **Cost.** None on the fill path: the branch that threw. One compare per fill on the client. Startup reads the week's positions' fill files.
- Verified in a scratch program over five server runs with Logging live, each run killed at once after its last fill, 17 checks: booked fills resent change nothing; a missed
  partial fill and a missed spread fill book the order's instrument and both legs in both books; a live order in this run keeps its
  reservation; all of it again after a second crash; the strategy's last position line removed: only its book takes the resend; one leg of a spread trade in no file at all: that leg alone is booked, in both books; an unknown order of this run and a position not restored throw. Not run: against CME.

## A refused Create: Done first, then the reject

CME answers a refused new order with one report; the C++ InstrumentRouter turned it into two
messages, reject then Done/Rejected state, and the C# simulator synthesised the same pair the other
way round. The order matters to the algo. With the reject first, the reject releases the in-flight
reservation while the state row still says InFlight, so for a tick `ActiveTargets` still shows an
order that is dead and the algo sees room it cannot account for. With the Done first, one message
releases the reservation and hides the order together, and the reject after it only explains why:
the same shape as a fill, where the state carries the risk change and the event explains it.

So the server owns it. `Server.OnOrderRejected` is the entry point for every refused target: the
exchange's (the adapter calls it) and the server's own (`OnOrderTarget` calls it when `ValidateOrder`
refuses, after writing and publishing the Create's InFlight row, so a server- and an
exchange-refused Create send the client the same sequence: InFlight, Done/Rejected, reject).
A Create refused for its row (another order is live there, or the row is not its sender's) is the
one exception: it has no row, so `OnOrderTarget` sends the reject alone (see "Order rows"; until
2026-12-25 the server relied on clients never sending one). For any other refused Create it
publishes a `Done`/`Rejected` state through
`OnOrderState` before the reject: `WriteOrderState` merges it into the InFlight row (keeping
`TimeInForce` and the queue fields), `RiskLayer.OnOrderState` releases everything the order holds,
and the reject that follows finds nothing left to remove. Adapters send only the reject; the
simulator's `OnExchangeOrderRejected` now does exactly that. An adapter that still sends its own
Done afterwards is harmless (`WriteOrderState` ignores a second Done, so nothing is released twice)
but the duplicate is forwarded to the client, so the C++ router should stop sending it. The
synthesis sits after the `OrderNotFound` → `StateIsDone` mapping and inside the same-order check,
so the mapping sees the row's real status and a reject for a slot reused by another order writes
nothing. A refused Replace or Cancel gets no state at all: the order is still working, unchanged.

**How a client ends an order.** A `Client` frees an order's slot (target Done, the position stops counting it, the slot
id is free) only on the order's `Done` state (`OnOrderState`):

- **Refused by the server or the exchange** (source `Server` or `Exchange`): the reject alone never deallocates. The
  server saw the order, so it owns the order's end: the slot is freed by the `Done` state, which for a refused Create the
  server publishes just before the reject (above). The reject only marks the target answered.
- **Refused by the client's own checks** (`Validate` in `Send`, or no free slot): refused synchronously inside `Create`,
  before the target row is written or the position counts it, so `Create` just frees the slot id it took.

Nothing refuses on a client's behalf after it sent an order: a remote desk's orders are sent by the ManualClient beside
the server, and a call clicked on a stale screen is dropped by the Local Mirror before it reaches one (see "Remote
workspaces"). A refusal of an amend or a cancel never deallocates: its order may be working at the server, whose state
rows still decide its end.

## NIC timestamps (2026-10-24)

`OrderHeader.NicTimestamp` is when a message reached this machine, or, for a message the server or a client makes, when
it was made. Each stamp has one owner: whoever receives or creates the message.

- **From the exchange** (order states, fills, rejects): stamped where it is received. Live (C++): the router's NIC
  hardware stamp when it has one, else the kernel-socket read stamps `Clock::UtcNow()` as it reads the message; zero never
  reaches the server. Simulation: `ServerSimulator` stamps each at its arrival time (exchange time + latency). The server
  keeps the stamp: `OnOrderState`, `OnOrderRejected` and `OnFill` write none. A fill's state and its fills share the one
  stamp of their execution report, which keeps ring order (state, fill, position) in the audit.
- **Made by the server**: stamped `Clock.Now` where it is made: its own refusal (`OnOrderTarget`, after
  `NewOrderRejected`, whose header is the target's and so carries the client's send time), the InFlight state, the cancels
  it sends, position rows. A refused Create's Done takes its reject's stamp (`NewRejected`), so the two match whichever
  side refused.
- **Made by a client**: its targets, stamped `Clock.Now` as sent (`Client.Send`).
- **Why not "stamp when zero":** the server's own refusal arrives at `OnOrderRejected` already stamped (the client's send
  time), so a zero test would keep it, and the reject would sort before the InFlight state it answers. Until 2026-10-24
  the server overwrote every exchange message's stamp with its own clock, so a hardware stamp never reached the row.
- **Clock:** a hardware stamp must be on the same clock as `Clock::UtcNow()` (the NIC's clock disciplined to the system
  clock); Logging sorts each audit by `NicTimestamp`, and strategy latency compares `TriggerTimestamp` with send stamps.
- Checked (scratch MicroOutright backtest, 2026-01-01 to 01-20, before and after): every audit record's stamps identical;
  the server's audit identical record for record. The strategy audit's record order differed, as it does between any two
  runs: Logging writes a few dozen records per run out of stamp order (22 to 39 in three runs), so sort by
  `NicTimestamp` before reading cause and effect.

## Process guards aligned with C++ (2026-10-05)

Agreed item by item with the C++ side (C++ `csharp_alignment_report_2026-10-05.md`); C++ was the
reference for each:

- **`mlockall` failure stops the process.** `Memory.EnsureMLocked` (first shared or anonymous
  region) throws when `mlockall(MCL_CURRENT | MCL_FUTURE)` fails, typically a memlock limit
  (`ulimit -l`, `LimitMEMLOCK`) set too low. An unpinned process can take page faults of several ms
  on its hot path, and a misconfigured live box would otherwise trade with one stdout line as its
  only warning. It is a locked run-once method, not a static initialiser: a throwing type
  initialiser would cache its exception for the life of the process, whereas C++ `call_once`
  retries after a throw.
- **SIGHUP shuts down cleanly unless the process was started under `nohup`.** `Application` reads
  the inherited SIGHUP disposition (`sigaction`) before registering its handler; if it is `SIG_IGN`
  (what `nohup` does) no handler is installed and the process keeps running when the session drops.
  Otherwise a closed terminal runs the exit actions (a server cancels its orders) and exits.
- **The server name is validated before `InitDirectories` deletes anything.** In simulation
  `InitDirectories` wipes the server's sub-directories; it now calls
  `ServerContext.ThrowIfInvalidServerName` first, so a simulation run pointed at a live server's
  name throws without touching a file (before, the name was checked only in the `ServerContext`
  constructor, after the delete).
- **A `SharedArray` larger than `int.MaxValue` bytes is refused.** C++ memory takes `int32` lengths;
  both sides throw rather than map or truncate a larger region.
- **`Clock.Start` clears `IsRunning` however it exits** (in its `finally`, before `Stopped`): a
  `Started` or `Exception` handler that throws skipped the `Run*` epilogue, and the "Stop Clock"
  exit action then waited forever. **`ConsumeReminders` pops only a due reminder**:
  `LockedPriorityQueue.TryDequeueIfAtMost` checks and pops under one write lock, so a
  `TryRemoveReminder` between the peek and the pop cannot make the next, not-yet-due reminder run
  early.
- **Server restart replays allocations through the client path.** `LoadInstruments` calls
  `OnAllocateInstrument(clientId, ref …)` for every recorded line, restoring the client's
  allocation bit, the admin reply and the `AllocateInstrument`
  callback an exchange adapter needs to rebuild routers for orders still working after a restart.
  A host must call `LoadClients`, `LoadInstruments`, `LoadAllocatedPositions` and `LoadPositions`, in that order.

## Server read loops throw; the caller reports

`Server.ReadAdmin` and `Server.ReadExecution` may throw (for example an allocation request whose
client or instrument header id is out of range, or a spread whose legs are missing). They do not
catch, because the right reaction is the caller's, and an exception that escapes a thread kills the
process — which is what the butterfly check did when it lived on the admin thread.

- **Realtime:** the caller wraps each call in try/catch and reports to `AlertManager.OnException`,
  then keeps polling, as `Scenario`'s `ReadSocket` loop does.
- **Simulation:** the calls run inside the Clock's `Interject` callback; the Clock catches each step
  and raises `Clock.Exception`, which `Scenario` and the workspace wire to the `AlertManager`. The
  simulator's pre-clock admin drain on its Init thread runs outside any Clock callback, so it wraps
  `ReadAdmin` itself and reports through `Clock.OnException`, which raises the same event.

One call is not covered: after the drain, the same Init thread calls `OnInterject(Timestamp.MinValue)`
directly, outside any Clock callback and outside any try/catch, and that runs
`_server.ReadExecution(ServerCoreGroupId)` once. An exception there escapes
the Init thread and kills the process. Known; listed under Open items.

## Instrument header immutability

Instrument headers are append-only: a header's identity (exchange, root, type, maturities) never
changes after it is written, and header slots are never reused within a server's run. The symbol strings a
GUI shows (`ServerContext.GetSymbolStrings`, computed once per headerId and cached on the server context) depend
on this; a restarted server is a new run, so a remote desk rebuilt on it renews its contexts and so starts them over (`ContextManager.Renew`, see
"Restarts" under Remote workspaces). A GUI warms the cache only after `ManualClient.Open` returns: on a remote desk the
copy fills row by row while the Mirror starts, and only a complete copy is opened to GUIs, so an earlier warm-up cached "?"
for every spread whose legs had not arrived yet, until the Workspace closed. If slot reuse or identity rewrites within a run are ever introduced, the
cache needs a generation check. Mutable header fields
(`TradingStatus`, `TickSize`, `InstrumentId`) are outside the cache and always read live.

## Fixed-size strings hold their bytes in an inline array (2026-12-16)

`String4`..`String512` keep their characters in an `[InlineArray]` (`Array8<byte>` and so on, `Tools/Array.cs`), not a
`fixed byte` buffer. Why: the compiler does not track a fixed buffer, so a struct's parameterless constructor (`public
struct InstrumentDefinition()`) zeroed every field except its strings, and `new() { ... }` in a reused stack slot kept the
last value's text. Found by HFT_cpp's reconciliation: in a loop, `new() { Root = "EW1" }` after ES came out with
ProductGroupRoot "ES" and Exchange "XCME". A reflection sweep of the 50 structs with such a constructor found 13 that left
strings stale (InstrumentDefinition, StockDefinition, Fees, MessageEfficiency, AllocateClient, AllocateInstrument,
CoreGroup, ServerHeader, ContractEvent, EconomicEvent, SessionEvent, SessionEventFilter, MirrorGui) and 0 after the
change. No harm was found on disk or in memory before it: the server overwrites `AllocateInstrument.Symbol`, every other
site sets its strings, and the 9,581 segment session events all hold an empty `ProductGroupRoot`. Sizes and layouts are
unchanged, and so is the Mirror's layout hash (it hashes sizes). HFT_cpp reports C++ as not affected (nothing to port).

## Bitset: one generic struct, four widths (2026-12-21)

`Tools/Bitset.cs` is `Bitset<T>` over an unsigned integer; `Bitset64`, `Bitset32`, `Bitset16` and `Bitset8` are global
aliases for `Bitset<ulong>`, `<uint>`, `<ushort>` and `<byte>`, declared once in `Tools/Bitset.props` (`<Using ... Alias=...>`).
Why: a narrower set (for example `AlgoState.ReasonsByBehaviour`, 14 × `Bitset32` since 2026-12-21, 56 B instead of 128) needed the same
members, and a copy per width is four copies of one file. Behaviour and layout of `Bitset64` are unchanged: a struct of
one `ulong`, 8 bytes; an old-vs-new differential test (2,000,000 random masks and indexes over every member, plus 1,000,000
for `Bitset8` against the 64-bit one truncated) found 0 differences.
- **Cost.** JIT, .NET 10, scratch benchmark of the old struct against the generic one: Set+Test 1.352 vs 1.363 ns, walking
  the set bits 4.333 vs 7.283 ns (the same tzcnt/blsr/popcnt instructions, only the block layout differs, 113 vs 115 B
  of code), GetNthSetBit 4.782 vs 4.781 ns, AtomicSet 2.701 vs 2.540 ns (noise ±0.23). NativeAOT code was not measured.
- **Width-specific code** is a `typeof(T) == typeof(...)` branch, folded away per width by the JIT: `AtomicLoad`
  (`Volatile.Read`), `AtomicSet`/`AtomicClear` (`Interlocked.Or`/`And` for 64 and 32 bits; 16 and 8 bits have no
  `Interlocked.Or`, so a compare-exchange loop), `GetNthSetBit` (64-bit `pdep`, else the 32-bit form), and the indexer's
  read: a narrow width tests its bit through `uint` (the index masked to the width, as before), because generic 16-bit math
  added zero-extensions, about 0.5 ns a test in `AlgoState`'s `SetBehaviour`; the 64-bit read is unchanged.
- **Narrow `GetNthSetBit` past the last set bit** returns 32, not the width; callers ask only for n < `Count`.
- **JSON**: `BitsetJsonConverter<T>` writes every width as its mask, one number, as `Bitset64` always was.
- **Where the aliases live.** A global alias is not written into the DLL, so every consuming project must declare it.
  `Tools/Bitset.props` holds the four lines; `HFT.targets` imports it from source, and `Tools.csproj` copies it into the
  output, so it ships beside the `Tools.dll` that defines `Bitset<T>`. Strategies get it through `Strategy.targets`
  (see "One build for every strategy").

## One build for every strategy (2026-12-21)

The strategy codebases build against the PRODUCTION snapshot (`PRODUCTION\PRODUCTION\bin\<Configuration>\net10.0`), never HFT's
source, so work in progress in HFT cannot break them until PRODUCTION is rebuilt. Their build settings used to be a 50-line
`HFT.targets` copied into every codebase (15 identical copies, one more with an extra line). Now:
- `HFT\Strategy.targets` (in git) is that build: framework, AOT, GC settings, the snapshot's references and copies, and
  `Bitset.props`. `Build.csproj` copies it into `Build\bin`; `PRODUCTION\HFT.targets` copies it and `Bitset.props` into
  PRODUCTION's bin folder, so it is part of the snapshot and always matches the DLLs beside it (`ProductionBin` is its own folder).
- Each strategy codebase's `HFT.targets` is three lines importing
  `..\PRODUCTION\PRODUCTION\bin\$(Configuration)\net10.0\Strategy.targets`; a codebase's own extras go below the import. Its
  projects still import `..\HFT.targets`.
- Why not import `HFT\HFT.targets` from a strategy: it changes with HFT's working tree before PRODUCTION is rebuilt (an alias
  naming `Bitset<ulong>` against an old PRODUCTION `Tools.dll` that has no such type breaks every strategy), and it builds and
  runs HFT's Generator.
- A change to `Strategy.targets` reaches strategies at the next PRODUCTION build, with the DLLs. Converted 2026-12-21: the 13
  PRODUCTION folders (backups `HFT.targets.backup-2026-12-21` beside each). Not converted: Bitcoin, QueueConveyor and
  Template (same old copy), and the codebases on their own build (Features and the Markout ones link `HFT\Build` live;
  MarketMaking, Adrian, ProxyTest, Databento).
- `PRODUCTION` took Staging's place on 2026-12-30 (the user): it copies the library as Staging did and adds `PRODUCTION.dll`, the code the strategies
  share. A library change reaches them after `Build`, then `PRODUCTION`, are built.
- PRODUCTION_Second's extra `System.Threading.ThreadPool.ThreadTimeoutMs = -1` was dropped: the GC monitor no longer uses a
  pool timer (see "The GC monitor runs on the Clock thread").

## The strategy loop's thread (2026-12-16)

A realtime strategy's socket loop spins at SCHED_FIFO 99 on its CoreGroup's strategy core. It used to spin on the main
thread, pinned there by `Scenario.Start`. But .NET (CoreCLR's PAL) gives every thread it creates the *process's*
affinity, which Linux reads from the main thread, whichever thread asks for it (measured on .NET 10: a thread created by a
helper pinned to core 0, while main was pinned to core 63, came up on core 63). So every runtime thread made after the
pin (a thread-pool worker, a timer thread) came up on the strategy core behind the spinning loop and never ran, and its
creator waited in `Thread.Start` for ever. On the box (NewReleaseCheck, 2026-12-16) the Clock thread was the creator, so
every timer stopped: no server-alive poll, so the strategy outlived its server, and Ctrl+C did nothing.

Now the main thread pins itself to the housekeeping cores before building anything (as the Mirror does), so every thread
the runtime makes lands there, and the loop runs on a thread of its own (`Scenario.RunLoop`, named after the first
client) that pins itself to the strategy core. Main joins it, then runs the exit as before. `PinCurrentThreadToCore`
returns false when the OS refused the affinity or the priority (it prints which); the loop then alerts once and runs anyway. Hot path
unchanged: the same loop body on a different thread.

## Names are ASCII (2026-12-16)

A shared region and its lock are keyed by the region's name after `Sanitize`, which keeps `[A-Za-z0-9_-.]` and turns
everything else into `_`. C# replaced per UTF-16 character and C++ per UTF-8 byte, so `Café` was `Caf_` in C# and
`Caf__` in C++, and a C# and a C++ process given the same non-ASCII server, client or strategy name would have mapped
different regions. Both now refuse a non-ASCII name in `Sanitize`: `"Tools.Sanitize: '<name>' holds non-ASCII '<char>',
must be ASCII; rename the server, client or strategy"`. ASCII names sanitise identically on both sides, as before.
Startup only (a region is opened once).

## Refused allocation (2026-12-16)

`Client.GetInstrument` and `Client.GetPosition` write their request on the admin channel and block until the server's
reply. Before, a server that threw while carrying out the request (a missing fee file, a leg it could not resolve) alerted
and never replied, so the client waited forever at startup. Now `Server.ReadAdmin` catches the failure, replies with the
request as the client sent it but `InstrumentId` -1 (`AllocateInstrument.NewRefused`, `AllocatePosition.NewRefused`),
and rethrows, so the alert still fires. The client throws `"Client.GetInstrument: <symbol> refused by server <server>;
see the server's log for why"` (`GetPosition` likewise). Exactly one reply per request: the server writes its success
reply as the last step of `OnAllocateInstrument`, after the `AllocateInstrument` event, so nothing can throw after it. A
spread's legs reply nothing of their own, so a refused leg refuses the spread. The layout is unchanged (`InstrumentId`
was already -1 on the request). Cold path: admin channel, startup and rolls only.

Verified in a scratch simulation with the server forced to throw: on the instrument, the strategy stops with
`Client.GetInstrument: Future XCBT YM 2025-12 refused by server ...`; on the position, with `Client.GetPosition: ...`;
unforced, the run allocates its five instruments and ends with exit 0.

## Json resolver (2026-12-16)

Every assembly registers its source-generated JSON context with `Json` from a `[ModuleInitializer]`
(`Json.RegisterContext`), and `Json`'s proxy resolver walks the registered contexts to find a type's info. The walk used
to hold the resolver's lock while it called each context. That deadlocked Logging once on the box (ILink3, 2026-12-16,
open item A30). .NET runs an assembly's module initializer the first time any thread touches one of its types; a
`typeof` comparison is enough (measured: `typeof(string) == typeof(Data.FileType)` registered `DataJsonContext`). Every
generated context's `GetTypeInfo` is a chain of such comparisons. So:

- the Logger thread, writing the `.server` connect's log entry, held the resolver's lock and touched a Data type, so it
  waited for Data's initializer;
- the listen thread, setting up the `.audit` tap, was first to touch Data (`FileType`), so it was running Data's
  initializer under the runtime's init lock, and the initializer's `RegisterContext` waited for the resolver's lock.

Neither could move. The listen thread never answered CmeServer, and `Logger.Dispose` waited for ever on the Logger
thread, so Ctrl+C and SIGTERM ran the exit chain and then stopped in `Dispose LoggingServer`. It depends on which thread
touches a new assembly first, so it is rare: 300 rounds of the real Logging racing a `.server` and `.audit` connect did
not hit it.

Now nothing is called while a lock is held. The registered contexts are an append-only array that `Register` replaces
with a longer copy under its own lock; a walk reads the array once with no lock. A context registered mid-walk, by this
thread or another, is appended, so the walk rereads the array after its last element and visits the newcomer, as the old
index walk did. Concurrent walks may build the same type info twice; `JsonSerializerOptions` keeps one. Cold path:
serialisation only; `Register` allocates one array per assembly at load.

Verified by a scratch test that makes the race certain: a context's `GetTypeInfo` touches a class whose static
constructor (standing in for a module initializer) calls `RegisterContext` while another thread runs that constructor.
The old `Json.cs` deadlocks 3 runs in 3 on Windows and 3 in 3 on Linux (WSL); the new one finishes 5 in 5 and 3 in 3.
The real Logging then took 100 racing rounds with no hang. C++ has no runtime resolver (glaze is compile time): nothing to
port (C52).

## The order of spreads: the caller sorts, the server refuses (2026-12-28)

**Whoever publishes instruments sorts them. The library never sorts: it throws on a spread out of order** (the user's, 2026-12-28).

- **The order.** Within one product (exchange and root), spreads go nearest first: by the last trade of the first leg to stop trading, then by the last trade of
  the last one. Equal ones may follow each other. A leg that is not a future counts as the nearest. Example, corn: Mar/May, Mar/Jul, May/Jul. Mar/May after
  Mar/Jul throws. Products do not affect each other, and a spread's legs still come before it (see "Fees").
- **Who is the caller.** Live, the CME server, for every spread it serves: its order passes on all 102,183 Production and 102,189 NewRelease spreads
  (HFT_cpp, 2026-12-28). In a backtest, whoever calls `ServerSimulator.OnInstrumentDetails`:
  `Scenario.AddProductSearch` publishes a product's files in file-name order, and a spread is named by its months, so 341 of the catalog's 342 products
  with spreads come out in order (144,214 spreads checked, 2026-12-28). The other is LNG by the day (XNYM LNG), several of whose contracts stop
  trading on one day: a backtest that loads its spreads throws until its caller sorts them.
- **Where.** `ServerContext.OnInstrumentHeader` (`ThrowIfSpreadOutOfOrder`) names the spread, its last trades and the ones before it. A refused spread
  is not published, and the next one in order goes on.
- **Why.** `Strategy.GetSpread` takes the first spread that fits. The live server listed a month's calendars in no order, so asking for Mar/May could return
  Mar/Jul (ILink3 counted 111 of 153 wrong). It also took a spread with a leg on another root, live cattle against lean hogs. Now both legs must be futures
  of the asked root, bought and sold one for one in the same number, and the first that fits is the nearest.

## Rounding to ticks (2026-12-28)

`Instrument.FloorToTicks`, `CeilingToTicks`, `FloorPrice` and `CeilingPrice` take a price within 0.000001 of a tick as that tick. The difference of two prices is
rarely exact in binary: 3,650.0 - 3,670.1 at a tick of 0.1 came out a hair below -201 ticks, and the floor gave -202. Of 200,000 random differences 25 to 30%
came out one tick off at 0.1, 0.01, 0.005, 0.0005 and 0.00005, none at 0.25 or 1; now none do, and a price between two ticks rounds as before.
`RoundToTicks` was never affected.

## Spread names

A spread's `Symbol` names its instrument's risk-limit, position and fill files, so it must differ between spreads. The
spread's root appears once, up front. A leg on that root is its signed weight and its date ("+2026-10-30", "+22026-10-30"
for weight 2); a leg on another root is its signed weight, a space, then its own ticker ("- ZQ 2028-04-30"). So SR1 Apr28
minus ZQ Apr28 is `Spread XCME SR1 +2028-04-30 - ZQ 2028-04-30`, short `SR1 +Apr28 - ZQ Apr28`. Why the space: roots start
with digits (10Y, 6E) and so does a weight, so "+210Y" could not be split. `Symbology.FromString` reads a token too short
to hold a date as such a leg's sign and weight. Calendar spreads kept their names when this came in (2026-10-28); the
3,882 spreads on CME_Production with a leg on another root were renamed. Before, 893 names on CME_Production were shared
by two or more spreads (10Y minus 5YY and 10Y minus 2YY were both `10Y +2026-10-30 -2026-10-30`).

Accepted residual: 127 spread names and 1,550 future names are still shared on CME_Production, by instruments the header
cannot tell apart (for example 22 DDB futures all maturing 2026-10-30 with the same tick and multiplier, apparently one per
trading day, and spreads over them). Those share their files until the header carries what distinguishes them.

## The 64-level book: deleting a price better than the best changes nothing

`SideByPrice64` is a 64-slot ring indexed from the best, so a price 1 to 63 ticks better than the
best shares its slot with the price 64 ticks further back (1 to 63 ticks worse). Nothing can rest
better than the best, but feeds do send deletes for such prices, and the delete path used to run
on the shared slot: it cleared the worse, real level there and reported delta 0. A delta of 0 is
not broadcast (`TrySetAsDeltas` returns false, `Server` skips the write), so the server's book lost
the level while every client kept it, and the two books stayed different until that price was set
again; a stale level can later cross the book. Example: best bid 13230 with 13190 resting
(40 ticks back); a delete for 13254 (24 better) lands on 13190's slot and wiped it. Now
`TrySetQuantity` returns false with delta 0 for any delete of a better price, which also covers
the far-better (64+) delete the code already ignored. Found by the self-crossing investigation of
2026-10-13: a server-to-client replica fuzz diverged in 616 of 3,000 runs before, 0 after.
Cost, measured (BenchmarkDotNet, JIT, dev PC, 4,096 mixed updates): about +1 ns per update
(19.9 → 21.4 ns with identical work, 18.6 → 19.5 ns with 2% better-price deletes), within about one
standard deviation per run, no allocation; kept, because correctness comes first. Not measured
under NativeAOT. The C++ server is a port of this type and needs the same change
(cpp_alignment_report_2026-10-12.md P23).

## Two kinds of book: the server's is shared, a strategy's is its Instrument's (2026-10-16)

- **The server's book** is the shared region `<server>/MarketsByPrice`, one row per instrument. The server writes it (under
  the row's sequence bump); every other process reads it through its own `Context` (`GetMarketByPrice64`,
  `TryReadMarketByPrice64` for a whole copy): the GUI's ladders and Send Order, each strategy's starting snapshot, and the
  Mirror, which copies it to a remote desk. A GUI's (and the server's) positions mark P&L to it through
  `Context.TryGetImpliedQuote(instrumentId)` (see "Implied quote"), which reads each best bid and ask in place between two reads
  of the row's sequence, copying nothing. A row being written is tried again, up to 1,000 times (tens of microseconds; a write
  takes under one), never for ever: a writer that died mid-write leaves the row odd for good. Until 2026-12-30 one try was all, and
  a busy book's open position showed `NaN` for that refresh: 0.4 to 0.5% of reads of GC Dec26 in a running backtest (33,000 to
  40,000 writes a second), 0.02% of Feb27; since then none in 199,000 reads.
- **A strategy's own book** is a plain `MarketByPrice64` field of each `Instrument` (`Instrument.MarketByPrice`). The
  process's feed (since 2026-12-03 one per process, see "One feed per process"; before, each Client) fills it on the feed
  thread: the server's book as the snapshot when the instrument is first subscribed, then every
  delta, update, snapshot and trade from the feed (a trade takes its lots off, see "A trade moves the book"). Only that thread reads it (the algo's quotes, `Position.TryGetQuote`, the
  queue estimate, and the strategy's own P&L), so it takes no sequence bumps. In a process with no feed (the server, a
  GUI) the field stays empty and nothing reads it.
- **Which book a quote comes from** is the context's to decide (`Context.TryGetQuote`, which `Position.Profit` marks to, and
  `Context.TryGetImpliedQuote`, which `Position.ImpliedProfit` marks to):
  a context open for writing, which only a strategy's own process has, gives its instrument's own book; any other (a GUI,
  the server) the server's. So a strategy never reads the server's book for P&L, and a GUI's P&L, on the box or a remote
  desk, is the server's.
- **Open (2026-10-16): a strategy's timers race its trading thread in realtime.** In simulation one thread reads the
  socket and fires every Clock reminder; in realtime `Scenario.Start` reads the socket on the main thread and runs the
  Clock (reminders, `TickTocker`s, `TickTock`) on a background thread. A reminder that reads strategy state, such as a
  P&L series calling `Position.Profit` (the instrument's own book and cached quote), can see a torn value. The cached
  quote was already read this way before; the own book now is too. Proposed fix: in realtime the trading thread fires
  the due reminders on its idle passes, as simulation does, and a strategy process runs no Clock thread.
  Since 2026-12-09 the template strategies' calendar reminders (`TemplateStrategy1`'s flat-by and corn reports,
  `TemplateStrategy0`'s flat-by, soy reports and weather runs) set their algo's behaviours on the Clock thread, so live an AlgoState
  row has two writers, the reminders and the strategy thread's `SetBehaviour`; the same fix leaves one.
- `Instrument.TryGetQuote(out quote)` is the own book's quote: the one the feed last set, else read from the book;
  `Instrument.TryGetQuote(in book, out quote)` is the one quote rule (open, both sides present) for any book.
- Until 2026-10-16 each strategy's book was a shared region under its own directory, written under sequence bumps
  because a strategy workspace's P&L read it from the GUI process (through a retry loop that would have spun forever on
  a row left mid-write). That P&L now marks to the server's book, which also gives a remote strategy workspace its P&L
  (the strategy's region was never copied to a desk).

## A strategy's book starts exactly at the server's (2026-12-03)

- **The rule.** When a client opens an instrument's data socket, its own book equals the server's at one point in the
  instrument's ring, and every ring message after that point is applied exactly once.
- **What went wrong before.** The server changed its book under the row's lock, released the lock, then wrote the ring
  message. The client emptied the ring, then copied the server's book. A change the server made between those two client
  steps was in the copy and still unread in the ring, so the client applied it a second time. The book's own check (a
  message older than the book is dropped) removed every such message but the newest, and any that shared its exchange
  time. Nothing was ever lost; the only fault was the second application.
- **Example.** Bid 10 at 100. The server takes it to 15 and the ring carries +5. A copy taken after that holds 15; the
  client then reads the +5 and holds 20. When the level is deleted the server's book is empty and the client's keeps 5.
  The ring carries changes only (the server turns a snapshot into its changes before writing), so nothing put it right
  before the process restarted.
- **Where.** Never in a backtest: one thread writes the feed and opens the socket. Live, at every start and every roll,
  whenever an update landed in the window of one empty ring read plus one book copy.
- **The server's half** (`Server.OnMarketByPrice`, `Server.OnTrade`): the ring write is inside the row's lock. A reader's
  copy of the row is always taken between two locked sections, so every change in the copy already has its message on
  the ring, and no change outside the copy has one there. A snapshot's diff is still worked out before the lock is taken.
- **The client's half** (`InstrumentFeed.Subscribe`; until the feed, `Client.OpenInstrumentDataSocket`): empty the ring, copy the book, read the ring once more; if a
  message arrived, do all three again. It ends on a pass in which the server wrote nothing between the last empty read
  and the read after the copy. Then every message the copy holds was read and discarded, and every message still to
  come is not in the copy.
- **Both halves are needed.** With the server's half alone, a change made between the empty read and the copy is still
  applied twice. With the client's half alone, a change whose ring write comes after the client's last read is.
- **What the last read discards.** A message read by the check is discarded like the drained ones. A status or
  settlement that arrives during the seeding is therefore treated as having arrived before it, as one that arrived a
  moment earlier already was; the order gates read the instrument header's status, not the ring.
- **The readers of the server's book.** The lock is now held for the ring write as well, so a reader that copies the row
  (`Read`) waits a little longer, and so does a quote read in place.
- **The older-than-the-book check stays** as it was: it still drops a message that is out of order for any other reason.

## One feed per process (2026-12-03)

- **The rule.** A process reads each product group's ring once (see "One ring per product group") and keeps one book per
  instrument, however many of its algo clients
  subscribe the instrument. `ContextManager.InstrumentFeed` (`Provider/InstrumentFeed.cs`) owns the ring readers, the
  set of books that changed in this pass, and for each instrument the list of clients that subscribed it.
- **Before.** Each algo client opened its own reader on the instrument's ring and kept its own `Instrument` object and
  book. Two clients in one process reading ES read and applied every ES message twice, into two books, one after the
  other on the strategy thread.
- **The one book** is the `Instrument` of `ContextManager.ServerContext`. Every client context hands that object out
  as its own (`Context.CreateInstrument`: a `ClientContext` takes the server context's, a `ServerContext` builds it), so
  every client of the process, and every strategy on them, holds the same `Instrument` and gets its events once. There
  is no flag: a process has one `Instrument` per instrument. In a GUI nothing feeds an `Instrument`, so sharing changes
  nothing there: a GUI reads the server's shared book.
- **One pass** (`Scenario.ReadSockets`, and `Client.ReadSocket` for a process with one client): each client's execution
  channels (`Client.ReadExecution`), then the feed's phase 1 (`InstrumentFeed.ReadInstrumentData`: every queued message
  into its book), then the feed's phase 2 (`InstrumentFeed.RaiseChanged`: one callback per changed book), then each
  client's `RaisePositionsChanged`. The order within a pass is what it was for one client.
- **What is still per client.** The times of the message an order is stamped as triggered by: the feed sets
  `NicTimestamp` and `ExchangeTimestamp` on each client subscribed to the instrument the message is for. A client's
  orders are therefore stamped by the last message of its own instruments, not of another client's.
- **A client per strategy.** `Scenario.Clients` is every algo client of the process, the scenario's own first; a
  strategy given no client takes `Clients[0]`. `Scenario.NewClient(name)` builds one more algo client on the scenario's server;
  `CoreGroupScenario.NewStrategyClient(strategyName)` names it `<group>_<strategy>_Production` live and
  `<group>_<strategy>_CoreGroup` in simulation. A `Strategy` built with a client (`new Strategy(scenario, client)`) keeps
  its positions, fills, statistics, alert file and workspace apart from the scenario's own client;
  `Strategy.GetFuture`, `GetNextMonth`, `GetSpread` and `GetFutureChain` get the instrument on the strategy's own client (until 2026-12-08
  they were the scenario's, with the client as an argument). The scenario's own client is
  `Clients[0]` (there is no `Scenario.Client` since 2026-12-04; a scenario's Build method adds it with
  `Clients.Add(new AlgoClient(ClientName, ServerName))` and its clock handler calls `ReadSockets()`): it carries the
  alert manager and the server-alive check, and is idle if every strategy has its own.
- **A reject on any client** alerts through the scenario's one alert manager.
- **Cost.** No allocation in a pass. A two-day backtest of both Equity strategies measured the same time a pass with
  the feed as without it (see `patch_log.md` 2026-12-03).
- **Not changed.** The wire, the rings, the shared arrays and the server.

## A scenario composed of scenarios (2026-12-14)

- **The idea.** Each strategy has a scenario of its own, which runs it alone; a core group's scenario is composed of
  those scenarios and runs all their strategies in one process, with no code of its own:
  `TemplateCMECoreGroupScenario() : base(CMECoreGroup.Grains, new TemplateStrategy0Scenario(), new TemplateStrategy1Scenario())`.
- **A scenario is a process; a part is a recipe.** A scenario owns its process: the server, the clients `ReadSockets`
  reads each pass, the calendar feed, the alert manager. A strategy joins the scenario it is handed (`Scenario.NewClient`).
  So a part never builds into itself: `CMECoreGroupScenario.BuildStrategies(CMECoreGroupScenario scenario)` builds the
  part's strategies into the scenario it is given, and `BuildStrategies()` (what `Start` calls) is `BuildStrategies(this)`.
  Alone, a part is given itself; composed, every part is given the composed scenario. A composed scenario's
  `BuildStrategies(scenario)` builds each part's, in the order given, so a composition can itself be a part.
- **Preparing the simulation.** `PrepareSimulation(serverName)` readies the simulated server's folder before the server
  starts (it reads its rate files as its context starts, before any strategy is built); `CMECoreGroupScenario.BuildSimulation`
  calls it first, and a composed scenario's calls each part's. A part that needs a file there (the Nikkei's yen rate)
  overrides it rather than `BuildSimulation`, which a composed scenario never calls on its parts.
- **What a part keeps.** Only its `BuildStrategies(scenario)` and `PrepareSimulation`. Its window, server name, core
  group, data folders and every other override are ignored when composed: the composed scenario's apply. Out of contract,
  not checked: parts of different core groups in one composition (the composed scenario's group names the server and
  clients). Alone, a template part simulates the library's default window.
- **The old shape still compiles.** A `CMECoreGroupScenario` that overrides `BuildStrategies()` builds into itself as
  before, but cannot be a part until it overrides `BuildStrategies(scenario)` and builds on `scenario` instead of `this`.
- **Checked** 2026-12-14 in a scratch backtest of the two template parts plus a marker part, one day from 2026-11-02:
  the composed scenario had both clients and the parts none, both strategies traded (257 and 1,692 lots), and the
  marker's `PrepareSimulation` ran on the composed scenario's server folder.
- **Declined 2026-12-14:** backtest dates from the command line; a scenario's window is set in code.

## Loading a product (2026-12-14)

- **The problem.** A backtest loads a product's instruments from its catalog folder, and a CME root's folder holds every
  calendar spread beside its futures: ZM has 864 files, 816 of them spreads. PRODUCTION_Grains' 13 roots came to about
  5,000 instruments, over the server's 4,096, and the simulator died at startup.
- **The fix.** `Scenario.AddProductSearch(exchange, root, instrumentType)` loads only the instruments of that type; null
  (the default) loads the whole folder, as before. The library's `GetFuture` and `GetFutureChain` load futures only;
  `GetSpread` still loads the whole folder, since a spread needs its legs. Loading a product twice is safe: the simulator
  skips a symbol it already holds.
- **What a strategy loses.** A strategy that picks its contracts with `GetFuture` no longer finds the root's spreads in a
  backtest unless it calls `GetSpread` (or `AddProductSearch` with no type). Live is unchanged: the server holds the whole
  catalog.
- **The default window.** `CMECoreGroupScenario` now ends at 2026-12-12, where the staging books end (Databento, 2026-12-14).

## An instrument is read; a position is asked for (2026-12-03)

- **Two requests.** `AllocateInstrument` (admin channel, as before) asks the server for an instrument: its id, its ring
  and its market data. `AllocatePosition` (new, `AllocateType.Position = 102`) asks for the
  client's position in an instrument it already reads: its position row from its file, its risk-limit and working-risk
  rows, and the server reading the client's orders on the instrument's CoreGroup channel.
- **Before.** `AllocateInstrument` did both, so a strategy that only read an instrument (a lead, a signal, a forecast
  input) still had a position row, a risk-limit row and a line in the Positions and Risk Limits widgets for it.
  Example: the SecondOutright strategy reads 8 instruments and trades 2; it had 8 of each.
- **In the client.** `Client.GetInstrument(instrumentHeaderId)` is the instrument: it sends `AllocateInstrument` and
  subscribes on the process's feed. `Client.GetPosition(instrumentId)` is the position: the first time it sends
  `AllocatePosition`, hands the position to its risk layer (`RiskLayer.OnPosition`: the working-risk row is seeded from
  the position, and an algo client's risk layer subscribes to the instrument's status,
  `Instrument.TradingStatusUpdateEvent`, so the fills count starts again at the close) and starts reading the
  CoreGroup's execution channel. A GUI's manual client holds no position of its own: it asks for its principal's
  (`ManualClient.EnsurePositionAllocated`), once per position, so that its orders and controls are read there.
- **The working-risk row has two writers, never at once.** The server writes a strategy's row once, when it allocates
  the position and before it replies. The client writes
  it after the reply, which is what clears a restarted strategy's leftover working quantities while the server stays
  up, and from then on only the client's risk layer writes it. The server's own checks use `ServerWorkingRisks`. A spread's legs are asked for first, by both the client and the server.
  Strategy code is unchanged: `Strategy.GetFuture` is the instrument and `Strategy.GetPosition` the position.
- **Both block on the admin echo.** They are startup (or roll) calls. In a backtest the clock thread answers admin
  requests once the clock runs, so neither can be called from a market-data callback there; this was already true
  of `GetInstrument`.
- **Two questions per context.** `Context.InstrumentIds` is the instruments it reads (`ClientIdsByInstrumentId`, a set of
  clients per instrument; every one in use on the server); `Context.PositionInstrumentIds` those it holds a position in.
  Both are views over the shared rows, walked in id order or asked about one id (`HasInstrument`, `HasPosition`). Until
  2026-12-25 they were two `Bitset64` per client, and a position's id was its instrument's (see "Two pools of positions").
- **The server's own position belongs to the position too (2026-12-04).** The server keeps one position per instrument of
  its own: the firm's risk limit and the server's position (both from its files) and its working risk. It is made
  when the first strategy or server workspace takes a position in the instrument (`ServerContext.AllocateServerPosition`);
  `ServerContext.AllocateInstrument(instrumentHeaderId)` is only the id, the book, the header and the product group.
- **Who reads which set.** Positions: the Positions and Risk Limits widgets, the position transfer and
  `Context.EnumeratePositions`. Instruments: a
  workspace's ladder list (so a ladder still lists everything the strategy subscribed), the workspace's market-data
  clock, and a GUI client following its strategy.
- **An order on an instrument with no position** is refused with `OrderRejectedReason.PositionNotAllocated = 7` (new).
  It is the order check's only allocation test: because a position implies its instrument, testing the instrument as
  well would be redundant. `InstrumentNotAllocated = 6` is no longer set; the value stays in the enum so an older
  record's reason 6 still has its name.
- **A client's own sets.** `Client._instrumentIds` is the instruments `GetInstrument` has set up in this process (an
  algo client is subscribed to each on the feed; having the id means being subscribed) and `Client._positionInstrumentIds`
  those `GetPosition` has set up a position in. Both are an `IdSet` (Tools): three levels of 64-bit words, walked in id order.
- **A GUI's manual client** reads every instrument its principal reads and asks for a position wherever the principal
  holds one. It has the two calls apart: `OnAllocateInstrument` (the instrument and its data, which is how a workspace
  lights up a book) and `OnAllocatePosition` (the instrument, then the position, which orders and controls on it need).
  A remote desk sends the same two messages to the Local Mirror, each with the header id alone.
- **In the GUI.** The Instrument Headers widget has both actions on a row, "Allocate Instrument" and "Allocate
  Position", and an "Allocated" column that says what the workspace's principal holds: nothing, "Instrument" (data
  only) or "Position". "Allocate Position" is for a server workspace only: a strategy's position is the strategy's to make.
  "Open Ladder" needs the instrument; "Create Order" needs the position. The Positions and Risk
  Limits widgets list positions; a ladder's picker lists instruments; the transfer dialog lists only instruments and
  books that hold a position. The manual client itself makes sure of the position before it sends an order or a control.
- **The fills-count reset** moved with the position: the client subscribes when it gets the position, and the feed knows
  nothing about risk.
- **A position the server holds is always loaded (2026-12-04).** A position is otherwise loaded only when a client asks
  for it, so a position whose strategy is not running would be on disk and nowhere else. `Server.LoadPositions()`, called
  at startup once the instrument headers are published and before `Connect()`, reads the last line of every file in the
  server's own `Positions` folder. For each one that is not flat it finds the instrument by the file's symbol
  (`ServerContext.GetInstrumentHeaderIdBySymbol`), allocates the instrument (its id, ring and market data) and makes the
  server's position, so a server workspace shows it, counts it and can trade it out.
  A flat or empty file loads nothing. A file whose symbol is not listed cannot be loaded: every other file is loaded
  first, then the call throws naming each such symbol (an expired contract whose file was never flattened, or an
  instrument the feed did not publish), and the server does not start (the user's, 2026-12-28; until then CmeServer printed it and went on). Example: the firm ends the week long 10 in a contract and the strategy that
  holds them is not started the next week; the server's file says 10, so the server workspace shows 10 from startup.
  In a backtest the server deletes its position files at startup, so there is nothing to load and the simulator does
  not call it; the live server's startup does.
- **A stopped strategy's own position is loaded too (2026-12-04).** A strategy's position files sit in the strategy's
  folder, which every server shares, so a file alone does not say whose it is. Logging therefore writes the server's
  name into every line of a client's position files, as `"ServerName"` after `"Symbol"` and `"Strategy"` at the front of the
  line (`AuditWriter`, built once per client, so a line still allocates nothing). `Server.LoadPositions()` then goes through
  every strategy folder (not strategy 0's old one, and not a GUI's, which books to its principal) and takes each
  position file whose last line is not flat and names this server. The strategy's name is given a client id with no
  process behind it (`Server.AllocateDetachedClient`, a Detached client as `LoadClients` makes), and its instrument and
  position are allocated as for any client, the instrument with its admin reply although no process reads it (Logging's
  tap names the client's fill and position files from that reply); live, the row comes up Paused. When the strategy starts again it gets the
  same id by name and carries on from the loaded row. Example: three stopped strategies hold RTY; the one whose last
  line names this server is loaded with its 10 lots, the one another server wrote and the one whose line names no
  server are left alone.
- **What that leaves.** A line written before 2026-12-25 names its server inside `OrderHeader`, where it is no longer read, so
  such a position is loaded only after its strategy has run once more, unless its last line is written again in the new form
  (the cutover does that, before the new server's first start). Each stopped strategy that is loaded holds one of the 64
  client ids and its socket until
  the server stops. If one strategy name is ever used on two servers they still share one position file, and the
  last server to write it owns it.
- **Accepted residual.** A ladder on an instrument the strategy only reads shows a flat position (it has none).
- **Not run:** the GUI widgets (they compile; the manual client's two sets were checked headless), a live server, and
  the Linux AOT build.

## Removing our own orders from the book: only states the book already shows (2026-10-21)

`Position.TryGetQuote` is the strategy's quote with its own resting orders taken out of the instrument's own book. The
book (market data) and each order's state (execution reports) arrive on separate channels, so at any moment one can be
ahead of the other: the book can already show an amend while the state still holds the old price (the simulator did this
from fdae2ab on, see `Simulator/spec.txt`), or the ack can arrive before the book shows it (usual at CME: iLink beats
MDP). Subtracting a state the book does not show leaves our own order in the quote, the strategy re-prices off it, and
the re-price opens the same gap again (EMD_TESTING, 2026-03-19: 604,330 re-prices in 16 hours instead of about 23,000).

- **The rule.** CME stamps both streams with the matching engine's time for the same event (iLink and MDP TransactTime),
  so the book shows an order's state exactly when the state's `OrderHeader.ExchangeTimestamp` is at or before the book's
  `MarketByPrice64.ExchangeTimestamp`. A state is used only when, in addition, the exchange has answered the order's latest
  target (`OrderTarget.IsConfirmedBy`, the decision `ActiveTargets` also uses); while a create, amend or cancel is in
  flight the book may or may not show it.
- **The hold.** When any active order fails the rule, `TryGetQuote` returns the last quote it computed from a book that
  passed, and still returns true: false would hand the strategy no quote, and a strategy that then sends an empty target
  list cancels every order. The hold ends at the first book update at or after the ack: microseconds live, and in
  simulation the republish that carries the ack's book change. The held quote is dropped at every close (not Open).
- **IOCs** never rest, so they are never subtracted (they used to be, taking other participants' size away).
- **No copy.** The book is read in place; `SideByPrice64.TryGetBestLevelExcluding` walks each side from the best and
  stops at the first level with size left once ours is taken out. Measured (BenchmarkDotNet, JIT, dev PC, 20-level book,
  our first order covering the whole best level): 0 orders 11.1 → 4.6 ns, 2 per side 24.8 → 13.9 ns, 4 per side
  38.6 → 19.6 ns; no allocation either way. Not measured: the extra read of each order's target row (one cache line).
- **Accepted residual: an order that has just left.** A Done (cancel or final fill) clears the order from
  `_isOrderActive` at once, so until the next book update the book still shows it and nothing subtracts it. Live this is
  the time iLink leads MDP; in simulation the Done and its republish arrive together. The user will close this separately.
- **Live dependency:** the C++ server must set `OrderState.OrderHeader.ExchangeTimestamp` from the iLink TransactTime and
  the book's `ExchangeTimestamp` from the MDP TransactTime (cpp_alignment_report_2026-10-12.md C23).

## Session state is the exchange's TradingStatus

Whether an instrument is trading is what the exchange says, not what a timetable predicts. The
instrument header's `TradingStatus` byte is the only session state. What may be sent in it is one
rule, `RiskLayer.MaySend(tradingStatus, venue, orderTargetAction)`, used by `Algo.Send` (both modes),
`RiskLayer.ValidateInstrument` (a create, client and server) and the simulated exchange (every
target), so the three cannot disagree (2026-10-21; the venue since 2026-12-12). For CME:

| Status | Create | Replace, Reduce | Cancel |
|---|---|---|---|
| Open, PreOpen, PreCross, Cross, NewPriceIndication | yes | yes | yes |
| AuctionNoCancel | yes | no | no |
| Halted | no | no | yes |
| every other status, Unknown included | no | no | no |

### Trading status (2026-12-12)

The user's design, replacing our six coarse states and Databento's action beside them:
- **One full list of states.** `TradingStatus` holds every state CME, the stock exchanges and options venues send, as they send
  it: Unknown 0, Open 1, Closed 2, PreOpen 3, Halted 4, AuctionNoCancel 5, Quoting 6, Paused 7, Suspended 8, PreCross 9,
  Cross 10, Rotation 11, NewPriceIndication 12, PreClose 13, PostClose 14, NotAvailableForTrading 15. 0-5 kept their numbers,
  so every file written before reads as before; 3 was `Auction`, renamed `PreOpen`, so a JSON record that wrote "Auction"
  by name no longer reads back. Before, CME's PreOpen, NewPriceIndication, PreCross and Cross were all `Auction` (3), and its
  Close, PostClose and NotAvailableForTrading all `Closed` (2); now each is its own state.
- **What a state allows is a rule in code, per venue.** `TradingRules` holds, for one venue, a 64-bit mask per question (send,
  modify, cancel): bit n on means state n allows it. `TradingRules.s_tradingRulesByVenue` has a row per byte a `Venue` can
  hold, so every venue indexes in range. CME's row (`Own`) is the table above, exactly the rule before. Every stock exchange's
  row is empty, so it allows nothing until its rules are checked: the same state can mean different things on different
  exchanges (a stock exchange may take orders for a reopening auction during a halt). The venue is the order's
  (`OrderTarget.Venue`).
- **Why not in the record** (the user's first sketch put the answers in each status record): a rule found wrong would be frozen
  into two years of files until they were rebuilt, and the backtest converter and the live C++ feed handler would each write
  CME's rules, so a backtest and live could drift apart. In code, one fix replays every recorded day with it.
- **Questions that do not depend on the venue** are masks on the state itself (`TradingStatuses`): `IsAuction` (orders rest and
  nothing matches until an uncross: PreOpen, AuctionNoCancel, Quoting, PreCross, Cross, Rotation, NewPriceIndication) for the
  ladder's colour, and `IsClosed` (Closed, PostClose, NotAvailableForTrading) for the session's end. "Open" is the one state
  `Open`, continuous trading on every venue, so its readers keep `== TradingStatus.Open`.
- **The record holds only what the exchange said:** `TradingStatusUpdate` is the state @32 and the reason @38. Databento's
  `is_trading` and `is_quoting` flags and the separate action field are deleted (the user, 2026-12-12): the full state says the
  same. @33-@37 are reserved. No file was ever written with the flags and action (the Databento session, 2026-12-12: the only
  status files are the old `.TradingStatus` ones, bytes 33-63 zero), so nothing is rebuilt for them. The Databento converter
  writes every `.GenericTick` file fresh from raw with the full states once its rewrite is approved.
- **Short-sale status** is `ShortSaleStatus` (Unknown 0, Allowed 1, AboveBestBidOnly 2), on `ShortSaleStatusUpdate` @32 and
  `StockHeader` @168, replacing `IsShortSaleAllowed`. "Fully restricted" (no borrow) comes from a broker's locate, not an exchange
  feed, so it is not a state here.
- **Hot path.** `MaySend` is one array load and one shift and test where it was a switch; `IsClosed` and `IsAuction` one shift and
  test. Nothing allocates. Not benchmarked.
- **A state byte above 63 is out of contract** (2026-12-15, asked by the C++ port). Every producer maps a state it does not
  know to `Unknown` (0), so none is ever written. C#'s 64-bit shift keeps the count's low six bits, so such a byte would read
  as state `n & 63`. The C++ masks with `& 63` to match, since shifting by 64 or more is undefined in C++. No check is added.

An instrument whose first status has not arrived yet (Unknown) cannot trade; a live server must
publish status from the snapshot at startup. A refusal is `NotInSession` (or `NotInSessionInFlight`,
below). The quotes are stricter: `Instrument.TryGetQuote` and the position's quote return nothing
unless the status is `Open`, so a quoting algo sends no creates in an auction, and an empty target
list there cancels its orders, which CME accepts in a pre-open or velocity-logic pause (2026-03-23,
EMD: before, every cancel in the 10 s auction was refused, the algo paused 1.156 s in, and each
later cancel of the paused algo was refused and alerted again). The risk layer checks only creates;
amends and cancels reach the exchange's rule. Residual: the simulator fills a marketable order sent
in an auction at once, where CME would hold it for the reopening.

### An order in flight at a status change (2026-10-21)

An algo sends only while it sees `Open`, but it learns of a close through the feed, late, so an order sent
microseconds before a close meets the close at the client's risk check, the server's, or the exchange. It
used to come back `NotInSession` and pause the algo. Now:

- **The time of the change is in the header.** `InstrumentHeader.TradingStatusTimestamp` (@76 since 2026-12-08) is the
  exchange time of the update that last changed `TradingStatus`. Only `Server.OnTradingStatusUpdate` writes
  it, on a change only (a repeated status keeps the time of the change), before the status byte, which it
  stores with `Volatile.Write`, so a reader that sees the new status sees its time.
- **The refusal says whether it was in flight.** `RiskLayer.GetNotInSessionReason` returns
  `NotInSessionInFlight` (47) while `Clock.Now` is within `RiskLayer.NotInSessionInFlightWindow` (1 s) of
  that time, else `NotInSession`. `ValidateInstrument` sets it for our own checks, and
  `Server.OnOrderRejected` rewrites an exchange refusal's `NotInSession` bit the same way, and a done
  order's `OrderNotFound` bit to `StateIsDone`, each on its own (`Bitset64.Replace`), so a refusal made
  only of races is discarded. `NotInSessionInFlight` is discarded: no pause, no alert, and the risk the
  client reserved is still released. Until 2026-10-21 both rewrites needed the refusal to be exactly that
  one reason, so a replace that reached the simulated exchange just after a close (which cancels every
  order) came back `OrderNotFound|NotInSession` and paused the algo (EMD, 2026-06-15 21:00:00.000150;
  reproduced in scratch on 2026-03-19, now `StateIsDone|NotInSessionInFlight`, discarded).
- **Outside the window** a session refusal still pauses: a strict `Target` while closed, or an exchange
  that refuses while our feed still says `Open` (the server then has no recent change) fail loudly.
- **Residuals.** The window runs from any change, so a strict order within 1 s of a close-to-pre-open
  change is discarded too. An exchange refusal that reaches the server before the status update does
  (live: within the few µs iLink leads MDP) still pauses.
- **Verified** (scratch EMD_TESTING, 2026-03-19, close at 21:00:00.000000): a create sent at
  20:59:59.999990 was refused by the simulated exchange at 21:00:00.000290 as `NotInSessionInFlight` and
  the algo stayed live (before: `NotInSession`, paused); a strict create at 21:00:05 was refused by the
  client as `NotInSession` and paused.
- **Layout.** `InstrumentHeader` grew from 64 to 128 bytes and the row from 128 to 256
  (`InstrumentHeader128` renamed `InstrumentHeader256`), so the field has room and `LeggedHeader` (now
  192 bytes) still fits. Its overlay members (`AsInstrumentHeader`, `AsFuture`, `AsForex`, `AsLegged`,
  `Symbology`) are `readonly`: rows are read through `ref readonly`, where a non-readonly call copies the
  row and the returned ref pointed into the dead copy (`Instrument.Header` read garbage once the copy's
  stack was reused; found by this change's test, latent before). The row was rebuilt on 2026-12-14 (see
  "Instrument rows"); the rule that every row member is `readonly` stands.

The status reaches every process the same way live and in simulation: `Server.OnTradingStatusUpdate`
writes the header byte and broadcasts a `TradingStatusUpdate` on the instrument ring, and the client
raises `Instrument.TradingStatusUpdateEvent` on a change. The server ends message efficiency's day on a `Closed`,
converted to local time with `Session.CME` (below).

**The server owns message efficiency (2026-10-13).** Each product group (CME's message-efficiency group, which MDP3
calls `SecurityGroup`) has one row in `<server>/MessageEfficiency` shared memory. Strategies only count into it; the
server does everything else:
- **Naming the group.** CME's security definition carries it (tag 1151), and it is not always the root: MNQ counts
  under NQ, M2K under RY, MBT under BF, MES under MS. It reaches `InstrumentDetails.ProductGroupRoot` (Databento's instrument
  definitions carry it), and whoever builds the instrument header copies it into `InstrumentDefinition.ProductGroupRoot` (a
  `String8` since 2026-12-14, as is `MessageEfficiency.ProductGroupRoot`, @52, which moved every field after it 4 bytes and
  made the row 96 bytes): the C++ server live, `ServerSimulator` in simulation. A header without one cannot be allocated
  (`ServerContext.AllocateProductGroupId` throws), so details files written before the field existed must be regenerated.
  The group's file is named after the group, so a group whose code is not its old root (RY, NK, BF, EZ) starts a new file.
- **Assigning the row.** `ServerContext.AllocateInstrument` gives each instrument its group's row in
  `InstrumentState.ProductGroupId` (-1 until allocated; a byte, as there is at most one row per instrument id). The
  group's first instrument claims the next empty row and loads the last line of
  `<server>/MessageEfficiency/<group>.messageefficiency` into it. A client reads its instrument's row from the header, so
  only one thread ever claims rows (before, each client scanned and claimed, and two clients could claim the same row).
- **Ending the day.** On a `Closed` status, `Server.OnTradingStatusUpdate` resets the group's row
  (`MessageEfficiency.Reset`). Only when the reset changes the row (the group's first instrument to close) does the server
  post the day that ended on its audit channel, and Logging appends it to the group's file. The CoreGroup thread does no
  I/O. The row itself is the record: it starts with `Header<OrderType>` (`OrderType.MessageEfficiency = 18`).
- **Which day the row moves to (2026-11-23, the user's change, made in the C++ server first).** A row's day ends at
  `TradeDate + TradeTime` (16:00 CME local). When `Reset` finds that moment passed it starts a new day, and the new
  `TradeDate` is **today's if it is still before today's `TradeTime`, otherwise tomorrow's**:
  `TradeDate = dateTime.Date; if (dateTime >= TradeDate.Add(TradeTime)) TradeDate = TradeDate.AddDays(1);`. It used to be
  always tomorrow's (`dateTime.Date.AddDays(1)`), which is right at a close and wrong at a restart before one. Worked
  example, the day production lost: the file's last line is Thursday's closed day (`TradeDate` 2026-11-19). The server
  restarts on Friday at 08:30; allocation loads that line and resets it, since Thursday 16:00 has passed. The old rule
  moved the day's end to Saturday 16:00, so Friday's 16:00 close found nothing ended, posted nothing, and the counters
  ran on. The new rule sets the day to Friday, 08:30 is before Friday 16:00, so it stays Friday and Friday's close
  resets and posts as usual. A restart after the close (Friday 17:30) still moves to Saturday. A restart while the row is
  already today's changes nothing: the outer test is false and the counts are kept. Known and accepted: a weekend
  restart before 16:00 labels the next row with that weekend date, and a server that runs through a weekend labels
  Monday's row Saturday; the counts and the posting are right in both cases, only the `TradeDate` label is off.
  C# `MessageEfficiency.Reset` (`Execution/RateLimit.cs`) has the same three lines since 2026-11-24. Checked against it
  in a scratch harness: the close itself, one second before it, a restart before the close and that day's close after
  it, a restart after the close, a restart with the row already today's, a simulation load, and the two weekend cases.
- **Shutdown.** `Server.Dispose` posts every group's row on the audit link's admin channel just before it releases that
  link (after the server socket, whose admin thread is that channel's other writer), and the process exits. Logging reads
  a closed link to its end, so the rows reach the files (see "Logging reads a link to its end" under "Socket close
  protocol"). Until 2026-11-24 they did not: the rows were the last thing written, Logging stopped reading the link the
  moment the process was gone, and every restart of the server lost the day's counts so far. (Live, this is the C++
  `CmeServer::Stop`; in C# only the simulator builds a `Server`, in Simulation, and nothing disposes it.)

`MessageEfficiency` has a parameterless constructor so its field initialisers, the header among them, run on every
construction, JSON loads included: a line written before the header existed still loads as type 18.

**Two CME limits on one row (2026-10-20).** The row judges a product group's day against both of CME's messaging
limits (CME's "Messaging Efficiency Program" document, sections 6 and 15):
- **MEP tiers, `Tier1`-`Tier3`** (per Globex firm): the tier the day's `RawMessages` falls in (>50k, >100k, >150k; at or
  below 50k none) holds `Efficiency` (`WeightedMessages` per lot: amend 1, cancel 3, ×0.1 outside 07:00-16:00 CT and for
  anything but a lead-month outright) below its benchmark. Values per group from CME's quarterly benchmark list.
- **EMT, `TierEMT`** (CME's iLink session Excessive Messaging Threshold): once `RawMessages` passes 1,000,000,
  `EMTEfficiency` (`EMTWeightedMessages` per lot: the same weights with no overnight discount) must stay at or below 500.
  It applies to every group, at all hours, with no waivers; a breach costs $10,000 and closes the iLink port, so every
  product on that CoreGroup stops. CME counts it per (iLink session, product group); on this platform a product group's
  orders always go through the same session, so one row per group is that count. Not checked at run time.
- A message is within when it is within the EMT and the MEP tier (`MessageEfficiency.CanSend`); a cancel always is. A tier
  of 0 is one the group does not have (`MessageEfficiencyTier.IsApplied`): a group outside CME's MEP list has `TierEMT`
  only. In realtime a group with no file loads `GetMinLimits`: the EMT and no MEP tiers (before, all zeros, which showed
  red). The widget colours `Efficiency` against the MEP tiers and `EMTEfficiency` against the EMT by a warning ratio
  (`MessageEfficiencyTier.GetWarningRatio`, 1 = breached; bands at 0.75, 0.9, 1): once a tier applies, the score's share of
  its benchmark; before that, if the score is already at or over the benchmark, the raw messages' share of the threshold,
  so a day heading into a tier it would breach turns yellow at 75% of the threshold and orange at 90%. The MEP cell takes
  the highest of Tier1-3 (`GetMEPWarningRatio`), which also warns ahead of the next, stricter tier. Display only.
- `S:\CME\MessageEfficiency` holds one file per group: the 75 groups of CME's Q3 2026 list with their tiers and every
  other group in the instrument details with `TierEMT` only (1,000,000 / 500). "J1-JT" in CME's list is written out as
  J1-J6, J9, JT.
- Not counted, accepted for now: eliminated FAKs (CME counts each as a raw message weighted 3), spread volume (CME triples
  it), and the firm-level EMT (10 million / 500; SOFR futures 5 million / 50). The counts are the clients' (see above), so a
  message the server refuses is counted and the server's own cancels are not.

**The lead month carries the full weight (2026-11-11).** CME scores a message from three tables, not one (its document,
section 3): amend 1 and cancel 3 for a lead-month outright in regular hours, and a tenth of that for a back month and for
every spread, at every hour. Before, only the hour was read, so a back-month or spread day scored ten times what CME scores
it, and a strategy quoting one met our tier at a tenth of its real allowance. `CMEGetWeightedMessage.GetWeightedMessage`
now takes `isFrontMonthOutright` and applies the ×0.1 when it is false, as it already did outside regular hours;
`MessageEfficiency.CanSend` and `Send` pass it through. The fact belongs to the header, not the caller:
`InstrumentHeader.IsFrontMonthOutright()` is true only for an `InstrumentType.Future` whose `FutureHeader.IsFrontMonth`
is set, so a spread answers false by construction and no site decides it twice; `Instrument.IsFrontMonthOutright` is the
one-liner over it, and `Client.OnOrderTarget` reads the instrument once for both the group row and the flag. The EMT is
unweighted at both ends (sections 15 and 16 score amend 1 and cancel 3 at every hour and in every month), so
`EMTWeightedMessages` is unchanged. Hot path: no allocation, one byte load and one branch per send. Residual: nothing
writes `FutureHeader.IsFrontMonth` yet, so until the feed sets it every instrument answers false and every group scores at
a tenth, which is the permissive direction.

Only Realtime writes the files. Clients never write them: before, every process that allocated the group (each
strategy, each Workspace, each Local Mirror stand-in) appended its view of the same shared row at every close and at
exit. Both of the server's copies are plain reads, not seqlocked (a strategy that died mid-write must not hang the close),
so a strategy writing at that instant can leave a torn line, which the next load takes as it is. Accepted: the counts are
off by at most the message being written.

The simulator has no exchange feed for status, so it keeps timetables at the exchange:
`ServerSimulator.SessionManagerByExchange` holds one `SessionManager` per exchange (XCME, XCBT, ...),
created from the first allocated instrument's `Sessions[0]`. Each allocated `InstrumentSimulator`
subscribes to its exchange's manager and, on every open or close, sets its own `TradingStatus` at
once (a close cancels every order and clears the queues first) and sends a `TradingStatusUpdate`
through the exchange-to-NIC latency queue, so the server hears it when a real one would arrive.

**A crossed book in session is an auction (2026-10-13).** The timetable alone said Open through
CME's pre-open, so on 2025-11-28 (the Globex outage) the replayed 6E/6A/6C books, crossed by up to
50 ticks from 13:02 to the 13:30 reopen, reached algos as a valid Open quote, and `Algo.Target`
threw "self-crossing targets" for every quote Make built from them (61% of 8,309 alerts in that
run). Live CME reports that window as PreOpen, mapped to `Auction`. Now `InstrumentSimulator` keeps the
timetable's verdict (`_sessionTradingStatus`, via `OnSessionChanged`) and publishes `Auction` while
that verdict is Open and its book is crossed (`UpdateTradingStatus`, also run on every market-data
update just before the book is published: status and book share the instrument's queue, so a
client hears Auction before it sees the crossed book). It publishes only on a change; Auction cancels
nothing (only Closed does), and the simulator's matching already skips a crossed book. As live,
anything not Open is refused (`RiskLayer`, the simulated exchange), cancels included; CME itself
accepts cancels in pre-open. Accepted gap: a halt with an uncrossed book (that day 02:49 to 13:02)
still reads Open, since the data carries no status.

## Socket close protocol (server side)

A client's close is two different jobs on two different kinds of thread:

- **Detection — any reader thread.** `ServerSocket.TryRead`/`GetReadStatus` see the client's close
  message and *request* the close: one atomic `Open → Closing` transition. Wait-free, no callbacks,
  nothing else on the hot path.
- **Transition — the listen thread only.** `PollPids` sees `Closing` and performs `CloseClient` →
  `Detached` (persist) or `Closed`. `CloseClient` therefore has exactly one calling thread: the
  historical double close (two threads interleaving check-then-store, `ClientClosed` firing twice —
  and on an execution thread, where the cancel-all callback has no business) is gone by
  construction.

The request is a CAS against the **snapshot the close was read under** (`Tools/AtomicEnum`:
{state, epoch} packed in one 64-bit word, the epoch advancing on every transition). That kills the
two races the naive `if (Status == Open) Status = Closing` has:

1. **Re-arm:** a reader preempted between check and store wakes after the close completed and
   re-marks `Closing` — `CloseClient`/`ClientClosed` fire a second time. The epoch check fails the
   stale store instead, so `ClientClosed` stays exactly-once without requiring the app callback to
   be idempotent.
2. **ABA across reconnect:** a reader that slept through close *and* reconnect sees `Open` again —
   the new session's `Open` is the same bit pattern as the dead one's — and a plain enum CAS would
   tear down the healthy new session on the dead session's evidence. The epoch never repeats, so
   the CAS fails.

A fresh `Load()` at the transition site would adopt the new epoch and defeat the whole check — the
CAS must use the snapshot taken when the evidence was observed.

### A reader never latches closed

A close message ends the **writer's session, not the ring**. `ReadOnlySocket.TryRead` returns `Closed` for the close
message itself, that one read only, and its next read continues right after it; the reader keeps no "closed" state at all
(no flag, no `Close()`, no `IsClosed`). Only a writer closes: `WriteOnlySocket.Close` writes the close message and from then
on emits only close messages, until a reconnect's `Recover` clears it.

What a `Closed` read means is decided by **whoever owns the session**, not by the reader:

- **`ServerSocket`** (the trading server, the Mirror's remote): `Closed` requests `Open → Closing`,
  and every later read and peek is gated on the client being `Open`, so the session ends there until the client
  reconnects; the reconnect's `Recover` skips anything left unread.
- **Logging's own sockets** (the server's `.audit` and `.server` links, every strategy's series, alert and markout
  links): a close message requests the close in the same way, but the read is not gated, because Logging records
  everything its writer wrote (see "Logging reads a link to its end" below).
- **Logging's audit tap** (`SocketListener`, which reads a trading server client's channels with no `ServerSocket` in
  front, for the whole life of the socket): the close message is a point in the record; the tap keeps reading, and a
  reconnect under the same name writes its next session right after it, so that session is audited too. Every channel
  closes in the client-to-server direction only, so a pass never reports `Closed` overall and the tap is never dropped,
  which is right: under `Persistance` the socket, and the server's writes into it while the client is away (fills, the
  cancels on close, their Done), outlive each client process.

Why not keep the latch (as it was): it made a close permanent for the ring, which no reader needed (the `ServerSocket` gate
already ends the session) and one reader could not have: Logging's tap went deaf to the client-to-server direction at the
first close, so after any reconnect under the same name (a Workspace reopened, an algo restarted, every Mirror link drop
over 10 s) the audit kept the server's answers but lost every order, amend and cancel the operator sent. Rebuilding the
tap per session instead would lose the server's writes while the client is away, and either skip or duplicate the new
session's first records at the rebuild.

Consequences kept deliberately:

- **Write gate:** `Open || Detached || (Persistance && Closing)`. Without the third term, the ≤1ms
  `Closing` window silently drops server→client writes — a fill landing there would vanish from the
  very ring persistence exists to preserve. Non-persist keeps dropping there, matching the old
  semantics.
- **`PollLetterBox` answers `Closing` and `Closed` with `ConnectRefusal.Closing`**, and `ClientSocket.Connect` asks again
  every 100 ms: opening there would swallow the close in flight.
- **Recover-on-reconnect skips the dead client's unread backlog** (`Socket.Recover` parks readers
  at the writer's head). Consistent with the persist design — the client is gone and its orders get
  cancelled — but it is a choice, not a neutral fact.
- **A pid of 0 or below is dead.** `PollPids` closes an `Open` client whose process
  `ProcessId.IsAlive` reports dead, and closing is what cancels its orders. On Linux `IsAlive` is
  `kill(pid, 0)`, and `kill(0, 0)` (own process group) and `kill(-1, 0)` (every signalable
  process) both succeed, so without a guard a client whose header never got its `ClientProcessId`
  would read as alive forever and its orders would never be cancelled; on Windows `OpenProcess(0)`
  fails, so the two platforms disagreed. `IsAlive` returns false for `pid <= 0` on every platform:
  the safe direction, because closing cancels. The C++ `IsProcessAlive` keeps the same guard.

### A dead writer's rings are ended for it (2026-11-24)

A writer marks a record as being written, copies it, then marks it done. A process killed between the two leaves the
mark for ever, and `Protocol.TryReadFromRing` waits on a marked record. So `ServerSocket.CloseClient`, when the client's
process is dead, first writes a close message at the end of each of that client's rings (`Socket.CloseForDeadPeer`,
`ReadOnlySocket.CloseForDeadWriter`): it finds the ring's end as a restarting writer does (`SkipRing`, which stops at a
record left half-written) and writes there, so a half-written record becomes a complete close message. The link is then
closed exactly as before, at once: nothing waits on a reader. A process that closed its own rings and then exited gets a
second close message after its own, which no reader treats as data and a reconnect skips. A process that is still alive
(a link closed by its owner, not by its death) is never written to: a ring has one writer.

Worked example: the ring holds records 1-9 and record 10 marked as being written. The walk passes 1-9 and stops at 10;
the close message is written over 10. A reader that was waiting on 10 reads a close message.

Measured in a scratch copy (2026-11-24) with a writer that starts a record on two channels and is then killed. Old code,
when Logging had already reached the record: Logging died of an access violation a second later (its worker was waiting
on the record when the ring was unmapped). Now: every record the writer finished is saved and no thread is left
spinning. Precondition: no new process attaches to the ring between the old one's death and this write, which happens
on the listen thread's next pass (about a millisecond); a restart takes tens of milliseconds. The trading server's
CoreGroup thread and Logging's taps are protected by the same code in the trading server's socket: in production that is
the C++ server's port of it (cpp report P50).

### Logging reads a link to its end (2026-11-24)

Logging's reader of its own links (`LoggingSocketReader`) reads with `ServerSocket.TryReadToEnd`, which is `TryRead`
without the status gate: a close message read while the link is `Open` still requests the close, but a link that is no
longer `Open` is still read. Why: a writer's last records are written just before it goes (the server posts its
message-efficiency rows as its last act), the listen thread marks the link closed within a millisecond of the process
dying, and Logging looks for news only every 100 ms, so with the gate those records were almost always lost.

Three things make that safe:
- **The read is triggered at the close.** The poller's peek stays gated, so it never looks at a closed link's ring.
  `LoggingServer.OnDirectClosed` (the socket's `ClientClosed`, on the listen thread) drains the reader once, there and
  then.
- **The reader is ended before the ring is unmapped.** Every read holds the writer's lock (`DrainReader`);
  `LoggingSocketReader.Dispose` sets its flag under that lock, and `OnDirectUnsubscribed` calls it on the listen thread
  before that thread unmaps the ring. So no read is in the ring when it goes and none starts afterwards.
- **A worker never ends the reader.** `LoggingSocketReader.TryRead` reports `New` or `Empty`, never `Closed`; the listen
  thread drops the reader when it drops the link.

The trading server's reads are unchanged: `TryRead` is still gated, so nothing a dead strategy left unread is processed.

### Logging forgets symbols at every server restart (2026-12-21)

**WARNING: Logging's symbol tables must never outlive one run of the trading server. If they ever do, Logging names
records with the wrong symbols, writes fills, positions and risk limits into the wrong symbol's files, and the server
reads those files back at its next start: wrong positions and wrong risk limits in production.**

Every audit tap (`AuditWriter`) keeps two tables of its own: from instrument id to symbol (`_symbols`, from the
`AllocateInstrument` records that pass through it, never overwritten) and, since 2026-12-25, from position to symbol and
strategy (`_positionNames`, from the `AllocatePosition` replies), which names nearly every line. An id means one symbol
only for one run of the trading server: a restart hands ids out again, in a new order. The tables are right only because
they are thrown away at every restart:

- Logging's own socket has no `Persistance`, so when the trading server's process dies its links close within a
  millisecond and are torn down a second later (`OnDirectUnsubscribed`); the `.server` link takes every client tap with
  it (`UnsubscribeChildren`), and each tap's table goes with its writer.
- The new server is refused (`ConnectRefusal.Closing`) until that teardown is done, so it always connects to fresh taps,
  and every instrument it allocates or restores (`LoadInstruments`) is announced again.

Checked on the CME box (2026-12-21): Logging ran from 2026-12-16 07:36 through the production stop of 2026-12-18 16:01
(87 server links and 13 client taps torn down) and the start of 2026-12-20 17:40 (87 and 8 built fresh); the audits after
the restart hold no `UnknownSymbol`. So production can restart over a weekend under a Logging process that keeps running.

Never do any of these without first making the tables follow the restart (cleared, or keyed by something stable such as
the exchange instrument id):
- set `Persistance` on Logging's `ServerSocket`;
- keep a tap, or its `AuditWriter`, across a `.server` link's teardown (`OnChildSubscribed` reuses a tap that is not
  being disposed);
- move the symbol table out of `AuditWriter` into anything longer-lived (the `LoggingServer`, a static, a file);
- let `AllocateInstrument` overwrite an entry instead, as a "fix": a record read before the new allocation would still be
  named from the old run.

### Saved series (2026-12-28)

Every saved series (`Series<T>`: a profit, a position, a markout, a factor) is a link of its own to Logging, and one Logging serves one
server. Logging takes 8,192 links (`LoggingServer.Capacity`; it was 1,024, and the 1,025th series was refused, which stopped a strategy that
quotes every listed spread at about 1,200).
- **Its ring is 64 KB live** (`Series.RingLength`), in ordinary memory. It was one 2 MB huge page a series, of which the CME box has 4,096 in all,
  and a client's own socket takes 16. x86 has huge pages of 2 MB and 1 GB only, no 64 KB one; a series writes a record now and
  then, so the page size is not on any hot path. Logging reads every 100 ms: 64 KB is over 600 records of 96 bytes in between.
- **2 MB in a backtest:** at full speed a strategy can write more than 64 KB before Logging reads it, and a writer never waits.
- **`ServerSocket.PollPids` asks about each process once a pass**, not once a client (`_isAliveByProcessId`, cleared at the start of each pass, its memory
  kept): it runs every millisecond, asking is a system call, and 1,200 links took half a core to watch. It first remembered only the last
  process asked about, which saves nothing when processes connect at the same time and their links alternate.
- Measured on Linux (WSL), live mode, every point on file: 1,200 series, 4,000, and 7,900 connected in 18 s. Logging idle with 1,200 series of 3 processes
  that alternate along the list: 0.14 cores (0.49 asking once a client, 0.52 remembering the last process). One of the processes killed: its 400 links
  close, none of the others.
- **Open files are the next limit:** two a series, in Logging and in the strategy's process. The box starts processes at 8,192 (hard limit 524,288),
  so past about 4,000 series raise it (`ulimit -n`) before starting them.

### A connect never restarts a ring (2026-11-24)

`ServerSocket.OpenClient` always calls `Recover` (park at the ring's end). On a socket without `Persistance` it used to
call `Reset`, which moved the server end to the ring's start and cleared the ring. But a client parks its own end when
it builds its socket, before it connects. If the old ring was still there (a process restarted within the second Logging
keeps a closed link), the client was parked after the old records, Logging read from the start, and nothing the new
process wrote was read for that whole session, with no error. `Socket.Reset`, `ReadOnlySocket.Reset`,
`WriteOnlySocket.Reset` and `SharedMemory.Clear` had no other caller and are deleted. Only Logging's socket ran without
`Persistance`, so the trading server and the Mirror behave as before. A writer must connect before it writes: anything
written between building the socket and the connect being accepted is skipped by the park (every writer connects first).

Test of all three (scratch copy, 2026-11-24; a writer posts nine rows on two channels as its last act; Logging live,
100 ms poll). Old code saved 0 of 72 rows, and with restarts at once every second run was lost even when the writer
stayed alive long enough to be read. Now every row is saved with the writer releasing the link, sending a close message,
being killed between records or killed half-way through one, with restarts two seconds apart and with restarts at once,
and with Logging stopped 300 ms after the writer. Not covered: a writer that dies while Logging itself is shutting down.

**Logging polls every 100 ms live.** `LoggingServer.PollerLoop` checks every reader once and then, in `Realtime`, sleeps
100 ms; a worker then drains each reader with news to its writer's head. Why: to learn whether a ring has news a poll reads
the line the writer will write next, and the writer's next write must then take that line back from Logging's cores
(about +330 ns measured on the CME box, cross-chiplet). Polled continuously, nearly every message write paid that; polled
every 100 ms, at most the first one or two writes per ring after each pass do. Everything else a pass reads is lines the
writer has finished with. What it costs: alerts and strategy logs reach their files up to 100 ms later; a client's audit
file up to about 200 ms later, because records within 10 ms of the newest at a poll are held for the next one to keep the
file in timestamp order (measured 2026-10-13: typically 80 ms, 2–10% of records held over, worst 167 ms in normal
running). A newly announced client is tapped up to 100 ms later (no loss: a tap reads its rings from the start), and a
crash can lose up to about 200 ms of not-yet-appended lines. The rings are 2 MB per channel and writers never
wait for a reader, so a live channel would have to write more than 2 MB in 100 ms before the tap lost records.
`Simulation` keeps the continuous poll: no live latency is at stake there, and a backtest at Max speed could lap a ring
in 100 ms. The ordering margin (`WatermarkMargin`, 10 ms) does not depend on the poll interval: every pass drains every
channel, so a record read in a later pass was written after this pass read its channel; the margin must cover one
pass's drain and how stale a timestamp can be when written. Not fixed by this: when a writer comes round its ring, its
first write to each line the tap read on the previous lap still pays to take it back (a writer-side prefetch ahead of
its cursor would hide that; not done). Considered and not done: a per-ring letterbox where each writer publishes the
sequence the tap may read up to, which removes the last one or two penalties per pass at the cost of work on every
writer's hot thread; worth it only if a measurement shows those remaining penalties.

**Logging's file writes (2026-11-20).** The continuous poll was not enough to keep a simulation's tap ahead of its
rings. On 2026-11-20 a Max-speed backtest left the strategy's `.audit` and `.fill` files with roughly a tenth of its
records (NQ: ids 0-12, then 49-91, then 257 on; the server's own file had every one). A tap that is overtaken is not
told: it reads whatever now sits at its place and carries on. The cause was the cost of a write, measured at 32,000 to
40,000 ns a record, which caps a tap at about 28,000 records a second; that run's audit file grew at 26,600 lines a
second, so the writer was flat out. Two things were costing it:

- **Write-through.** Every file was opened with a 4 KB buffer and `FileOptions.WriteThrough`, so about every seventh
  record waited for the disk. That guards a live audit against a crash; a backtest is simply rerun. In `Simulation`
  the files are now opened with a 64 KB buffer and no write-through (measured: 210 ns a record against 19,000 to
  24,000 ns; 1 MB bought nothing more, 194 ns). `Realtime` is unchanged. The mode is the Logging server's, set from its
  name ("realtime" or "simulation"); a name with neither is a simulation, as the poll already assumed.
- **Three strings a record.** The five order records (OrderState, OrderRejected, OrderTarget, Fill, Position), which are
  nearly all of an audit, were serialised to a string, patched with `string.Replace` to carry their symbol, and encoded.
  They are now serialised straight to UTF-8 in a buffer the writer reuses, and written as the half before the
  OrderHeader's first member, the symbol's `"Symbol":"...",` bytes (built once per instrument), and the rest: no string
  at all. Measured against the alternatives on an OrderState: `Replace` 2,332 ns and 3,216 B, one `Concat` 1,689 ns
  and 3,216 B, encoding the pieces 1,596 ns and 2,008 B, straight to UTF-8 1,469 ns and 880 B. A record with no
  OrderHeader throws; `Replace` would have written it without a symbol. The other record types are rare and stay strings.

Together: 2,500 to 2,800 ns a record in a simulation, against 32,000 to 40,000 ns, so a tap can write about 380,000
records a second. `Realtime` costs what it did (32,800 ns against 32,700 ns, write-through dominates) and allocates
880 B a record against 3,448 B. The files are byte-identical to the old code's, checked by running both over the same
records, symbol known and unknown. **Residual:** the rings still never wait for a reader, so a backtest that outruns
even this, or a pause longer than a ring holds, still loses tap records without saying so. The server's own files
arrive on its own sockets and were complete throughout. Not done: making the simulator wait for the tap, which is the
only change that guarantees a complete file.

**Measured after (2026-11-20): the cheaper writes were not enough.** A rerun with them (five equity futures, eight
simulated days in eight minutes, a 16 GB strategy audit) left the strategy's `.fill` files with 23,041 of the server's
29,320 fills: NQ 3,146 of 6,368, YM 5,000 of 6,441, RTY 5,053 of 6,430, NKD 4,268 of 4,480, EMD 5,574 of 5,601. The
`.markout` files, which travel on the strategy's own sockets, had every fill. An instrumented copy of the code, run for
two simulated days under its own server name, counted the cause: the tap read 8.75 million records and was lapped 114
times, jumping over 2.80 million (24%). It was busy only a quarter of the run (33.8 s writing at 3.9 µs a record, 1.8 s
reading at 0.2 µs, 1.2 s sorting, of 145 s), so its average speed is ample. What loses records is a burst: the strategy
opens with about 650,000 records in four seconds, a 2 MB ring holds about 16,000, and a pass reads everything and then
writes everything, so a pass that writes 28,000 records leaves the rings unread for over 100 ms (33 passes did; the
longest took 1.5 s). Fills come in the busiest moments, so they are lost at a higher rate than records as a whole. Three
changes tried in the copy only, over the same two days:

| Ring per channel | The tap writes per pass | Laps | Records jumped | Fills missing |
|---|---|---|---|---|
| 2 MB (as now) | everything it read (as now) | 114 | 2,801,493 (24%) | 4,434 of 11,202 |
| 64 MB | everything it read | 1 | 524,287 (4.5%) | 585 of 11,115 |
| 2 MB | at most 2,048 records, the rest held in order in memory | 21 | 1,081,278 (9.4%) | 1,607 of 11,191 |
| 64 MB | at most 2,048 records | 0 | 0 | 0 of 11,212 |

Neither change alone is enough: a big ring alone grows the batch a pass writes (565,643 records in one pass, 2.7 s
away from the ring), and a capped pass alone still meets stalls in Logging itself that outlast a 2 MB ring (a write of
2,048 records took 0.8 s once; garbage collection paused it 1.7 s in all). Together they lost nothing here, with up to
2.1 million records waiting in Logging's memory. That is still not a guarantee, and neither is in the code. The four
runs' fill totals differ although the days are the same: the simulation does not repeat exactly.

**Declined (2026-11-20).** Left as it is: a simulation's tap files (the strategy's `.audit`, `.fill`, `.position`) may be
incomplete; it does not matter enough for a simulation and cannot happen live, where nothing writes that fast. The
server's own files and the `.markout` files are complete. Not to be raised again.

### Connect: every request is answered

- The server's reply carries `ClientId`: the client's id when 0 or more, otherwise a `ConnectRefusal`
  (`NoClientIdAvailable`, `ServerError`, `AlreadyConnected`, `Closing`, `ReservedClientName`, `NotReady`). `SocketHeader`'s
  layout is unchanged. Before this, three cases got no reply and `Connect` waited forever.
- `Connect` throws `ConnectRefusedException` (its reason in `ConnectRefusal`) and only `Dispose`s the socket: a refused second
  process maps the same rings as the live one, and `Close` would write a close message into them, ending the live session
  and cancelling its orders. Its exit action (close at exit) is cancelled on `Dispose` for the same reason.
- A throw while deciding is answered `ServerError`; each listen pass is wrapped too, since that thread is what notices dead
  clients and cancels their orders. A reply left by a client that died before reading it is emptied before the next is
  stored (Linux keeps the region).
- A request's own `ClientId` is ignored (forced to -1): only `LoadClients` may pass a stored id.
- A client's constructor that throws after `Connect` disposes itself, so the server releases the name; a retry in the same
  process used to hang.

## Remote workspaces (the Mirror)

People outside the colo (arb's risk desk, the home office) run the normal Workspace against a copy of the CME server, with
full order entry. Either end may open the link, set in the JSON alone; which one does is the networks' choice (the CME box
dialling out needs no inbound rule at TNS; a desk dialling the box needs none at the office).

- **Realtime only (2026-10-21).** A desk mirrors only a live server: the Mirror always runs `ClockMode.Realtime`, has no
  `ClockMode` setting (an old config's `"ClockMode"` is ignored), and a server restart is always rebuilt on the desk.
  Until then a simulation Mirror followed the simulated server's header clock, refused another run's copy, and stopped
  at a server restart. A test server for the Mirror must run Realtime too: server directories are
  `<root>/Servers/<ClockMode>/<name>`, so the Mirror finds no server under `Servers/Simulation` (market data is not needed
  to test links and restarts).
- **Two ends, one program.** `Mirror.exe <absolute config path>` reads that file; with no argument it reads
  `MirrorConfig.json` in the working directory. A missing file is written with defaults and the program stops, naming its
  full path. One build can so serve both roles from two files (a relative path would resolve from the working directory;
  it is not checked). `MirrorRole Local` runs beside the real server, `Remote` where people sit. Either end may
  listen (`ListenPort`), dial (`ConnectAddresses`, redialled every second), or both. A listening end accepts only its
  `IPWhitelist` (the box: each risk desk's address; a desk: the box's), and refuses to start with it empty: links are
  unauthenticated, so whoever reached a listening Local end would get full order entry. Until 2026-10-14 a Local end
  refused to listen at all; it may now, behind the whitelist and a firewall rule to the same addresses, inside a VPN.
- **Rows down.** The Local end attaches read-only and publishes every 100 ms on its own clock while a remote is connected
  (`LocalMirror.IsPublishDue`; with none connected nothing is published). One cadence, however many desks: each pass
  reads every row (the cost below), so passes must not scale with desks. Until 2026-10-27 a publish ran on the pass any
  remote's ping arrived (every 100 ms on that remote's clock) and on every order state a stand-in read, so three desks
  made about 30 passes a second plus one per remote trader's order; now 10 a second flat, a remote's own order shows
  within 100 ms instead of on the next pass, and a new remote's snapshot comes on the next tick. A pass sends each remote
  every row whose bytes changed since the last pass; a remote that just connected gets every row. Bytes, not seqs: the
  server writes TradingStatus, Timestamp, QuantityAhead and the rate limits in place without moving the seq. A pass sends
  the server header, then rows, then `AllocatedClientId`s, then a heartbeat, so no GUI gets its id before the rows that hold it.
  The header is its own packet, not a row: the remote sizes its copy from the first one and posts it in the copy's
  `LetterBox`, as a server posts its own; later ones are written into that entry. It also carries the Local end's
  `Context.GetLayoutHash()` (FNV-1a over each array's row size and capacity, in creation order), and the Remote throws at
  startup, naming both values, when its own differs: rows are tagged only by array number, so a desk on a different build
  (an array added, removed or resized) would put rows into the wrong arrays and show plausible but wrong orders and
  positions. Both ends must run the same build. A row being written as the pass reads it
  (odd seq, or the seq moving during the copy) is skipped and caught next pass (`SharedArray.TryCopy`, which never waits):
  `TryRead` would spin, forever on a row a dead client left mid-write. The order walk (`OrderEnumerator`, the GUI's order
  grids) does the same for the same reason: a slot mid-write is skipped for that refresh, never shown torn (a torn row can
  mix two orders, and the GUI acts on what it shows).
- **Every `SharedArray` row is framed at construction** (`Protocol.Stamp`: `Magic` and `Length = sizeof(T)` where missing,
  `Sequence` untouched, by any write-capable opener). Rows the server edits under the lock (order states, positions) never
  get a frame from `Write`, and `TryRead`/`Read` refuse a row without one: the mirror saw every order state as Empty. An
  unwritten row still reads Empty (`Sequence` 0). The server header is no longer also opened as a one-row array
  ("array 0"): that region is a `LetterBox`, whose `Length` means "posted", and a frame stamped on it would fake a post.
- **Cost to the server.** A line the server wrote since the last pass costs its next write a cross-chiplet ownership recall
  (measured about +330 ns on Zen 4, once per hot line per pass; comparing bytes or checking seqs first costs the server
  the same). Writing everything twice to a ring for the mirror measured worse: it pays on every event. The Local end runs
  on the housekeeping cores, since each CoreGroup fills its chiplet.
- **One ManualClient per open remote GUI; the Workspace's client is a pass-through to it.** The remote lists its open GUIs
  every second (`GuiList`), and at once when one connects. The Local end starts a ManualClient, the GUI's stand-in, under
  the same name for each newly listed GUI and closes it when the GUI is no longer listed or its remote drops; the server
  then cancels what it left working, as for any client that closes, and refuses a reopen `NotReady` while those cancels
  are pending (a stand-in it could not start is tried again on a later `GuiList`, at most every 3 s). The stand-in's id is
  the GUI's id on the remote, so the copied order rows and the ids in the GUI's orders are its own: no id translation.
- **Which Workspace is remote: only a live Remote Mirror says so.** `ManualClient.Open` first opens a plain ManualClient.
  The Remote Mirror's `ServerSocket` refuses every name that is not a remote desk's (`ConnectRefusal.RemoteDesk`), and
  Open then opens the same number as a `RemoteClient`; the real server never gives that answer. Why not a marker file or a
  flag: a file outlives the Mirror that wrote it, and a Workspace that once saw it beside a real server would send nothing
  that server reads. A remote desk's GUI names end `@<machine>` (`Client.GetGuiName`): no Workspace on the CME box or
  on another desk can hold one, so after a link loss nobody else can take a remote GUI's name, and with it its client id,
  before its stand-in is started again. The Local end reads the principal from the name before `_GUI<n>@`
  (`ManualClient.TryParseRemoteGuiName`). Names still fit 256 characters, folder included (see "Setting up a remote desk").
- **A `RemoteClient` holds nothing.** Each call (order target, allocation, algo status, risk limit) goes unchanged into its
  socket's admin channel; the Remote Mirror forwards it, and the Local end makes the same call on the stand-in, which takes
  the slot, runs the RiskLayer, writes the target row and sends. Nothing comes back down the GUI's socket. The
  RemoteClient holds no order state, writes no row and raises no event: a remote Workspace
  shows only what the copy holds. The InstrumentHeaders grid watches the server's allocated instruments
  (`ServerContext.InstrumentIds`), so an allocation shows there without an event.
- **The copy is read-only on the remote.** The Remote keeps it under the same server leaf name and runs a `ServerSocket`
  under that name, where only `RemoteClient`s attach. The Mirror is its only writer, and it writes only the Local end's
  rows. Rows are stored with `RecoveryWrite`, which repairs one a killed Mirror left mid-write. Names travel relative to
  `Context.DirectoriesRoot`; each end puts its own root in front (`MirrorPacket.RewriteNames`). Why: a remote GUI that wrote
  its own target rows beside the Mirror made two writers per row, which needed a per-GUI reconcile after a link loss and a
  close-out after a Workspace restart; with one writer neither exists.
- **A remote order shows once its row returns.** Its target row is written beside the server, so it appears when the next
  pass brings the row down: the stand-in's first order state from the server triggers that pass at once, so about one round trip, then the Workspace refresh. The GUI never shows its own action
  before the Local end has it. A click lost in a dying link never appears.
- **Answers.** A `RemoteClient` connecting on a remote waits for the Local end's `AllocatedClientId`: its id, or the server's refusal
  (`AlreadyConnected`, `NotReady`), which `ManualClient.Open` handles as on the CME box (the next number, or ask again in
  a second). A second Workspace under a name already open on the same remote is refused at once.
- **The latency display.** One link per remote machine, so one number, kept in the copy for every Workspace there:
  `Context.GetLatency(coreGroupId)`, a `Tools.Duration` per CoreGroup (the shared array `<server>/Latency`), below 0
  while disconnected; on a remote copy, index 0 is the Mirror link. The Remote Mirror sends a `Ping` every 100 ms carrying
  its own monotonic clock (`Timestamp.StopwatchNow`, the machine's `Stopwatch` as a `Timestamp`); the Local end answers it at once as a `Pong` (2026-10-27; until then after the publish it triggered, which made publishes scale with desks), so the round trip is the Local loop and the link; the
  Remote times it on that same clock (no clocks need to agree) and writes `Latency[0]` every pass: the worst of the last
  10 round trips, or, when longer, the age of the oldest unanswered ping (the newest answered one's age less one interval),
  so it climbs through a stall (a new link starts afresh, 2026-10-14: its round trips cleared, its unanswered age counted
  from when it connects, its first ping sent at once; before, the old link's last pong made a Local Mirror restart read as
  a latency of the whole outage, climbing until the new link's first pong); `RemoteClient.s_noLinkLatency` (-1 ns) at
  once when the link drops, and `s_brokenLinkLatency` (-2 ns) from 10 s without a heartbeat (`RemoteClient.s_silenceTimeout`,
  also `TcpLink`'s silence limit): a Local end that answers pings but no longer publishes reads as broken, not as a healthy
  number over a frozen screen — that heartbeat rule waits until this link's first snapshot has arrived (2026-11-13, below),
  since until then no heartbeat is due. A remote Workspace shows it beside its clock exactly as written, to the microsecond (`232.417 ms`, so a steady
  link visibly ticks), at -1 ns as "Connecting…", at -2 ns as "Connection broken – reconnecting…", and otherwise negative as "38.214 ms Initializing…", the number first either way so it keeps its place on the bar: the number only ever comes from the Remote
  Mirror (2026-10-14; before, the Workspace showed the row's age when longer, so a closed Remote Mirror read as a latency
  climbing for 10 s). Two states come from the Workspace itself: "Remote Mirror offline" once the Remote Mirror its
  `RemoteClient` connected to has exited (`RemoteClient.IsRemoteMirrorAlive`, the process id from
  `<server>/RemoteMirrorProcessId`, checked each 100 ms refresh, so within about 100 ms however it ended), and "Remote Mirror
  not responding" when it is alive but has not rewritten the row for 10 s (a hung main thread). The Workspace reads the
  value plainly, not through the seqlock: one aligned 8-byte `Duration` cannot tear, and a seqlocked read would spin
  forever on a row a killed Remote Mirror left mid-write, and would throw on an unwritten row. The Local end never writes the array (the server's rows are unwritten, so they are never
  published over the copy's). The ping is also the link's keep-alive. A Workspace beside the real server shows no number;
  once the server's process has exited (`ProcessId.IsAlive(ServerHeader.ServerProcessId)`, each refresh) it shows
  "Disconnected – server stopped, close this Workspace" there instead: it cannot reconnect by itself, and while it maps the
  dead run's header the server cannot restart (see "A server never starts on a previous run's memory").
  Clicks while the link is down are dropped, with no refusal: the display is the signal. The clock beside it is
  `Context.GetLatestMarketDataTimestamp()`: the newest `NicTimestamp` among the books of the window's principal (every
  instrument for a server workspace, the strategy's own for a strategy workspace), read from the copy's book rows, so it
  moves only while the server is alive and those markets update. Read together: a moving clock and a healthy latency mean
  all is well; a frozen clock with a climbing latency or "Connection broken" means the link or a Mirror is down; a frozen
  clock with a healthy latency means the server has stopped or those markets are quiet (no code needed for that case).
  Until 2026-10-21 the clock was `ServerHeader.Timestamp`, which every CoreGroup thread rewrote on every book update: one
  shared line, also read by every order's risk check, pulled between chiplets on each update. The server no longer writes
  it; it is the simulation clock only (written by `ServerSimulator`, followed by a simulated Workspace).
- **The first snapshot has its own phase, and never kills the link (2026-11-13).** A link's first `Publish` queues every
  written row of every array, which over a mobile link is seconds of transfer. Three things used to go wrong at once, all
  of them at 10 s. **The link died:** `TcpLink` set `SendTimeout` to the silence timeout, so a blocking write that had not
  drained in 10 s threw, the link dropped, the remote redialled and started the snapshot again — a desk whose snapshot
  does not fit inside one 10 s write window could never converge, which is what the ARB desk was doing (`Unable to write
  data to the transport connection: Connection timed out`, a new ephemeral port every second). There is now no send
  timeout: a write that blocks is a peer reading slowly, not a dead one. Liveness stays on the read side, where it
  belongs — both ends send at least once a second, so a silent peer still fails within 10 s, and the `Dispose` that
  follows throws the writer out of its blocked `Write`, so no thread can hang. A peer that genuinely cannot keep up is
  still dropped, by `s_maximumQueuedPackets` rather than by one slow write: a volume bound, not a time bound.
  **The desk was told it was broken:** `Latency[0]` went to -1 ns from 10 s without a heartbeat, but the heartbeat closes
  a publish pass and so cannot arrive until the snapshot has, so a healthy transfer read as a dead link. That rule now
  waits for `RemoteMirror._isSnapshotComplete`, set by the first heartbeat on each link and cleared when a link is taken.
  **And the number was meaningless:** the latency is the worst round trip or the age of the oldest unanswered ping, and
  the Pong was queued behind the whole snapshot, so it measured the snapshot's remaining transfer (6,497 ms on a phone)
  rather than the link. A `Pong` now goes out through `TcpLink.WritePriority`, which puts it in front of everything
  already queued and flushes it on its own. Only a packet whose meaning does not depend on where it sits in the stream
  may do that: rows, the heartbeat that closes them and a GUI's `AllocatedClientId` are read in order and must keep it, so
  a timing probe is the only user. The remaining floor is what TCP has already been handed and cannot reorder, so during a
  snapshot the number reads a little high, not seconds high. The desk therefore shows one number in every phase —
  "Connecting…" with no link, "38.214 ms Initializing…" while the first snapshot lands, "38.214 ms" once it has — and the
  phone starts its bar before the connect finishes, so a cold start shows the same three. `Latency[0]` carries four
  meanings on one `Duration`: -1 ns no link, -2 ns a link that stopped publishing, any other negative the snapshot with
  its own latency, and 0 or more a synced link. That is the ceiling: a fifth state wants a row of its own rather than
  another sentinel. A desk Workspace sees "Initializing…" only on a re-snapshot, never at a cold start: the Remote Mirror's
  `ServerSocket` does not listen until its first heartbeat, so no Workspace can be open during the very first snapshot.
- **The link is compressed (2026-12-17).** Each direction of a `TcpLink` runs through a zlib stream at its fastest level.
  The first snapshot is mostly empty rows: the 51 MB instrument table is 2.4 MB compressed (22x, gzip -1 on the box,
  0.14 s), so a snapshot over a WAN at about 85–190 KB/s takes seconds, not the 4.5 minutes it took. The writer's flush
  is a zlib sync flush, so a packet still leaves at once and a `Pong` times the link as before (loopback ping-pong unchanged
  within noise). An old and a new Mirror cannot talk: every Mirror on a link updates together.
- **Folder sync (2026-10-21).** Each desk keeps a byte-for-byte copy, at the same relative paths under its `Data`, of every
  file in the folders of the Workspaces open on it: each GUI's principal (the server for a server workspace, the strategy
  for a strategy workspace) and the GUI's own folder (its stand-in's audit), everything except `Workspaces` folders, which
  stay each machine's own. The widgets that tail files (Audit Trail, Fills, Charts) work on the copy unchanged; they open
  files with `FileShare.ReadWrite`, so the desk writes while they read.
  - *Off unless the desk asks (2026-10-22).* `MirrorConfig.IsFolderSyncOn` (default `false`): a desk syncs only when its
    config says `true`; otherwise `RunRemote` builds no `FileSyncRemote`, the desk's GuiList says `IsFolderSyncOn = false`,
    and the box sends it nothing (its Audit Trail, Fills and Charts stay empty; rows and orders are unchanged). The
    risk team's package (the Production template) leaves it out, so it is off; our own desks' templates (NewRelease,
    Adrian) turn it on (2026-10-23: the risk team no longer gets NewRelease). It is the desk's preference, not access control: a desk that edits
    its config to `true` is served, so keeping files from a desk needs a box-side rule (not built).
  - *No subscription message (2026-10-22).* The GuiList a desk already sends every second carries one byte,
    `MirrorGuiList.IsFolderSyncOn`, and the box derives the folders from the listed GUI names itself
    (`FileSyncLocal.Serve`): the GUIs and the sync cannot disagree, and the folder rule lives on the box only. A change of
    folders announces every file afresh. The same-day `FileSubscribe` packet (the desk listing folders) was removed.
  - *One link.* The sync rides the desk's single row link, so rows and files connect and disconnect together. A row waits
    behind at most the desk's requests in flight (4 of 512 KB: about 160 ms at 100 Mbps, 16 ms at 1 Gbps, and only while
    files catch up). A first two-link design (2026-10-21, same day) let the links fail apart and was replaced.
  - *Each fact has one owner.* The box owns what a file is: every 100 ms (`FileSyncLocal`, one per `MirrorSession`, on
    the Local's main thread) it announces `(path, length, write time)` for each file under the desk's GUIs' folders
    whose version changed, and it keeps no picture of what the desk holds. The desk owns what it holds: its own files.
    `FileSyncRemote` (on the Remote's main thread, inside `RemoteMirror.Read`, one object for the desk's life) compares
    each announcement with its copy on disk, and asks for what the copy lacks: a file of 64 KB or less, or a copy that is not a shorter start of the box's file, from 0; a bigger
    file from the copy's length (big files only grow). The box answers a request (up to 512 KB) with consecutive 64 KB
    chunks from the offset asked for, a short or empty chunk ending the answer. It serves only files it announced; a
    request for any other, or for one gone since, is answered with a withdraw (`FileVersion.s_withdrawn`, length −1), and
    the desk stops asking for it (its copy stays). A
    copy made whole takes the box's write time, so the copy itself says what the desk holds; a copy whose length and
    write time match (or, for a big file, whose length matches) is settled. The desk asks only up to the length announced:
    the box serves what the file holds when it answers, so a request past the announcement would let the copy outrun the
    box's word and look rewritten (verification, 2026-10-22: a live 1 GB audit was refetched from 0 forever). One request
    per file in flight, 4 in all; when an answer ends, its slot goes to the file waiting longest, so a live fill never
    waits behind catch-ups; a request's slot is held until its answer ends, whether or not the copy took its chunks.
  - *Why pull.* A first design had the box decide what the desk lacked from its own model of the desk's disk (lengths,
    last 64 bytes, a generation per subscription). Every failure the adversarial tests found (2026-10-21) was that model
    drifting from the real disk: a refused write, a subscription that failed to build, a same-length edit, an append
    without a moved write time, chunks in flight across a resubscribe, an unbounded push. With the desk asking from what
    it really holds, a chunk always fits, and there is nothing to drift.
  - *Refusals.* A desk file another program holds without sharing (an editor, Excel) is not written: logged once, and
    asked for again once a write open succeeds. A box file the Mirror cannot read is answered empty; the desk asks again
    on its next 100 ms check. A box name this machine cannot hold (a `:` on Windows, `..`) is not synced (logged).
  - *Measured* (scratch harness `filesync2`, both ends in one process over loopback, 2026-10-22): append median 63 ms
    (max 105); config rewrites shorter, same length (a change far from the end) and longer, 63-102 ms; 40 MB at 65 MB/s;
    a live append during a 200 MB catch-up 31 ms; 20 link cuts in 6 s and 1,519 appends in 3 s caught up at once; a locked
    file synced 17 ms after release; a desk restart over its copy fetched no file again.
  - *Accepted residuals.*
    - A file bigger than 64 KB rewritten in place to the same or a longer length is taken for an append (big files are
      append-only logs by contract); a whole refetch of a big copy, which only an out-of-contract rewrite causes, cuts it
      to one chunk while a widget may tail it (its rows can repeat).
    - A file of 64 KB or less is fetched whole on each announced change (at most about 640 KB/s per live small file).
    - Deletions are not mirrored: a box file deleted is withdrawn when next asked for, and the desk's copy stays.
    - A box file the Mirror cannot read is answered empty, which cuts a copy being fetched whole to empty until it can be read.
    - A desk that can open but not write a copy (a full disk, a byte-range lock) keeps the link as busy as a catch-up.
    - Box names that differ only in case, or end in a dot or a space, collide or change on a Windows desk (out of contract).
    - The desk's Data folder must be on NTFS or ReFS: settling a small copy compares 100 ns write times.
    - The box scans each desk's folders every 100 ms on the Local's main thread (about 2 ms per 1,000 files on Linux):
      folders up to a few thousand files, a few desks. A Local Mirror on Windows (a test box) refreshes each file during
      the scan, since NTFS keeps a held-open file's listed size stale (LoggingServer appends to a file it holds open all
      day): about 16 ms per 1,000 files there. A file named for a day before yesterday (`yyyy-MM-dd.*`: audits, alerts,
      LoggingServer logs) is finished and closed, so its listing is right and it is not refreshed; the day's margin covers
      UTC, Chicago and local dates. A 200-file folder (90 days of audits and alerts, 20 undated) scans in 0.8 ms on Windows.
      A finished day's file written again (a backfill) while held open would be missed on a Windows box until it closes.
- **Link loss.** Ten seconds of silence ends a link; both ends send at least once a second. The Remote closes a dead link at
  once, so the Local end sees it end and redials without waiting for its own 10 s; the Local end drops what was still
  queued on it, closes that link's stand-ins, and the server cancels what they left working. While the link is down a
  GUI's calls are dropped. When the link returns the remote gets a full snapshot (a row skipped mid-write during it is
  sent the next pass) and its GUIs are listed again; a call that reaches the Local end before its GUI's stand-in is started
  again is dropped (a residual: the latency is the link's, not that GUI's, so it does not show this). Nothing is reconciled: the remote holds no order state, and every
  order's end is in the copied rows.
- **A Remote Mirror restart (2026-10-14).** Workspaces still open keep the last Remote's copy mapped, header posted. A new
  Remote no longer waits for them to close: when its header cannot be posted it reuses that copy, wiping it as on a server
  restart (`newServerHeader`), and posts its own process id in `<server>/RemoteMirrorProcessId` once it listens. Each
  Workspace's `RemoteClient` noted the Remote's id at connect; `IsSessionEnded` (a new server or a new Remote) makes it
  rebuild in place, under its own GUI number. The old sessions need no close: the new Remote's `ServerSocket` starts with
  no clients, and every socket skips to the head of its rings when built, so a call left unread in a ring is not
  replayed. Not reused, as before (the Remote stops, saying to close the Workspaces): a copy sized for other capacities
  or another build (its layout hash differs from the box's). Restart
  harness R8: two GUIs open, the Remote killed and started, both rebuilt under their own names and their calls reached
  the server.
- **Restarts (2026-10-13).** The Remote tells them apart by the server's process id in each server header, which opens every
  publish pass, so it is checked before any row from a new link is applied; until a link's first header is checked,
  nothing goes up it (no GUI calls, no GuiList). Every header's `LayoutHash` must also equal this desk's, or the Remote stops
  (a Local end of another build would put rows in the wrong arrays). **A Local Mirror restarted over the same server is a
  link drop**: its stand-ins died with it (the server cancels what they left working), the new one gets a full snapshot and
  the GuiList, and starts stand-ins under the same names, which the same server gives the same client ids; every Workspace
  carries on. **A restarted server is a new run** (client ids handed out in whatever order GUIs reconnect, instrument ids
  that can shift when an instrument is no longer listed, rows it has not written yet), and the desk rebuilds on it in
  place:
  - *The Remote.* One `RemoteMirror` object serves one server process. Seeing another process id, it stops reading (the
    rest of the link is the new server's) and `RunRemote` disposes it (its `ServerSocket`, every GUI slot, the pending
    table; a GUI waiting in `AllocateClientId` is answered NotReady and asks again) and builds a fresh one over the same copy
    and the same link. The fresh one resets every row of the copy to unwritten (`SharedArray.Clear`: sequence 0, zero bytes,
    frame kept, so none of the old run's orders or positions shows where the new server has not written), applies the new
    server's snapshot, and at the heartbeat that closes it writes the new header and starts listening. Old GUIs are attached
    to no socket, so their calls are never read and they are never listed, as long as no other window takes their names (each
    rebuilds under its own GUI number, below): there is nothing stale to track. Why one object
    per server: the Remote's slots are indexed by the server's client ids, and a new server can give a GUI an id another
    GUI's old slot holds, whose socket was built for the other name (tested: calls silently lost).
  - *Each remote Workspace.* On its next refresh after that header (so against a complete copy) it sees the new process id
    and rebuilds every Workspace of its process in place (`Workspace.RestartWorkspaces`): `ContextManager.Renew()` once
    (fresh contexts: everything a context learnt of the old run starts over, its cached instruments and positions, the
    server context's symbol strings, a strategy context's client id); every window's layout captured and **every** window
    `Disconnect()`ed (stop its client thread, dispose its widgets and client) before any reconnects, so no window can take a
    name another still holds; then per window: take the renewed context for its principal, `Connect()` (a new client asking
    for the window's **own GUI number first**, wrapping round the 8 if it must fall back, its id from the new server), and
    restore its widgets only (`RestoreWidgets`: its size, position and state are left alone). The window and its menus
    never close; one that cannot reconnect (or whose strategy is not in the new run) closes, saying why. Only a connected
    window starts a rebuild, so refreshes such a closed window had queued cannot start another. Nothing is unmapped: the
    replaced contexts, and the GUI client's own context (`RemoteClient.Dispose` retires it, `ContextManager.Retire`), stay
    mapped until exit, views of the same copy, so a timer, the simulation clock thread, a warm-up or a widget's late
    callback (a dialog it awaited) still reading through an old one reads valid memory, and nothing waits. Why its own GUI
    number: a GUI's ring is named after it, and the fresh RemoteMirror holds no record of who had which name; a Workspace
    asking for the lowest free name could take another window's that has not rebuilt yet, so its stale calls would reach the
    wrong stand-in and one window's close would end the other's session (tested with two GUIs rebuilding seconds apart).
  - *The Workspace keeps its own list of open windows (2026-10-14).* `Workspace.OpenWorkspaces`: a window adds itself
    when built and removes itself when closed; the rebuild, closing (the last window shuts the app), saving a workspace's
    other windows, and `WorkspaceRunner` (screenshot, close all) all use it. Why: Avalonia 12's `desktop.Windows` lists only
    windows opened after the lifetime starts, and the first Workspace opens before it (checked in a scratch Avalonia 12
    app: `Count` 0 with the first window up, 1 once a second opened). The first box test of a server restart showed it: the
    rebuild found no window and was retried every 100 ms (a fresh `ServerContext` each time), the latency text stayed
    blank and the window's calls went to the closed stand-in.
  - *A rebuild never closes the old name (2026-10-14).* A new window can take a name in the fresh copy before the window
    that held it on the old server notices the restart (the copy's header, with the new process id, is posted before the
    Remote listens). `RemoteClient` remembers the server process it connected to and its `Dispose` skips the close message
    when the copy's header names another: the old session already ended with its server, and the close would end the new
    window's. Before, it did: the new window's stand-in closed and its calls went nowhere (restart harness T4b).
  - *Widgets restore by instrument id, by design.* A ladder or other widget that saved an `InstrumentId` reopens on that
    id, also after a rebuild: if the restarted server allocated its instruments in another order (one no longer listed
    shifts the later ids), the widget shows whatever that id holds now. Declined (2026-10-13): restoring by symbol.
  - *Start order on the CME box.* A rebuild uses the first complete snapshot of the new run, so the Local Mirror must start
    after the server has loaded its clients and instruments (`LoadClients`, `LoadInstruments`), not merely after it posts
    its header; otherwise Workspaces rebuild against a run with no instruments yet.
  - *Residual: a torn row across the wipe.* `Clear` returns a row's sequence to 0, so a Workspace reader descheduled between
    reading a row's sequence before the wipe and re-reading it after the new run's first write (which can reach the same
    even value) could accept a row mixing both runs. It needs a stall of milliseconds at exactly that moment, during a
    rebuild that discards that Workspace's view anyway; accepted.
  A layout change stops the Remote instead (a desk mirrors only a live server, so a restart is always rebuilt): it
  writes -1 ns into `Latency[0]` first, so every Workspace reads "Connection broken" at once, and is
  restarted by hand. A Remote stopped any other way (killed, closed) leaves its last latency value, and the 10 s age check
  catches it. A server restart still cancels every working order (the old run's state is gone). Replaced: the heartbeat's
  Local start time, which ended the desk on any Local restart.
- **A connect request leaves the letterbox only as it is answered (2026-10-22).** A client posts its request once and waits
  for the reply (`ClientSocket.RequestClientId`). `ServerSocket.PollLetterBox` reads it with `TryPeek`, decides, and empties
  the letterbox just before it replies. Until then it emptied the letterbox first, and on a desk deciding takes a round trip
  to the box (`RemoteMirror.AllocateClientId`, up to 10 s): a Remote killed in that window lost the request, and its
  Workspaces waited on "Waiting for server" for good (lifecycle harness, S7b, about 1 run in 3). Emptied before the reply,
  never after it: a listener that died between replying and emptying would leave the request for the next one, which
  would answer it again, start a second stand-in, and bring the real Workspace back as GUI1. While a request is being
  decided, another client's post waits in its `TryStore` loop; the listener answers one at a time either way.
  Residual: a listener that dies in the microseconds between emptying and replying leaves that client waiting; close and
  reopen the Workspace.
- **The Local Mirror lives and dies with the server.** It reads `ServerHeader.ServerProcessId` once at startup and stops
  when that process has exited (`ProcessId.IsAlive`, every pass): a dead server's stand-ins would be read by no one, and
  the server cannot restart while this process maps its header (next bullet). Its exit closes its TCP links, so a remote
  sees the link end within one network trip and shows "Connection broken" at once; once the server is back, the new Local
  end's server header carries the new process id and the desk rebuilds on it ("Restarts" above). Each server run needs its own Local Mirror (on the CME box the C++ server's
  main starts it after posting its header). One started before any server waits in `EnsureConnected` until a header is
  posted, which blocks nothing (an empty box takes the server's post). One started on a dead run's header (still posted
  because some process maps it), or on a `ServerProcessId` of 0, exits at once: it checks right after attaching, before
  its `AlertManager`, whose connect would wait forever for the dead server's Logging (that Logging exits with its
  server). Residual: a server that dies while a starting Local Mirror is inside that connect leaves it waiting there, and
  it must be killed by hand (the restart's refusal names "Local Mirror"). Residual: the check trusts a bare process id, so
  if the dead server's id has been given to another process, that process reads as the server. The refusal then names
  it as "already running", and a Local Mirror started on that header keeps running until it exits. Not fixed: the CME
  box's ids exceed 3.4 million since its July boot, so they wrap about every four months and one coming back within a
  restart window is unlikely; Windows reuses ids sooner, but only the simulation runs there. The fix, if ever needed, is
  the server's start time stamped beside its id (a header layout change). Only the whole box going dark sends no close;
  the 10 s silence catches that.
- **A server never starts on a previous run's memory.** `ServerContext.Connect` posts the header into a `LetterBox`, which
  refuses a post while a value is there, and nothing ever empties it. So while any process still maps the dead run's
  header (a Local Mirror, an algo, a Workspace) a restart throws, naming the case: "already running as process N" when
  that process is alive, otherwise "previous server (process N) has exited, but other processes still map its shared
  memory; stop its clients…". Once nothing maps them the regions are unlinked, and the restart starts on empty memory.
  Declined (2026-10-13): overwriting a dead run's header. The server would start on that run's order rows, rings and
  allocations (a state row still `Active` for an order CME may already have cancelled), and every client left running
  would be read by no one, silently: a restarted server reads only clients that connected to it. Residual: a server that
  dies inside the header's lock (`AllocateClientId`, nanoseconds) leaves its sequence odd, and the restart's post then
  spins in `AcquireLock` instead of throwing.
- **`ServerHeader.ServerProcessId`** (offset 173; the header is now 177 bytes): the publishing server's process id, stamped
  by `ServerContext.Connect`, the one place that publishes the header, so no host sets it. Read by the Local Mirror's
  liveness check and by `Connect`'s refusal. A remote copy carries the CME box's process id unchanged: never test it
  against the desk's processes.
- **No Logging on a remote desk.** The Remote starts none, taps no GUI socket, and a Workspace running a `RemoteClient`
  creates no `AlertManager` (its client thread's exceptions go to its console). Rejects alert beside the server: the Local
  Mirror runs one `AlertManager` on the server's context, subscribed to every stand-in's `OrderRejected`, and reports its own
  exceptions to it too (so the Local Mirror starts only once the server's Logging listens). It connects as
  `<server>/LocalMirror.alert`, not the context's default `<server>.alert`, which the trading server itself holds: Logging
  keeps one connection per name and refused the Mirror `AlreadyConnected` (seen on the CME box, 2026-10-13); its alerts
  land in `<server>/LocalMirror/Alerts/`. The stand-ins' sockets are tapped by the server's Logging like any client's, so the CME box has
  the full audit, which the folder sync copies to each desk that has those Workspaces open. The `AlertManager` also alerts
  `TaskScheduler.UnobservedTaskException`, so the dial loop cancels a connect that times out (`TcpLinkConnector.DialTcpLink`,
  a 2 s `CancellationTokenSource`) instead of abandoning it: an abandoned connect task faulted unobserved, and with the home
  PC off overnight (a dropped SYN every redial) that was an Exception alert about every 3 s, over 1,000 an hour.
- **Spread symbols resolve through the process's ServerContext.** `LeggedHeader.GetLegHeader` is one static per process,
  set only by the first `ServerContext` created (`??=`); a `ClientContext` never touches it. Every process has a
  ServerContext that lives as long as it does (the server's own, `ContextManager`'s, the Remote's copy). Not
  `ContextManager.ServerContext` itself: the simulation server builds its own before `ContextManager.Initialize`, and the
  Remote Mirror never calls it. `ServerContext.Dispose` clears the lookup if it is its own, so a test that starts another
  server in the same process takes it over. Why: every context used to set it to itself, so it pointed at the newest; in the
  Local Mirror that is the last stand-in started, and once that stand-in closed (a GUI closing, a link drop) the next spread
  lookup went through that disposed context: it threw `ObjectDisposedException` (the disposed `ServerHeader` box is read
  first), so a remote desk's spread allocation was silently dropped (only an Exception alert showed it) and a spread reject
  alert named `UnknownSymbol_<id>`; a lookup on the AlertManager thread racing the stand-in's `Dispose` could read unmapped
  memory and crash the process (verified on the loopback harness, 2026-10-12). All contexts of one server map the same
  header array, so the answer is the same.
- **Calls are not aged.** Every call that reaches the Local end is made on its stand-in, however long it took. A call
  clicked during a stall shorter than the 10 s silence limit (the network, either Mirror, or a stale copy) reaches the
  server when the stall ends, acting on the market as it is then: a Buy clicked 1 s into a 9 s stall goes to the exchange
  about 8 s later. The latency display, climbing through the stall, is the trader's signal to wait before clicking. A call
  made while the link is declared dead is dropped (`TcpLink.Write`), and the stand-ins' orders are cancelled. (Until
  2026-10-12 the Local end dropped any call whose copy was over 1 s old by its own clock; removed by the user's decision.)

### Risk desk package (2026-10-16)

Both deploy scripts live under `Publish\`, each building into a `Staging` folder beside itself (ignored by git):
`Publish\CME\PublishAndDeploy.ps1` publishes the solution for Linux into `Publish\CME\Staging` and sends it to the CME box
(rsync plus a dated snapshot there); `Publish\RiskDesk\Publish.ps1` builds the exes once into
`Publish\RiskDesk\Staging\Build`, then one desk package per folder in `Publish\RiskDesk\Templates` (Adrian,
NewRelease, THREADRIPPER, ...), `Staging\BigajRiskDesk_<template>`, each zipped beside its folder, sending nothing
(2026-10-23; from 2026-10-20 two fixed flavour folders beside the script; before, one `BigajRiskDesk` package). A new
desk is a new template folder; the script needs no edit.

A desk gets the zip it is set up for. It unzips to a
`BigajRiskDesk_<template>` folder holding `Mirror.exe`, `Workspace.exe` (NativeAOT, no .NET install, built for `x86-64-v3` (AVX2):
the box's `x86-64-v4` build stops with an illegal instruction on most desk PCs), Avalonia's three native libraries,
`Start.bat`, the short guide, and everything in `Publish\RiskDesk\Templates\<template>\`: its `MirrorConfig.json` and
`WorkspaceConfig.json` and its `Data` folder (the server's folder, and any strategy's, with default layouts).
- **`Start.bat`**, the double-click: unless this folder's `Mirror.exe` runs, first runs `Mirror.exe --update`, which takes
  the box's build when this desk's is older (see "Self-update"), then starts this folder's `Mirror.exe` unless one runs from this folder (matched by full
  path, so a Mirror run from elsewhere on the same PC does not count), with the folder as its working directory, so it
  reads `MirrorConfig.json` there; then starts `Workspace.exe`. Both can start at once: the Workspace waits for the
  Mirror's copy (`Context.EnsureConnected` retries every second). Closing the Workspace leaves the Mirror running; a
  second double-click starts another Workspace beside the first.
- **`WorkspaceConfig`** (`Workspace\WorkspaceConfig.cs`, static JSON beside the executable, read when `Workspace.exe` has
  no arguments): `ServerName`, `DirectoriesRoot` (as `MirrorConfig`'s, so `"Data"` on a desk; the two must agree, or the
  Workspace waits forever on a copy that does not exist, naming the path it waits for), and `Workspaces`, one window
  each: `StrategyName` (`""` a server workspace) and `WorkspaceName` (a saved layout, `""` a blank window). Always
  Realtime. With arguments the Workspace runs as before (one window from `-s -m -c -w -d`); both build the same list of
  `WorkspaceRequest`s, the first the main window. Every window, startup ones included, goes through one queue that
  `WorkspaceRunner.FlushQueuedWorkspaces` posts to Avalonia's loop. A window that cannot open (e.g. a strategy the server
  does not know) is reported on the console and skipped; the others open.
- **No kernel wait on a GUI thread.** `LowLatency.StartBackgroundThread` waits for its new thread to start by spinning on a
  flag (`Volatile.Read` + `Thread.Yield`), not on an event. Why: under NativeAOT a kernel wait on the UI thread (a COM STA
  thread) pumps window messages (`CoWaitForMultipleHandles`), so Avalonia re-enters and builds the next window inside the
  wait; that window's own start-up wait reuses the thread's single monitor waiter and can consume the outer wait's signal,
  which then sleeps forever although its thread is running. Seen 2026-10-19 on a desk with four windows: 2 of 7 AOT starts
  loaded every window (native stacks: the UI thread in `Workspace.Connect` → `StartBackgroundThread` →
  `ManualResetEventSlim.Wait` with all four client threads already looping), 10 of 10 with the spin; the JIT build never
  hung. `Workspace.Disconnect` waits for its client thread to end the same way (`Thread.Sleep(1)` polls, not `Join`), since
  a desk rebuilding after a server restart could otherwise start a second rebuild inside the first (2026-10-20).
- **`MirrorConfig.IsConsoleVisible`** (default true): false makes the Mirror leave its console (`Application.DetachConsole`:
  `FreeConsole`, which closes the window under Windows Terminal and the classic console alike, where hiding it does not)
  after the config checks, appending its output to `Mirror.log` beside the executable. It is then stopped from Task
  Manager.
- **Every line a Mirror writes starts with the time (2026-11-25):** `MirrorConsole.WriteLine` puts `Clock.Now` before
  the message, UTC, in the form every record uses, for example
  `2026-11-25 09:34:43.752_265_200 TcpLinkConnector: 127.0.0.1:1 unreachable (...); retrying every second`. All 20 of
  the Mirror's own lines go through it (Local, Remote and relay ends, the link and the folder sync), on the console and
  in `Mirror.log` alike, so a disconnect or a refusal can be placed beside the server's audit and the desk's own
  records. `Program` sets `Clock.Mode` to Realtime as its first statement, since the opening lines carry the time too.
  A message of several lines (the config, an exception with its stack) has the time on its first line only. Lines that
  shared code prints inside the Mirror's process are unchanged: `Starting background thread: ...`, a context opening,
  the exit actions. Tested 2026-11-25 on a scratch build run as a Remote dialling a port nothing listens on, with the
  console visible and with it left: the opening lines and the `unreachable` line carry the time, in `Mirror.log` too.
- The templates carry the box's address and the server name, so a release changes them in one place. In JSON a backslash
  is doubled (`"C:\\Desk\\Data"`).

### Relay: a desk serves its copy onward (2026-10-27)

A Remote whose config sets `RelayListenPort` (with `RelayIPWhitelist`) also serves its copy to further Remotes that dial
that port: a phone dials the desk first, so the box sees it as one of that desk's windows and not as a session of its own
(over a personal tunnel that gives it a fixed address to whitelist; since 2026-11-06 the box is its fallback, see "Dialling
in order of preference" below). `Program.RunRelay` runs a `LocalMirror` over the copy on its own thread: the same
class as beside the server, with the copy as its `ServerContext`, publishing every 100 ms, answering pings, serving the
desk's synced files. Each GUI a phone lists stands in as a `RemoteClient` of the relay desk (the class a desk Workspace
uses), attached to the relay's own ServerSocket under the phone GUI's name: the relay's `RemoteMirror` lists it to the
box as one of this desk's GUIs, the box starts the real stand-in `ManualClient`, and its id comes back through the usual
`AllocatedClientId` path. A phone's call travels phone `RemoteClient` → phone `RemoteMirror` → `Message` → relay
`LocalMirror.ApplyMessage` → relay `RemoteClient` → relay `RemoteMirror` → `Message` → box stand-in → server. Each hop
has one representative per GUI, as the box has.

A relay is not only for phones: another desk dials that port the same way, and the relay's `LocalMirror` is the class the
box itself uses, so it serves as many Remotes as the box does. Since 2026-11-11 Adrian's desk lists the Threadripper's
relay port first and the box second, so it reaches the box through the Threadripper while that desk is up and falls back
to a session of its own when it is not. The cost of the arrangement is availability, not latency: his desk now depends on
the Threadripper's Mirror running, and a fallback is kept until it dies (see "Dialling in order of preference"), so a
restart of the Threadripper inside the two-second connect timeout brings him back to it and a slower one leaves him on
the box until his next restart.
- **To the box the phone is one more Workspace window on the relay desk**: the same session, the same 10 publishes a
  second, one more stand-in (what a second window costs). The box never knows the phone; nothing on it is configured.
  Declined (2026-10-27): the phone as a second session of the box through a port forward on the desk, which would have
  cost the box a session, a stand-in and a forward to an address it cannot reach, for no gain.
- **Why its own thread:** the Remote's listen thread answers a GUI's connect by waiting for the main thread to deliver
  the box's `AllocatedClientId`; a stand-in built on the main thread would wait on itself. The relay thread is to the
  main thread what a desk's Workspace process is to its Mirror.exe: it reads the copy with `TryCopy` and its stand-ins
  write their rings, which the main thread reads.
- **Server restart:** the relay's `RemoteMirror` wipes and refills the copy; at the new server's first heartbeat the copy's
  header carries the new process id, and the relay thread ends every phone's session (`LocalMirror.Dispose`: stand-ins
  closed, links dropped) and starts afresh with an empty published cache, so each phone redials and takes a full snapshot
  of the new server, header first, as a desk does when the Local Mirror beside a restarted server restarts. Until the
  relay's own first snapshot is complete (its `RemoteMirrorProcessId` letterbox posted) it serves nobody.
- **Relay restart:** the phones redial; their stand-ins restart on the box through the relay's next `GuiList`.
- **The `Latency` array never travels** (`LocalMirror.PublishRows` skips it): each end's row is its own link's. A phone's
  number is phone ↔ relay; the relay's link health shows on the relay's own Workspace.
- The folder sync chains: the relay serves what it has synced. The box's rule is unchanged: a desk's own `IsFolderSyncOn`.
- Residuals: a phone's call crosses two Mirror loops (about 2 ms more than a desk's); the relay thread blocks for a
  round trip to the box while it starts a phone GUI's stand-in (other phones' packets wait those milliseconds); GUI names
  stay unique per machine name, so a relay desk and its phones must have different names (a phone's is its device's).

### The phone: a desk in one process (2026-10-27)

The Android app (`Phone/`) is a remote desk whose Mirror and GUI share one process. Nothing in it is new to the box or the
relay: it dials a relay desk (see "Relay") exactly as a desk dials, and to the box it is one more GUI of that desk.
- **One process.** `PhoneView` starts the Remote end's loop (`MirrorRunner.RunRemote`, the code `Mirror.exe` runs on a
  desk, moved verbatim into a callable class) on a thread, with `Memory.IsInProcess = true`: every region (the copy of the
  server's arrays, the letterboxes, the GUI client's rings) is a plain zeroed block in process memory found by name, so
  `Context`, `SharedArray`, `LetterBox` and the sockets run unchanged, and no mapping, lock, `mlockall` or `/dev/shm`
  exists (Android has none). The GUI is the desk's: `ManualClient.Open` is answered `RemoteDesk` by the in-process Remote
  Mirror and opens a `RemoteClient`, and the widgets are the desk's over the same `WorkspaceContext`.
- **One view, one widget at a time** (a phone has no windows): the bar shows the clock and the link's latency (the desk's
  rule, `Widget.LatencyText`), a view picker names the principal, and a widget picker names the row-fed widgets (Orders, Positions, Instrument Headers, Risk Limits,
  Message Efficiency, Rate Limits; built by `Widgets.NewWidget`, the desk's table; named as the desk's Widgets menu names them,
  one list for both, `Widgets.s_widgetKinds`, since 2026-12-17), Send Order, and the Ladder, which picks its
  instrument as every ladder does (a picker in its header lists the primary client's instruments, refreshed when opened:
  `LadderWidget.FillInstrumentPicker`). A ladder also opens from Instrument Headers' menu (a long press is the phone's right-click; the ladder's own menu answers
  the Holding gesture too) and Send Order from either, as on a desk: `PhoneView` is the `IWidgetHost` (`AddToHost` finds the nearest host above a widget, a desk's
  Window or the phone's view), and the opened widget replaces the one shown. The phone's orders are a desk GUI's: the box
  cancels them when its session ends (the link silent 10 s). Charts, Fills and the Audit Trail tail synced files; the phone
  syncs none.
- **The view picker (2026-11-06)** lists "Server" (a server workspace: every order and position, the firm's limits) and, added
  when the picker opens, each strategy connected to the server: every named client in the copy's headers but the
  ServerStrategy and the GUIs (`ServerContext.GetClientName`, the transfer dialog's rule), by its short name. Why the copy and
  not a directory list as a desk's New Strategy Workspace uses: the phone syncs no folders. A pick closes the GUI's client
  and opens it again under the picked principal (`PhoneView.ChangeView`: the restart rebuild without the context renewal), so
  the box starts a stand-in under that strategy exactly as for a desk's strategy window, and the GUI's working orders under
  the old view are cancelled as when a window closes. The GUI number is per principal: the switch asks for its own number
  first. Accepted residuals: a strategy that leaves stays listed until the app restarts, and its pick says "connect failed:
  … Client not connected"; a rebuild after a server restart keeps the principal and fails the same way until that strategy
  reconnects (a desk window does the same); pick again.
- **The widget's title bar** (Positions' Resume/Pause All and total PnL) shows in a light strip under the green bar, on a
  desk title bar's background so its colours read as there; hidden for a widget with none.
- **Rotation** follows the phone (its auto-rotate setting): the activity handles orientation and size changes itself
  (`ConfigurationChanges`), so a turn only lays the view out again at the new size; the Mirror thread and the link carry on.
- **Connect off the UI thread.** The copy's header and the box's `AllocatedClientId` can take seconds over a mobile link,
  and Android stops an app whose UI thread blocks for 5 s. A server restart rebuilds the view as a desk Workspace does
  (`RemoteClient.IsSessionEnded`: renew the contexts, close the client, connect anew under the same GUI number).
- **Config built in** (2026-10-27): `Phone/MirrorConfig.json` is an Android asset of the APK, read at start, because every
  phone dials the one relay (the Threadripper, which is always on: `100.86.63.127:27794`) and Android gives a phone's owner
  no way into the app's folder without USB debugging. A phone is admitted by its Tailscale address in the THREADRIPPER
  template's `RelayIPWhitelist`, so a new phone needs no new APK, and a new relay address needs one for every phone, which
  the self-update delivers (see "Self-update"). `Data` (`DirectoriesRoot`) is under the app's external files folder.
  Why built in and not imported by hand (2026-12-22, the user): a phone's owner should never have to put in a config; the
  relay's Tailscale address in the public release is reachable only from inside the tailnet. A hand-imported config (an
  Import button over Android's file picker) was built that day and dropped.
- **Names.** `Platform.Name` is the device model (Android reports "localhost" as the machine name), so the phone's GUIs
  are `<principal>_GUI<n>@<model>` (`Client.GetGuiName`), unique beside the relay desk's own.
- **Pace.** The Mirror and client loops pass every 20 ms (a desk's 1 ms would drain the battery); rows still arrive every
  100 ms. ARM64 runs none of the x86 intrinsics: `X86BaseWrapper.Pause` spins instead (the x64 code is unchanged,
  benchmarked), and `ProcessId.IsAlive` answers for this process without the OS. `Application` registers only `ProcessExit`:
  the phone has no terminal, and its runtime refuses the SIGHUP and Ctrl+C hooks (`PlatformNotSupportedException`).
- **Backgrounding.** Android freezes a backgrounded app: its link falls silent, the relay closes the phone GUI's stand-in
  after 10 s (cancelling its orders, as any GUI's), and on resume the app redials and takes a fresh snapshot. No foreground
  service in this version.
- **Build.** `Publish\RiskDesk\Publish.ps1` publishes the Release `Staging\HFT.apk` (trimmed, 48 MB), its version code the
  build number; a phone installs the first by tapping the file and every later one from the GitHub release (see
  "Self-update"), once allowing "install unknown apps". A newer one installs over it because every build signs
  with this PC's Android debug key (lose it and phones must uninstall first). `dotnet build Phone\Phone.csproj -f
  net10.0-android` builds a Debug one for adb. Both need the Android workload and SDK; the project is not in
  `HFT.slnx`, so the desktop builds need neither. It references every library explicitly without the Android runtime
  identifiers (`HFT.targets` makes each an executable, which a self-contained app would otherwise rebuild per identifier).
  The APK runs on Mono, not NativeAOT; `Widget` is rooted for the grids' sorting as on a desk. A box deploy that changes
  any shared array needs a new APK (the layout hash refuses a mismatch, as a desk's does), which an app older than the
  relay takes itself.
- Not built: a settings page, folder sync, a foreground service, several widgets at once,
  an emulator path (a device over USB).

### Self-update (2026-12-22)

A desk or phone updates itself to the build of the end it connects to, from that build's GitHub release of HFT_releases
(`https://github.com/emilbigaj/HFT_releases/releases/download/build-<number>/<file>`, `AppBuild.ReleasesUrl`), so nobody
copies a new `HFT.apk` or exes by hand. **The rule:** a Remote compares its own build number with the number in the other
end's first packet (the box's Local Mirror for a desk and the relay; the relay for a phone). As new or newer: it runs as it
is, so a test build connects to an older box. Older: it takes exactly the other end's build. A build of 0 on either end (not
made by `Publish.ps1` or the box deploy) never updates and never makes another end update (`AppBuild.GetRequiredNumber`).
The layout check still decides whether two builds can share a copy: a newer build that changed a shared array cannot
connect to a box on the old one (`MirrorRunner.RunRemote` refuses), so testing a layout change needs the box, or a test
server, on that build. Why the other end's build and not the newest release: a release made before the box runs it would
otherwise strand every desk and phone that starts (user, 2026-12-22, after a first version that took the newest).
- **The build number** (`AppBuild.Number`): Unix time in minutes (about 29.9 million in 2026-12), so it rises with every
  build and fits an Android version code (at most 2.1 billion). One MSBuild property, `HftBuildNumber` (default 0 in
  `Directory.Build.props`), written into `Tools` as assembly metadata (kept by NativeAOT and by the Android trimmer,
  checked 2026-12-22), and the phone's `ApplicationVersion` and `ApplicationDisplayVersion` (1 when 0). Every Mirror
  console opens with it (`REMOTE MIRROR, build <number>`).
- **The wire:** `MirrorServerHeader.BuildNumber`, the Local end's `AppBuild.Number`, appended after `LayoutHash`. A Remote
  reads the header with `MirrorServerHeader.FromPacket`, which reads a shorter header from a Local end built before the
  field as build 0, so neither end needs a lockstep deploy for it. A relay's Local end sends the relay's own build, which
  already matches or exceeds the box's.
- **Publishing: every box deploy is a release.** `Publish\CME\PublishAndDeploy.ps1` picks the number, builds the box with
  it (`/p:HftBuildNumber`), and only once the box has the build (rsync and snapshot done) runs
  `Publish\RiskDesk\Publish.ps1 -BuildNumber <number> -Release` on this PC. That builds the desk exes and the APK with the
  same number and runs `gh release create build-<number>` in each of the two repos below, with `HFT.apk`, `Mirror.exe` and
  `Workspace.exe`, tagged at its `main`; the notes name the local commit and whether the tree had uncommitted changes, since a deploy may come
  before its commit is pushed. The box never talks to GitHub. A strategy solution deployed with the same script has no
  `Publish\RiskDesk` and releases nothing (its source goes to its private repo, see "Strategy source on GitHub"). A failed release does not undo the deploy: the script says so
  and prints the command to publish it again. It needs the GitHub CLI, signed in (`winget install GitHub.cli`,
  `gh auth login`). `Publish.ps1` alone picks its own number and, without `-Release`, sends nothing.
- **What the box reports** is the build of its running Local Mirror, which stays manual (swapping it drops every desk's
  link and cancels the orders placed from those screens). After a deploy it reports the old number until that Mirror is
  restarted, so desks and phones move only then.
- **A desk** (`MirrorUpdater`, run by `Start.bat` as `Mirror.exe --update` when this folder's Mirror is not running): dials
  the end `MirrorConfig.json` names, reads its first packet and, when this build is older, downloads that build's
  `Workspace.exe` then `Mirror.exe` beside the running ones (`.download`), then swaps them in by renaming each old exe to
  `.old` (Windows lets a running exe be renamed, not overwritten). `Mirror.exe` goes last because its number decides, so a
  swap that fails halfway is tried again at the next start. To the box this is a desk session that opens and closes within
  seconds, with no GUI and no order. It changes nothing, and the desk starts as it is, when no end answers within 10 s,
  when the build has no release (404), or when a download or swap fails. A running desk never updates mid-session: it moves
  at its next `Start.bat`, and the layout check stops it meanwhile if the layout changed. The `.old` files stay until the
  next update replaces them. Tested 2026-12-22 in a scratch harness (a fake Local end, a local HTTP server as GitHub):
  older takes the build, newer, equal, an old box's short header and build 0 run as they are, a missing release changes
  nothing, no answer starts after 10 s; and on the NativeAOT exe (the console line shows the stamped number).
- **What a desk update does not carry:** `Start.bat`, the configs, `Data`, the guide and Avalonia's three native libraries
  ship only in the package zip. An Avalonia upgrade that changes those libraries needs the new zip on every desk by hand.
- **The phone** (`PhoneUpdater.StartUpdate`, which `MirrorRunner.RunRemote` calls through `onOlderBuild` when the app is
  older than the relay): downloads that build's `HFT.apk` into the cache folder as `HFT-<number>.apk` (once per build, so
  an install put off is offered again at the next start without a second download; other builds' APKs are deleted then)
  and opens Android's install prompt through a `FileProvider` (`com.bigaj.hft.updates`, the cache folder only;
  `REQUEST_INSTALL_PACKAGES` in the manifest). The first time, Android asks the owner to allow installs from the app. The
  APK carries its config, so the tap is all the owner does. Installing ends the app, and with it the phone GUI's session, so
  its working orders are cancelled as on any close. A failure is written to the console and the app runs on. Accepted
  residual: the APK of the build now installed stays in the cache until the next update or until Android clears the cache.
- **Two repos (2027-01-01).** GitHub serves a private repo's release files only to a signed-in request, and the updaters have
  no login. So the builds come from a public repo that holds nothing else, `HFT_releases`, and the source repo, `HFT_csharp`,
  can be made private (the user's). Builds up to 29977349 ask `HFT_csharp`, so every release goes to both until each desk and
  phone has moved. One left behind after that gets a 404, runs as it is, and needs the new zip or APK by hand. A release that
  reached one repo only is finished by running `Publish.ps1` again with its number. What the public can read out of a
  build: `Mirror.exe` and `Workspace.exe` are native code; `HFT.apk` carries the shared libraries as .NET code, which can be
  decompiled, and the phone's config (accepted by the user).

### Strategy source on GitHub (2026-12-28)

Eight strategy folders each have their own private repo, `github.com/emilbigaj/PRODUCTION_<name>`: Dairy, Equity, Forex, Grains, Livestock,
Metals, Mock and Template (the user's choice; GROUPS, Ladder, Second and SpreadLadder have none). Source only: `.gitignore` leaves out build
output, `.vs` and the `.backup` copies. One repo per folder because different sessions work on and deploy them separately.
- **Every deploy records its source.** For a solution with a `.git` and no `Publish\RiskDesk`, `PublishAndDeploy.ps1` commits everything in
  the folder before the build, under the deploy's comment, so the commit is what was built; once the box has the build it tags the
  commit `build-<number>` and pushes both. HFT itself is never committed by the script.
- **Only ever to a private repo:** the script asks GitHub before each push (`gh repo view --json visibility`) and refuses anything but
  `PRIVATE`. A refused or failed push does not undo the deploy; it prints the command to push later. A failed build leaves a commit
  with no tag. `gh` must be on the PATH and signed in (`gh auth login`).
- **What a tag does not hold:** what it was built against in `PRODUCTION`: the HFT library, and `PRODUCTION.dll`, the code the strategies share, which is
  in no repository (2026-12-30).
- Verified 2026-12-28 on a clone with a local remote, the build, rsync and ssh faked: changed source, unchanged source (a tag only), a public
  repo (GitHub's own answer) and a signed-out `gh` (both refused, nothing pushed), a failed build (box not touched).

### Setting up a remote desk

- The usual way is the risk desk package above. By hand: ship the Build output folder (Mirror, Workspace and their libraries; Logging is not run there) with a `MirrorConfig.json`,
  and start `Mirror.exe` from that folder or with the file's absolute path:
  `{ "MirrorRole": "Remote", "ServerName": "<server leaf>", "ListenPort": 7400, "IPWhitelist": ["<CME box egress IP>"], "DirectoriesRoot": "Data" }`.
  Nothing lives outside that folder: `DirectoriesRoot` is relative to the executables, so no S: drive is needed. Keep the
  folder near the drive root: every name (folder included) must fit 256 characters, and the Mirror stops with a message
  naming the path that does not. A remote GUI's name also carries `@<machine>` (up to 15 characters on Windows).
  Workspace shortcut: `Workspace.exe -s <server leaf> -m Realtime [-c <strategy>] -d Data`.
- The CME box's config: `MirrorRole Local`, the same server name and mode, and each remote's address in
  `ConnectAddresses`. Whatever starts the Local Mirror (the C++ server's main) passes the file's absolute path, since its
  working directory may be anywhere. The CME deploy never ships a `MirrorConfig.json`; it would replace the box's.
- Reversed, when the networks make a desk dialling the box easier: the box's config has `"ListenPort": 7400,
  "IPWhitelist": ["<each risk desk's IP>"]` and no `ConnectAddresses`; each desk's has `"ConnectAddresses": ["<CME box
  IP>:7400"]` and no `ListenPort` or `IPWhitelist`. One box listener serves every desk (each link is its own session).
- A relay desk adds `"RelayListenPort": 27794, "RelayIPWhitelist": ["<each phone's tunnel address>"]` (the THREADRIPPER template,
  this PC's desk: Tailscale, the S22+ at 100.99.246.93); a phone's config is a desk's with `"ConnectAddresses":
  ["<relay desk's tunnel address>:27794"]` (the Threadripper is 100.86.63.127), and no folder sync.
- Over Tailscale (2026-10-28), instead of the TNS VPN that kept dropping: the CME box is the Tailscale machine `cme`,
  100.119.146.54, joined with `--accept-dns=false` (the box keeps its own DNS), key expiry off, started at boot; its
  service runs on cores 0-3 by itself, since isolcpus holds 4-31. The THREADRIPPER and Adrian templates dial
  `100.119.146.54:27793` (Adrian's desk listened before, the box dialling its public address); ARB and NewRelease still
  dial over the VPN (`10.172.13.228`). The box's listener admits each such desk by its Tailscale address in its
  `IPWhitelist` (the Threadripper's 100.86.63.127, Adrian's laptop's once it joins). Round trip from the Threadripper,
  idle: 221 ms direct over Tailscale, 270 ms over the VPN. Tailscale also encrypts the link, which the VPN path left as
  plain TCP.
- **Dialling in order of preference (2026-11-06).** `ConnectAddresses` is an ordered list: with no live link the dial thread
  tries each address in turn, every second, and keeps the first that answers; while a link is live it dials nothing; when
  the link dies the order starts again (`TcpLinkConnector.DialTcpLinks`). Until then every address got a link of its own,
  so two addresses could never be listed: each new link replaces the live one, closing the desk's stand-ins, and the box
  would cancel every remote order whenever either path reconnected. That is also why a recovered preferred address is not
  switched back to: the fallback is kept until it dies or the Remote restarts. The phone lists the Threadripper's relay
  port first and the box's port second, so the box does the extra work of a session of its own only while the Threadripper
  is down (the box's `IPWhitelist` lists each phone's Tailscale address); a desk may list Tailscale first and the VPN second
  the same way. On a fallback the phone's GUI client stays open (neither the server nor its own Remote Mirror changed), the
  box takes about ten seconds to close the relay's stand-in of the same name and start its own, and the orders the phone
  had working through the relay are cancelled, as they are whenever a session ends.
- A listening end accepts only `IPWhitelist`, each entry one address or a CIDR range (`"10.10.0.0/16"` admits 10.10.*.*, for desks whose VPN address changes; keep the range as small as the VPN pool) (`TcpLinkConnector.AcceptTcpLinks` closes any other connection at once; `MirrorConfig.ThrowIfInvalid` refuses to start a listener with the list empty). Why: on a Remote any new link replaces the live one, and the Local end then closes that desk's stand-ins, so the server cancels every remote order; an internet scanner touching the port would do that several times a day. Firewall the port to the same address too: links are still plain TCP, unauthenticated and
  unencrypted for now.

### Residuals

- An order that reached the exchange just as the link died works unseen until the link is declared dead (up to 10 s),
  when the Local end closes its ManualClient and the server cancels it; the snapshot then shows its real end (Canceled, or
  Filled). A shorter silence limit would shrink the window at the cost of dropping links on ordinary Wi-Fi hiccups.
- A remote GUI name (`@<machine>`) can only be taken by another Workspace on the same desk, which its own Remote refuses
  at once (`AlreadyConnected`); the next number is tried, as on the CME box. Within 3 s of a refused stand-in start the
  Local end repeats that refusal without asking the server again.
- Right after a reconnect, a GUI's calls are dropped until the Local end has started its stand-in again (milliseconds, or
  seconds while the server finishes the old cancels; `NotReady` is retried). The latency is the link's, so it reads healthy
  meanwhile. Machine-unique names (`@<machine>`) remove the lasting case, a CME-box Workspace taking the name.
- The latency includes each end's polling: the Remote Mirror's 1 ms sleeps and the Local end's pass, so it reads a little
  above the click's own path (a loopback smoke run showed 30 to 50 ms). On Windows a sleep lasts a 15.6 ms timer tick
  unless the process asks for 1 ms (`LowLatency.RaiseTimerResolution`, called at Mirror startup), and Windows 11 drops
  that request after about 4 s for a process with no visible window of its own (a hidden desk Mirror) unless the process
  also opts out of timer power throttling (`SetProcessInformation`, `PROCESS_POWER_THROTTLING_IGNORE_TIMER_RESOLUTION`).
  Measured 2026-10-22: `Sleep(1)` 1.99 ms, then 15.4 ms from 4 s on without the opt-out; about 2 ms for 20 s with it.
- A remote desk writes no audit and sends no alerts; its Audit Trail shows the box's files, copied by the folder sync. The audit is the stand-ins' on the CME
  box, and their rejects reach Telegram from the Local Mirror.
- `ManualClient.Open` on a remote desk first builds a plain ManualClient to hear `RemoteDesk`, which creates that GUI
  number's empty audit folder under the copy's root.
- Remote GUI names are unique per host name: two desks with the same machine name would share GUI names and ids.
- A remote GUI whose connect the Remote's own socket refuses after the CME box has answered (`DecideConnect`'s last checks:
  the same name reconnecting within the ~1 ms "Closing" window after a clean close, or an error building the socket's
  shared memory) stays in `_pendingClientIds`, because `ClientOpened` never fires: it is listed until the Remote restarts,
  so its stand-in on the CME box holds a client id meanwhile, and a retry under the same name waits 10 s for an answer the
  CME box does not send (it already serves that stand-in), gets `NotReady` and moves to the next number. Accepted
  (2026-10-12): no person reconnects within 1 ms and `ManualClient.Open` waits a second between tries, and a socket-build
  error means the desk's shared memory is failing anyway; nothing is sent wrongly. A GUI that dies while connecting is not
  this case: the Remote's listen thread opens its socket regardless (`OpenClient` needs nothing from the GUI) and
  `PollPids` then closes it as dead.
- Publishes have no minimum gap (declined 2026-10-12; superseded 2026-10-27 by the one 100 ms cadence, see "Rows down":
  the declined reasoning missed that each desk's pings added their own passes).
- The Local Mirror alerts every exception its loop catches, unthrottled: one that recurs every pass (1 ms) floods
  Telegram, and a name that does not fit 256 characters under the Local root alerts once per `GuiList` (each second).
- Links are not encrypted or authenticated yet.
- **Simulation, by design:** an algo restarted under the same name within one simulation run fails to start, because it
  deletes its audit files before connecting and that run's Logging still holds today's file open (`Persistance` keeps the
  tap). Algo audit files are never shared between runs and never multiplied. A GUI (`ManualClient`) never touches audit
  files, so GUIs restart freely within a run, and the mirror recreates a remote GUI's stand-in after a link drop; a GUI's
  file for one date is not cleared between runs that simulate that date. Realtime never deletes audit files.

## A flat position with no quote is worth zero, not NaN (2026-11-12)

`Position.Profit` had a branch per case: with a quote it marked the position at the mid, without one it returned `Total`
and `Floating` as `NaN`. `Context.TryGetQuote` is false whenever the instrument is not `Open` or either side is empty, so
every closed instrument took the second branch — including one the client is flat in, where there is nothing to revalue
and the honest answer is zero. One NaN row then poisoned the positions widget's total, so the desk read "PnL: NaN"
overnight because two single-stock futures it holds nothing in were shut.

The two branches differed only in the mid price, and `GetProfit` already answers `quantity == 0 ? 0` before it looks at
either price, so one path does both jobs: take the mid if there is a quote and `NaN` if there is not, and let `GetProfit`
decide. Flat and closed is now `0` with `Total` equal to `Realized`; holding and closed is still `NaN`, which is correct —
that position genuinely cannot be marked. Marking a held position at its last known price instead is a separate decision
and has not been taken. The `IsEmpty()` branch above (a position row never written) still returns `NaN` and has the same
flaw; it was left alone because nothing was seen taking it.

## Every profit figure is USD (2026-11-12)

`Instrument.GetProfit` was `(sell − buy) × Multiplier × quantity`, and a contract's multiplier is in the currency that
contract quotes in. Nothing converted, so a yen contract's P&L was shown and banked in yen and a grain's in cents, and a
desk total added them to a dollar figure as if they were dollars. In the Databento catalog, which every Scenario reads,
the Nikkei and TOPIX are `JPY` (NIY, MNI, TPY), and there are `EUR` (ECF), `CNH`, `NOK` (ENK) and `SEK` (ESK) products.
One tick of NIY is 5 × ¥500 = ¥2 500, which at 158.86 ¥/$ is $15.74 and read as 2 500; beside one tick of the dollar
Nikkei MNK at $2.50, the positions total read 2 502.50 where the truth is $18.24.

**The grains are a catalog bug, not a code one, and are not fixed by this.** ZC, ZS, ZW, ZL, MZC, MZL, MZS, MZW and HRS
are quoted in cents a bushel — ZC's tick of 0.25 is a quarter of a cent — so their P&L has always been cents displayed as
dollars, 100× too big. The Refinitiv catalog at `Z:\InstrumentDetails` labels them `USc` correctly; the Databento catalog
the simulator actually reads labels them `USD`. The two disagree, and until the Databento import writes `USc` the grains
are untouched by this work: `USD` has rate 1.0, so they compute exactly what they computed before. No regression, no fix.
(Superseded 2026-12-04: profit is now valued by `PointValue`; see "Profit is valued by PointValue".)

The header carries the **currency**, which is a fact about the contract and never changes; a separate shared array carries
the **rate**, which is volatile. That split is the whole design: one write to a rate row revalues every instrument in that
currency, where a rate in the header would mean restamping every header. `InstrumentHeader` gains `Currency` (one byte) at
offset 72 of its fixed 128, so no existing offset moves and no overlay changes size (since 2026-12-04 it is at offset 8,
beside the other one-byte fields; see "Profit is valued by PointValue"). `<server>/ExchangeRates` is a
`SharedArray<double>` of `Currencies.s_capacity` = 32 rows indexed by the enum value, created last so no array id moves —
sized by a constant rather than the enum's count so that adding a currency later does not change the Mirror's layout hash
and force every desk to reinstall the same day. The Mirror needs nothing new: `PublishRows` walks every array by id and
byte-diffs it, and `RewriteNames` touches only `SharedArray<SocketHeader>`.

**Fourteen currencies, and the array is 32 rows (2026-11-12).** `Currency` gains `GBP` 7, `CHF` 8, `CAD` 9, `AUD` 10,
`NZD` 11, `MXN` 12 and `ZAR` 13, appended with nothing renumbered. The names are the ISO codes exactly as CME's security
definition spells them in tag 15, because that tag is what the C++ server reads to stamp the header. CME asked for them:
it had been keeping about 218 served futures out of trading because their currency had no name — GBP 88, CHF 39, CAD 33,
MXN 25, NZD 14, AUD 14, ZAR 5. The capacity goes from 16 to 32 at the same time: fourteen values would still fit in 16
but leave room for only two more, where 32 leaves eighteen, so the next currency needs no layout change. This is the
C++ side's change (its patch log, 2026-11-12) and C# carries the same names, numbers and capacity because the header
byte and the rate array both cross the Mirror. `<server>/ExchangeRates` is 4096 bytes rather than 2048, so the layout
hash moves again — which costs nothing here, since the currency work itself had not been deployed yet and one deploy
covers both. A server that already holds a 16-row region must have it deleted while stopped: `CreateOrOpenShared`
refuses a region of another length. A mixed-currency spread needs no rule of its own — NKD–NIY is tag 15 `USD` with one
USD leg and one JPY leg, and since a fill posts under its own leg's `InstrumentId`, `Server.OnFill` already takes that
leg's `UsdPointValue`.

`Instrument.UsdPointValue` (named `UsdMultiplier` before 2026-12-04) is `PointValue` times its currency's row, read live
and never cached, because a GUI open for a
week must see a new rate; `GetValue` goes through it, so `GetProfit` and every caller convert without knowing it. The
instrument is handed its rate entry at construction, as it already is its header entry — `Data` cannot reference
`Provider`, and it is one load with no lookup on a path that runs per fill. `PositionHeader.OnFill` takes the converted
point value, so `RealizedProfit` banks in dollars at the rate that applied when it was earned and never moves again, which
is what the clearer does when it sweeps the day's yen; floating P&L revalues at the current rate, because it should.
`Currency.USD = 0` is deliberate: an unstamped header reads dollars, exactly what every header meant before.

Rates load once, in `ServerContext`'s write-mode constructor beside the CoreGroups. `USD` 1.0 and `USc` 0.01 are seeded in
code — they are conversions, not quotes, nothing fetches them, and a box trading only USD products then needs no files at
all; a file still wins if present. Then every `<server>/ExchangeRates/<currency>.exchangerate` present is read, last line
first, as `.risklimit` is. Only the files present: a box that trades no yen needs no yen file. The filename is the
currency through `Currencies.FromString`, which throws on an unknown name, so a typo'd `JYP.exchangerate` fails loudly
rather than being skipped. `UsdRate` is dollars for one unit of the currency — the reciprocal of a 158.86 ¥/$ quote, not
the quote; CME's 6J future quotes exactly that number if a live source is ever wanted.

`ThrowIfExchangeRateIsNotValid` has two cold call sites and none on the read path, because the rate is written once at
startup and cannot change during the run: the load above, and `AllocateInstrument`, which refuses an instrument whose
currency has no rate rather than pricing it at zero. The test is `!(usdRate > 0)`, not `usdRate <= 0`, because every
comparison against NaN is false and the `<= 0` form would let a missing rate straight through; NaN means the file is empty
and 0 means nothing ever wrote the row, and one test catches both. In `AllocateInstrument` it sits above
`AcquireLock()`, beside the `InstrumentIds.IsFull` throw: a throw past the lock would leave the `ServerHeader` row
mid-write forever. Nothing checks on the hot path — in `Server.OnFill` the `UsdPointValue` expression is evaluated between
`AcquireLock()` on two position rows and their release, where a throw would brick both rows for every reader.

Hot path: one extra 8-byte load and one multiply per profit figure, no allocation. Risk limits are quantity-only, so no
rate can affect an order decision — a wrong rate misprices a display or a record, never a trade. Prices stay in the
contract's own quote (¥50 000 for the Nikkei), which is correct and untouched. Residuals: a replay values its yen at the
file's newest rate, not its own date's, because the load is `ReadLastLine`; and nothing writes `InstrumentHeader.Currency`
on the C++ side yet, so a C++-fed server prices every instrument as USD until it does (see
`cpp_alignment_report_2026-11-12_currency.md`).

## The instrument header carries its fees (2026-11-17)

(Superseded 2026-12-04: the header carries three fees, `ExchangeMakerFee` @84, `ExchangeTakerFee` @92 and `ClearingFee`
@100, in dollars, filled from the server's fees files and taken out of profit at each fill; see "Fees".)

`InstrumentHeader` gains `ExchangeFee` at offset 73 and `ClearingFee` at offset 81, both `double`, both the cost of one
contract in the header's own `Currency`. They go where `Currency` left off inside the fixed 128 bytes, so the struct is
still 128, `FutureHeader` still 145 with `MaturityDate` at 136, `ForexHeader` 136 and `LeggedHeader` 192. Nothing moves,
no overlay resizes, no array's `TypeSize` changes, and so **`GetLayoutHash()` is unchanged** — this one needs no
simultaneous Mirror deploy, unlike the currency byte that preceded it.

They sit at 73 and 81 rather than padded to 80 and 88. `Pack = 1` already declares the struct byte-packed, and seven
named filler fields would buy alignment for a value no hot path reads; the cost is that both ends must agree on the odd
offsets, which is what the `static_assert`s in the C++ port are for. Zero is the unstamped sentinel, as `USD = 0` is for
the currency, so a server that never writes them reads as "no fee known" rather than as free — which also means the
writer must zero the header struct before filling it (see `cpp_alignment_report_2026-10-12.md` P49).

**Nothing writes or reads them yet.** The catalog has no fee field, `InstrumentDetails` does not carry one, and no P&L
figure is netted of fees. The fields are the layout half of that work, landed first and on their own so the two ends
cannot drift once the writer exists.

## TickHistoryWriter crash safety (day-boundary resume only)

A `TickHistoryWriter` may only be stopped at a day boundary and resumed on a later day. **Stop/resume
within the same day is not safe**: same-day continuation appends into the last day's block by
overwriting the footer and trailing snapshot with update frames, and the first zstd flush destroys
the recovery point mid-frame.

Day-boundary resume, by contrast, is corruption-proof — including power loss — because every write
of the resume rollover lands on bytes that are already identical or equivalent on disk:

- **Previous day header rewrite** is byte-identical: its `PositionOfTomorrow` is set to the value it
  already has (no compression stream exists at resume, so no empty zstd frame shifts the position —
  that ~13-byte shift was the original corruption mechanism).
- **New day header over the footer** differs in one field (`ExchangeTimestamp`), a single-sector write;
  either version resumes correctly.
- **The rollover snapshot overwrites the trailing snapshot byte-identically**, so torn pages splice
  identical bytes into identical bytes. Identity holds because the encoded record is the same (same
  book, same delta baseline, and timestamps encode as zero deltas — `WriteSnapshot` stamps the exact
  timestamp it deltas against), and the compression is the same (fresh stream, same dictionary and
  level, and the load-bearing `Flush()` after `WriteSnapshot` closes the block at the same input
  boundary `Dispose` does). The frames diverge only at the old 3-byte end-of-frame marker, past the
  one record resume ever decodes.

Preconditions for the byte-identity — changing any of these silently reopens a torn-page window
under power loss: same ZstdSharp version and dictionary across sessions, same compression level, the
snapshot written as a single `Write`, no zstd checksum flag, and the `Flush()` directly after
`WriteSnapshot` in `WriteTomorrowHeader`.

Each day header's `PriorityId` is the MBO delta base the reader decodes that day from, and the writer
sets it: `WriteTomorrowHeader` writes one past the highest `Add` id written (`_nextPriorityId`), not the
id of the last order written. The footer is the last day header, so it carries the next id to issue, and
a converter resuming a file seeds its counter from it; a fresh file's footer is 0, so the first order is
id 0. `SetHeaders` restores `_nextPriorityId` from the footer, so the resume rollover rewrites the header
and snapshot from the same base: byte identity holds only while that restore sits directly after the
footer `Navigate`.

## Finding a tick file's end (2027-01-02)

A tick file is a chain of days: each day's header names the next one's place. Finding the footer, the last header, meant reading
every day's header from the start. On a hard disk that was most of Databento's daily update for ZC and CL, and it made a full
rebuild crawl.

`TickHistory.Navigate` to the end now looks for the footer from the file's end (`TryFindFooter`): the last 64 KB, then 512 KB,
4 MB and 32 MB. The footer is the last header there, one that holds its own position and no next day's.

- **When it is trusted:** only when the file's creation time is the footer's time. The writer's close sets that as its last
  step, so a file killed while writing, a take-back cut short and a file copied without its times do not match; those are walked
  from the start, as before. A copy should keep the creation time, or its end is only found the slow way.
- **`RestoreEnd` sets the creation time first**, then writes the old footer, then cuts. Killed between any two, the time does not
  match the last header, and the walk ends at the right footer. A library from before this change must not take back a file that
  this one then opens: killed between its steps, it leaves an end this search would trust.
- **Measured** on a hard disk, every file of a product one after the other: ZC 203 files 219.7 s before and 9.5 s now, CL 1,150
  files 546.2 and 32.3, LE 171 files 182.3 and 10.3. 3,859 ends compared with the walk's, all the same.
- **Tested:** three products' full history built again by the converter, 247 files byte-identical; 15 real files of 37 to 586 days,
  a day added and taken back, the last three days added one a session and the expired ones closed, the same bytes as before the
  change at every step; a take-back of one and of two days killed after each of its steps, then a day written and read back.

## Broken tick data (2027-01-01)

A tick file that is wrong is fixed where it is made and refused where it is read; nothing steps around it quietly (the
user's). A good file never breaks three rules:

1. **Exchange time never goes back.** `TickHistoryWriter.EnsureHeader`, which every write passes, throws before the first
   byte of such a message is written. `TickHistory.MoveNext` throws on reading one: a file stores each time as the step
   from the one before, so a step below zero is out of order, whatever the message holds. Equal times are fine.
2. **Every order message fits the book:** no level goes negative, no unknown action, no more far prices than the list
   holds.
3. **The book is never crossed while the market is open.** The exchange matches such orders at once, so a book that stays
   crossed holds orders that were not there. It is judged only once exchange time has moved past both the last event and
   the last trading status: an event is every message with its time, and an opening uncrosses the book in messages with
   the opening's own time.

`Data.RecordedMarket` holds rules 2 and 3 over one contract's full-depth book, its 64-tick book and its recorded status.
The simulator plays every recorded order message through it (`InstrumentSimulator._recordedMarket`), and
`TickHistoryCheck.ThrowIfBroken` plays a written file through it, so what passes in one passes in the other. A converter
runs the check on each day it has written, before that day counts as done; a new data source's files go through it once.
All three rules throw `InvalidDataException`, naming the contract or the file, the time and what to do.

- **A broken file ends a backtest where it is broken.** The thread that reads a file runs ahead of the clock, so it hands
  the exception to its file queue (`TickQueue.Fail`). The clock thread replays every event before it, then gets the
  exception once, and the run ends as for any message that fails (Simulator/spec.txt): the alert, the exception on the
  console (`Scenario.Start`, backtests only) and exit code 1. What the run did until then is kept. Before, an exception on
  a reading thread killed the process at once.
- **Each reader has its own decompressor** (`TickHistory.NewDecompressor`). It holds the place inside the block being read, so when
  a `TickHistory` shared one among its readers, a reader opened after another was closed half-way, or beside another, failed
  with "Data corruption detected" on a sound file. Opening a file takes about 0.53 ms, before 0.76.
- **A day can be taken back.** `TickHistory.GetEnd`, called before the day's writer opens the file, keeps where the footer
  stands and every byte from there on; `TickHistory.RestoreEnd` puts them back and cuts the file behind them. The file is
  then byte for byte the one of before, and a file that was new is deleted. The footer is kept whole, not only its header,
  because the writer goes over the old 3-byte end-of-frame marker too (see "TickHistoryWriter crash safety"). Tested on the
  Databento converter: 269 files written on three days (a weekday, a Sunday and 2026-07-30), all taken back byte for byte,
  and the same day run again gave the same files.
- **What it found, and no false alarm.** Over 927 random futures and spreads from 2024-09 to 2026-07-29, 902 are sound, 23
  hold an order from just before a midnight behind that midnight's book, and 2 were crossed on 2025-11-28 by orders that
  were no longer there (the vendor restarted during CME's outage). On 2026-07-30 the vendor sent, at midnight, the book of
  14:29:23 UTC of the day before, and restarted 2.3 ms later: 353,877 false orders in 3,950 contracts. In busy contracts they
  went at the first trade; in quiet ones they stayed (45 of 1,206 contracts followed still held them on 2026-12-28). In a
  backtest MNK and MNI went silent there: the server's book refused the message that went back in time but still passed on
  its trade, so the strategy's book was off by those lots from then on. The converter's rules against all of this are in
  the Databento project's spec.md; with them, no file of the days above breaks a rule.
- **Not judged:** a source with no recorded trading status (rule 3 needs it: pass null to the check). Stocks are untested;
  options were tested on one day (269 contracts, sound).
- **Left as it is:** on 2026-07-30, from the vendor's restart to a contract's first trade, the book is a best guess, because
  the vendor lost those orders.
- **Cost.** The book step of a recorded order message takes 42.1 ns instead of 38.0, no allocation; a whole backtest takes
  no longer (soybeans, four days: 10.7 to 11.7 s, before 12.1 to 12.3 s). Files in order come out of the writer with the
  same bytes as before (243 files compared).
- **When it goes live.** Files made before the converter had these rules break them: about a third of all contracts, nearly
  all on 2026-07-30. PRODUCTION gets this library only once the rebuilt files are in place.

## Markouts (2026-11-20)

A markout is the best bid and ask, and the strategy's fair value, at a moment measured from a fill: just before it, at
it, and some time after it. It shows what we thought the fill was worth while we could still act, what the fill itself
told us, and how the market moved once we had traded. Markouts are recorded client side, per strategy, for algo fills
only; a manual fill or a position transfer has none.

**Who records.** Every strategy, for every position: the first time `Strategy.GetPosition` returns a position it makes
that position's recorder (`NewMarkouts`, protected and virtual) and keeps it in `MarkoutsByPosition`, keyed by the
`Position` object, of which a context has one per instrument. `GetMarkouts(position)` returns it, to subscribe to its
events and to set its `FairValuePrice`. The markout durations are the strategy's `MarkoutDurations`: -20 µs, 0, 100 ms,
1 s, 10 s, 1 min, 5 min, 10 min and 15 min, unless the strategy sets its own, strictly ascending, before its first
`GetPosition`. A negative duration is before the fill. 20 µs is our tick-to-execution time at CME, so the book 20 µs
before a fill is the last one a cancel or a wider quote could still have answered. There is no switch to turn recording off:
every backtest writes `.markout` files, and against a Logging older than `FileType.Markout` each position logs one
"Invalid FileType extension" error there and no file is written. `Strategy.Markouts` subscribes to the
position's fills and the instrument's book. It is hot path, feed thread only, and allocates nothing after construction.

**What it costs** (measured 2026-11-20 inside a two-day backtest of five instruments, 58.5 million book updates and
11,202 fills, with a timestamp either side of each call and the timer's own 20 ns taken off): a book update with
nothing pending about 4 to 7 ns (92.5% of updates); with fills pending and no duration due about 18 ns (7.4%); an update
that writes records about 280 to 340 ns, 1.55 records on average (0.06%); a fill about 140 to 160 ns. Averaged over
every book update: 5 to 8 ns. Allocated: 0 bytes over 58.6 million calls. In a tight loop on the same objects, with
warm caches, the three paths are 4.4, 12.7 and 5.7 to 7.4 ns per record; the difference to the figures in the run is
memory the recorder had not touched for a while.

**What it costs now (2026-11-23).** Every book update reads the quote and compares it with the last one remembered
(a change is stored: 16 bytes and a time), then makes one compare against the earliest moment any pending observation
falls. That compare replaced a walk over every duration's first waiting fill, which with nine durations and a
15-minute one made nearly every update of a trading strategy the dear kind. In a tight loop on a simulation's own NQ
recorder, with warm caches: 4.0 ns an update, against the old code's 2.3 ns with nothing pending and 6.3 to 7.7 ns
with fills pending. Inside the run, where the recorder's memory is cold, the old and the new path were timed in
alternate calls of the same run, because the machine was at 100% CPU from other work and no two runs agreed: 24 to
29 ns new, against 7 to 9 ns (old, nothing pending) and 57 to 59 ns (old, fills pending); in a second pair of runs
under heavier load 45 ns against 29 and 87. So an update costs roughly 15 to 20 ns more than the old code's cheapest
path and about half its pending path, on a loaded machine; on a quiet one the old paths were 4 to 7 and 18 ns, and
the new figure has not been taken there. Setting a fair value that differs from the last: 13 to 20 ns in the run. A
fill: 210 to 330 ns. An update that writes records: 360 to 550 ns for 1.6 records. Nothing allocates after
construction; each recorder holds two histories of 4,096 values (96 KB for the quote, 64 KB for the fair value).

**The clock is the book's.** There are no timers. On each `MarketByPriceChanged` (once per read pass), every pending
fill whose exchange time plus a markout duration is strictly before the book's `ExchangeTimestamp` gets one record,
carrying the quote and the fair value that stood at that moment. Simulation and live therefore run the same code. The
quote is the instrument's raw quote (`Instrument.TryGetQuote`), NaN while the instrument is not open or a side is empty.

**It answers from what it remembers (2026-11-23).** A fill reaches us after the exchange made it, so the moments
20 µs before it and at it are already past when it arrives, and so is any duration shorter than the delay. The recorder
therefore keeps two histories (`MarkoutHistory<TValue>`, 4,096 values each, the oldest overwritten): the quote, added
on a book update that changed its prices and stamped with the book's exchange time; and the strategy's fair value, added
when the strategy sets a different one. "What stood at a moment" is the newest value in a history stamped at or before
it. A moment further back than a history reaches has no value, and the record carries NaN for it. One rule covers every
duration: for a long one the answer is simply the last quote before the update that passed it, which is what the first
version kept as its one "previous quote". Worked example: a fill made at 10:00:00.000100 reaches us 150 µs later; the
book changed at .000050 (99.75 bid, 100.25 offered) and at .000100, by the trade that filled us (99.50 bid, 100.00
offered). The -20 µs record asks for .000080 and gets 99.75 / 100.25; the 0 record asks for .000100 and gets
99.50 / 100.00. So 0 means every event stamped at or before the fill's time, the fill's own trade included, and -20 µs
is the book before it. Tested 2026-11-23 in a scratch simulation whose test strategy logged every quote, fair value and
fill: with fills handed to the recorder 50 book updates late, all 12,741 records of five instruments matched a
brute-force reading of this rule, looking back up to 56 book updates.

**The fair value is the strategy's (2026-11-23).** The strategy sets `GetMarkouts(position).FairValuePrice` whenever
its fair value of that instrument changes; a strategy that never sets it gets NaN in every record. It is a value the
strategy pushes, not one the recorder asks for when it writes, because the records for -20 µs and 0 are both written
at the same instant, after the fill has arrived: asked then, the strategy would give the same fair value for both, and
it would be the one from after the fill. Each value is stamped with the later of two exchange times: the client's
(`Client.ExchangeTimestamp`, the last message it read from any instrument) and this instrument's book's. The client's
dates a fair value that moved because another instrument ticked; the book's stops a fair value worked out from this
instrument's newest update being dated before that update when a slower instrument was read after it in the same pass,
which would put the fill's own trade into the record from before the fill.

**One record per fill per markout duration.** `Markout` (49 bytes, `Execution/Markout.cs`) carries `MarkoutId`,
`ExchangeTimestamp`, `BidPrice`, `AskPrice`, `FairValuePrice`, `MarkoutDuration` and `MarkoutTag`. `MarkoutId` is the
fill's `FillId` and `ExchangeTimestamp` the fill's exchange time; the pair names the fill in the strategy's
`Fills/<symbol>.fill`, and is the key because an id alone can repeat (the simulator's counter restarts at 0 each run,
and a realtime fill file is never wiped). The record carries no fill facts and no instrument (2026-11-23): the price,
side, quantity and type are read from the fill, and the instrument is the symbol of the folder the record's file sits
in, because an `InstrumentId` is a different number after a weekend and a symbol is not. This goes back on the
2026-11-20 decision to copy four fill facts into every record so that the file stood alone; that was made because the
strategy's `.fill` file is incomplete in a fast backtest (see "Logging's file writes"), and it still is: until Logging
is changed, a backtest's table shows only the fills that reached the fill file, and says how many did not. A record is
written as soon as its duration passes, so a fill that never reaches a duration has no record for it.

**The tag is the strategy's.** `Markouts.Markout` (`MarkoutHandler(in Fill, ref Markout)`) is raised once per algo fill,
before any observation. The strategy edits the markout there, typically setting `MarkoutTag` (None, Exit, Entry); every
record of that fill carries what it set. The handler runs on the feed thread inside the fill, so it follows the hot-path
rules. With no handler the tag is None.

**Where it is written.** `<strategy>/Markouts/<instrument.Symbol>/<date>.markout`, through one `Series<Markout>` per
position to Logging (`FileType.Markout`), one JSON line per record. The date is the UTC date when `NewMarkouts` is
called, as every dated file's is. A simulation wipes the folder at start with the strategy's other folders (`Strategy.InitDirectories`, which
now looks into subfolders).

**The GUI.** `MarkoutsWidget` reads every symbol's `.markout` files and shows one instrument at a time, or every
instrument of one root together (see "A root in the Instrument box" below), or every instrument under "All" (2026-12-17,
the user: "be able to select All includes all instruments to the strategy"; before, no "All", because ticks of different
products do not add up). "All" is the box's first choice and a new widget's selection. Under it USD is exact, each fill
converted with its own instrument's multiplier, and Ticks averages each fill's markout in its own instrument's ticks, so
read USD when the products differ. For that selection it totals by group and markout duration.
Each row shows fills, quantity, Ticks (the quantity-weighted average markout, per contract), USD (the same average in
dollars, see "USD per contract" below), T-test, Samples and R2 (see "R2" below). Ticks Total and USD Total, the sums the
two are averaged from, are hidden by default. Mean and StdDev are quantity-weighted too and hidden by default: Mean is Ticks, and StdDev is
`sqrt(n / (n - 1) * sum(q (x - Ticks)²) / sum(q))` over the n fills, the sample standard deviation when every fill is
one lot. Groups are All, Day, TimeOfDay (hour of day across all days), Side, FillType, Tag and Fill (every fill on
its own, see below), in UTC from the
fill's exchange time; the Duration box narrows to one markout duration, and it and the Duration column write a
duration short (-20µs, 0, 100ms, 1s, 5m). Tick size and USD multiplier come from the
instrument the context lists now. New lines add to the rows in place; only a change of selection totals again from the
start. A one-second timer picks up symbol folders that Logging creates after the widget opened.

**Joined to the fill (2026-11-23).** For each symbol folder under `Markouts` the widget also reads that symbol's
`Fills/<symbol>.fill`, and joins a markout to its fill by symbol, `MarkoutId` and `ExchangeTimestamp`. The fill gives
the price, side, quantity and fill type; the instrument is the one the context lists under that symbol. A markout
whose fill line has not been read waits, and joins its row when the line arrives: live, the first records of a fill
are written within moments of it and usually reach the widget before Logging's fill line does. The fills still
waiting are counted beside the selectors ("37 fills unmatched"), so a fill file that has lost lines shows instead of
quietly thinning the table. Tested 2026-11-23 off-screen on the real widget against a scratch simulation (11 checks):
every row of every choice below equals the figure worked out from the two files, 894 fills and 8,036 records.

**What a row measures: Value against a reference (2026-11-23).** Two boxes choose it, and every row is
`fill sign * (value at the row's duration - reference)`, positive when in the fill's favour. Value is Mid (of the best
bid and ask), FairValue (the strategy's), SameBest (the best price on the fill's own side: the bid for a buy, the ask
for a sell) or FarBest (the best on the other side: the ask for a buy). Against FillPrice, SameBest at -20 µs says
whether we were the best price when the fill was decided, and at 0 whether that price survived the fill. Against is
FillPrice, or FairValueAtFill: the fair value in the fill's own
record at duration 0, so a fill with no such record waits like one with no fill line. Mid against FillPrice is the
markout of the first version. Read down the durations of one group. Worked example, a buy of 1 at 100.00, tick 0.25,
fair value 100.50 at -20 µs, 99.75 at 0 and at 100 ms, 99.50 at 1 s:

| Duration | FairValue against FillPrice | FairValue against FairValueAtFill |
|---|---|---|
| -20µs | +2 | +3 |
| 0 | -1 | 0 |
| 100ms | -1 | 0 |
| 1s | -2 | -1 |

We believed the fill was worth +2 ticks while we could still act; the fill's own event took 3 of them; the fair value
then drifted one more against us. Three patterns answer "widen, or is the fair value wrong": positive at -20 µs and
negative at 0 against FillPrice means the fill itself is the bad news, so widen, or cancel inside 20 µs; fine at 0
and falling at the later durations against FairValueAtFill means the fair value is late; negative already at -20 µs
means we were quoting through our own fair value, a stale quote.

**The table's order (2026-11-23).** Grouped by Day the table has the newest day at the top, each day's markout
durations shortest first; a day that arrives while the widget is open goes to the top. Grouped by Fill it is the same
with fills for days. Every other grouping stays in
order (00:00 first, Buy before Sell). It is a sort on the grid, set when the grouping becomes Day or Fill and cleared
when it becomes anything else (`OnGroupingSelectionChanged`: Group descending, then Duration ascending), so the two headers
show their arrows and a click on any header sorts by that column instead, until the grouping changes. The rows behind
the grid keep the oldest day first, which is the order the histogram draws: time runs left to right there. The sort is
not saved with the workspace; a widget reopens in its grouping's default order. Rows that tie in the sort keep the
rows' own order, durations shortest first. That needed a fix (2026-11-23): a click on a header leaves the table
sorted by that column alone, and the grid places a row that arrives later by a binary search that stops at the first
row it ties with, so under a sort by Group alone a day's durations came out as 100ms, 0, 5m, 1m, ... with -20µs last.
Whenever a batch of lines makes a new row the widget now has the grid sort afresh, which is a stable sort over the
rows in their own order.

**Every fill on its own (2026-11-25).** Group by Fill gives one row per fill and markout duration, so each row is that
fill's own markout: Fills is 1, Quantity its quantity, Ticks and USD its own, T-test empty (one sample). The Group
column names the fill: exchange time, side, price and fill type, for example
`2025-11-26 23:54:20.783_570_909 Buy 25332 Maker`. The time comes first so the rows sort in time order. The name
carries no fill id (the user's choice, 2026-11-25), so fills of one instant, side, price and type share a row: Fills
counts them, Quantity is their total, and Ticks and USD are what each has per contract, as they share a price and a
quote. A sweep that fills several orders in one exchange event does this: in the test 79 of 1,048 fills shared a row
with another, 1,006 rows for 1,048 fills at one duration. The table opens newest fill first,
like Day. To read one row per fill pick one duration in the Duration box; a click on USD then puts the worst fill at
the top. A fill with no quote at a duration still has its row there, with Fills 0. The histogram draws a bar per fill,
oldest on the left, and reads the hovered fill out in its header. A fill that is not in the strategy's fill file has
no row; it is in the "fills unmatched" count.

**How the rows reach the grid (2026-11-25).** The rows are a plain list in their own order. A batch of lines adds its
new rows, sorts the list and has the grid sort afresh, once; the grid is not told of each row. Telling it row by row
cost about 65 µs a row: 87,466 rows (9,869 fills at nine durations) took 5.7 s to show and now take 0.7 s; 9,869 rows
took 1.1 s and now take under 0.1 s. A hidden histogram draws nothing: Avalonia calls a hidden control's `Render`
once it has been shown and its rows change, and with thousands of groups that took about 0.25 s per batch of lines,
on the UI thread. What is left grows with the rows on show: each batch of lines that makes a row has the grid sort
them all again, about 0.2 to 0.3 s at 87,000 rows; and the histogram, while it is the view on show, takes about 0.25 s
to redraw at 10,000 fills (it measures every group's name to see which fit). Both were timed on a machine busy with
other simulations. Tested 2026-11-25 off-screen on the real widget against a scratch simulation, 14 checks: every
row has the figures of the fills it names, worked out from the two files; the rows add up to the All group at each
duration; newest fill first, and again after a click elsewhere and a change of grouping; two fills of one instant,
side, price and type share a row; a fill arriving live goes to the top and leaves a scrolled table where it was; the
grouping is saved and restored. The
2026-11-23 harness for the other groupings prints the same lines on the old and the new code.

**A root in the Instrument box (2026-11-25).** The Instrument box offers each root beside its contracts, in order:
`NQ`, then `NQ Dec25` and `NQ Mar26`. A root selects every instrument whose `Instrument.Root` equals it and the rows
total their fills together; a contract selects itself, as before. It is one condition in `AddToGroups` (the
instrument's short symbol or its root equals the choice) and the root joining the box's choices in `AddMarkouts`; no
new box and no new state. Each fill is still converted with its own instrument's tick size and USD multiplier, so USD
is exact for any mix. Ticks is the quantity-weighted average of each fill's markout in its own instrument's ticks: the
outrights of one root share a tick, so it reads as before; a spread on the root is included too (its root is the
same) and may tick finer, and then Ticks mixes two tick sizes and USD is the figure to read. A bucket of time counts
once in Samples even when two contracts filled in it, since they share one price move. Worked example from the test,
at -20 µs: NQ Dec25 920 fills, quantity 1,020, 1.174 ticks, USD Total 5,985.00; NQ Mar26 195 fills, quantity 244, 4.477
ticks, USD Total 5,462.50; root NQ 1,115 fills, quantity 1,264, 1.811 ticks, USD Total 11,447.50 (the USD column, per
contract since 2026-11-30, reads 5.868, 22.387 and 9.057). At 15 m the two have 3 and 24
samples and the root 26. Three things follow. A new widget starts on the root of the first symbol whose markouts
arrive (before: on that contract; since 2026-12-17 on "All"); with one contract per root the rows are the same. A root shows the contracts the
context lists now: an expired contract's markouts are still left out (see the limits below), so a root does not yet
reach back across a roll. Grouped by Fill under a root, a row does not say which contract the fill was in. Tested
2026-11-25 off-screen on the real widget against a scratch one-day simulation that trades NQ Dec25 and NQ Mar26 beside
four other roots, 20 checks: the root's rows equal the two contracts' figures worked out from their files, under every
grouping (9,494 rows by Fill); each contract alone shows its own; another root's fills stay out; a live fill of one
contract stays out of the other, is in the root, and adds to the root's rows in place; a root and a contract are each
saved and restored. The 14 checks of "Every fill on its own" pass on the same code.

**Saved with the workspace** (`MarkoutsWidgetState`): the columns' layout, the view, the grouping, the instrument or
root (both in `ShortSymbol`, which keeps its name so that a workspace saved before roots opens on its contract), the
duration, the value, what it is measured against and the histogram's unit; a state saved before the last two existed
opens as Mid against FillPrice. A workspace restores a widget before any `.markout` line has been read, so the saved
instrument and duration are put into their boxes at once and selected; the rows are empty until that instrument's
markouts arrive. An instrument that never trades again stays in the box as a choice with no rows. The Duration box
keeps its choices in seconds, the form it shows them in, so a saved duration is the same choice when read back.

**T-test: a sample is a bucket of time, not a fill.** T-test asks whether Ticks differs from zero. Fills are not
independent draws: several arrive in the same instant on one move, and two fills closer together than the markout
duration share most of the same price path. Counting each fill as a sample calls a markout of zero "significant"
(|t| > 2) about one time in five at 1 and 10 s whatever the sides, and up to three times in four at 300 and 600 s for
a strategy that fills on one side; only a book that alternates sides is spared at the long durations, where a buy and
a sell in one window cancel (simulated 2026-11-20: 2,000 sessions of fills with no edge at all, in bursts, at each of
five durations and three ways of choosing sides). So time is cut into
buckets three markout durations long, on a fixed grid from the epoch, and each bucket with fills in it is one sample:
its fills' ticks times quantity added up, s, and their quantity, q. Then
`T-test = Ticks / (sqrt(n / (n - 1) * sum((s - Ticks * q)²)) / sum(q))` over the n buckets, and Samples is n. That is
the cluster form of the weighted mean's standard error; Ticks itself is unchanged. With it the same simulation calls a
zero markout significant 4 to 6 times in a hundred where there are 150 or more samples, which is what an honest test
does, and 6 to 8 where there are only 16 to 32, where 2 is a lower bar than it looks. Why three: at one duration a
fill at the end of a bucket still shares its window with the next bucket's fills (7 to 11 in a hundred for one-sided
fills at 60 s and longer); at five there are too few samples at 600 s (7 to 9 in a hundred). A bucket is never
shorter than one second (2026-11-23): at -20 µs, 0 and 100 ms three durations would be next to nothing, and the fills
of one sweep, which arrive in the same instant and share one event, would each count as a sample. The row keeps its
buckets in a dictionary and three running sums, moved as each fill lands, so the figure does not depend on the order
the lines arrive in. How to read it: above 2 in size with 30 or more samples is evidence; under 30 samples the bar is
higher (2.13 at 16), and one day seldom holds enough buckets at the long durations, so use All for those. With many
rows on screen about one in twenty passes 2 by chance, so look for the same sign across days. Not done: Newey-West
standard errors or a block bootstrap, which use the fills a little more efficiently and need a tuning choice.

**The histogram.** The same rows as bars (`MarkoutHistogram`), one per row and grouped as the rows are: up from the
zero line when the market moved in the fill's favour, green, and down when against, red. The y axis has gridlines at
round values labelled in the chosen unit, Ticks (the row's Ticks) or USD (the row's USD), in thousands or millions
from 10,000. There is one unit at a time, so one axis; a click on the axis switches it, and the header says which is
on and how to switch. Each group is named under its bars, with a name dropped where it would run into the one before;
each bar's markout duration is written under it when every one fits its slot, and otherwise the durations are listed
once in the header, shortest first as the bars are. The bar under the pointer is read out in full in the header: group,
duration, ticks, USD and fills. A bar is at most 24 px wide with air around it and at least 1 px tall. The unit is
saved with the workspace.

**Zoom (2026-11-27).** Ctrl+wheel narrows the y axis about the zero line, 1.25 times per notch, so one or two spikes
no longer flatten every other bar: the small bars grow, the tall ones are cut at the plot's edge, and the gridlines
and their labels are worked out again for the narrowed range. Ctrl+wheel down widens it back, never past every bar
fitting; a wheel without Ctrl does nothing. The header says "ctrl+wheel to zoom", or "zoomed ×9.3" while zoomed. The
zoom is relative (the range divided by it), so it holds across new fills, a change of unit or of selection; it is not
saved with the workspace. Tested off-screen on 120 bars of -8 to +12 ticks with one of +580 and one of -690: the axis
went from -800 to 600 (step 200) to -80 to 80 (step 20) after ten notches, a plain wheel changed nothing, and fifteen
notches down came back to -800 to 600.

**USD per contract, and the two totals (2026-11-30).** The USD column was the row's total and is now its average per
contract, worked out exactly as Ticks is: the fills' markouts times their quantities, added up and divided by the
quantity, so a three-lot fill counts three times. It is Ticks in dollars. A row of 1,005 fills and 1,021 contracts
that totals -1,145.00 USD at 1 USD a tick reads -1.121 in Ticks and -1.121 in USD; divided by the fills it would read
-1.139 and disagree with Ticks. Both columns show three decimals. The sums the two are averaged from are columns of
their own, Ticks Total and USD Total (two decimals), hidden until ticked in the grid's menu: `WidgetMarkoutGroup` keeps
the two sums and `GetQuantityWeightedAverage` makes both averages from them. Four things follow. The histogram's USD
bars and its readout are the same average, so for one contract they have the shape of the tick bars with a dollar
axis; the totals are in the table only. A row with no counted fill shows NaN in USD as it does in Ticks (before:
0.00), and 0.00 in the two totals. A click on USD sorts by the average and one on USD Total by the sum. A workspace
saved before this keeps its columns where they were, since a layout is matched by header: the two new columns stay
hidden and, once ticked, sit at the right end; in a new widget they sit after USD. Tested off-screen on the real
widget's grid: the row above reads -1.121, -1.121, -1,145.00 and -1,145.00; two NQ lots at +2 ticks read 2.000, 10.000,
4.00 and 20.00; each of the three columns sorts by its own figure; a ten-column layout saved before loads with its
order kept and the two new columns hidden.

**R2: which markout predicts the trade's profit (2026-11-30).** There is a row per markout duration, and the question
is which of them says what the trade went on to make. The R2 column answers it: how much of the fills' realized profit
per side the row's markouts explain, from 0 (nothing) to 1 (all of it). Read it down the durations of one group; the
highest is the markout to watch.

*Each fill's realized profit per side.* Nothing records it, so the widget works it out from the symbol's `.fill` file
(`MarkoutFill`). The symbol's fills, in exchange order (exchange time, then fill id), are closed first in, first out:
each contract is closed by the oldest opposite contract still open. A pair's profit is the exit price less the entry
price, in the entry's direction, and it is shared half to each of its two fills: that is profit per side, a side being
one contract of one fill as in the Positions widget's ProfitPerSide. A fill's figure is the average over its closed
contracts. Contracts still open have made nothing yet, so a fill counts by its closed contracts only and a fill with
none is left out. Worked example: buy 1 at 100.0, buy 2 at 99.9, sell 2 at 100.1, sell 3 at 100.4, buy 1 at 100.3.
The sell of 2 closes the 100.0 contract (+0.1) and one 99.9 contract (+0.2); the sell of 3 closes the other 99.9
contract (+0.5) and is short 2; the buy of 1 closes one of those (+0.1) and one stays open. Per side and contract the
five fills made 0.05, 0.175, 0.075, 0.15 and 0.05, and times their closed contracts (1, 2, 2, 2, 1) that adds up to
the 0.9 realized.

*The figure.* R2 is the squared correlation between a fill's markout as the row measures it (the chosen value against
the chosen reference) and its realized profit per side, both in price, each fill weighted by its closed contracts
(`WidgetMarkoutGroup.RSquared`). In price rather than ticks, so the contracts of a root mix exactly. It is NaN under
three fills, and when the markouts or the profits do not vary (a variance under 1e-12 of the sum of squares is
rounding), so a row of Group by Fill shows NaN.

*Why a row keeps its fills.* A fill's profit is not known when its markouts arrive, because its trade is still open,
and it changes as later fills close it. So a row keeps each counted fill with its markout (`MarkoutObservation`) and
works R2 out when the grid reads it, instead of adding to sums as the other columns do. The walk starts again from the
symbol's first fill on every batch of fills, because the history is read newest first and a fill can arrive before an
older one; a line read twice is one fill. Measured: a new fill costs 0.24 ms at 1,000 fills of the symbol, 2.2 ms at
10,000 and 12 ms at 100,000, and one row's R2 over 100,000 fills 0.5 ms.

*What it showed* on the gold strategy's own files (MGC Feb27, 1,019 fills, 2026-11-30): -20 µs 0.007, 0 0.006, 100 ms
0.023, 1 s 0.025, 10 s 0.019, 1 m 0.024, 5 m 0.040, 10 m 0.051, 15 m 0.057. Two things to know when reading it. A
longer markout explains more because it covers more of the time the trade is held, here a median of 269 s: the markout
at about the holding time is nearly the trade itself. And it is low everywhere, because one fill's markout is one of
the trade's two sides and the price moves in between. A study on the same contract, not in the widget, split the fills
by what they did: for the fill that opens a trade the 10 and 15 minute markouts explain about 20%, for the fill that
closes it the 100 ms and 1 s ones explain about 5% and the long ones nothing. The widget pools both; a strategy that
tags its fills Entry and Exit reads them apart under Group by Tag.

*Why first in, first out.* The position row realizes by average cost, which names no entry fill. Three rules were
tried on the gold files (first in first out, last in first out, average cost with every open contract giving up the
same share) and gave the same picture: at 15 minutes 0.059, 0.039 and 0.060 with both contracts together. First in,
first out is the least code and puts every contract in exactly one pair. Its total equals the position row's
RealizedProfit whenever the position is flat.

Tested 2026-11-30: the worked example; `MarkoutFill` and `WidgetMarkoutGroup` on a snapshot of the gold strategy's
files against an independent working, 27 figures (two contracts and both together, nine durations) equal to three
decimals; and the real widget off-screen on a held scratch one-day NQ simulation (635 fills), where every row under
every grouping agrees with the files, and so do a fill arriving live, an older fill arriving late and a fill read
twice.

**Accepted residuals.**

- Fills in the last markout durations before a strategy stops or the session closes lose the observations they had not
  reached; at Closed the pending ones are dropped, because the next quote belongs to another session.
- The pending ring holds 4,096 fills per position; beyond that the oldest fill loses its remaining observations.
- A quote is remembered once per read pass, not once per book delta, so the quote "at -20 µs" is the one after the
  last pass whose book time is at least 20 µs before the fill; when several deltas came in one pass it is older than
  it need be.
- Each history holds 4,096 values. A moment further back than that has no value: more than 4,096 changes of the
  quote's prices, or of the fair value, between the moment and the book update that writes its record. The fair
  value's history is the one at risk, on an instrument whose own book is quiet while a busy one moves its fair value.
- A fair value set in a read pass that also read a later message from another instrument is stamped with that later
  time, so when the fill's own trade was in that pass the record at 0 keeps the fair value from before it; the
  record at 100 ms has the new one.
- The first records of a fill are written on the instrument's next book update after the fill arrives, not at the
  fill, so on a quiet book they wait.
- The loop assumes a position's fills arrive in exchange-time order; a later fill with an earlier time waits behind the
  one before it.
- The file keeps the date `NewMarkouts` was called on; it does not roll at midnight. The GUI groups by each fill's own
  time, so totals are unaffected.
- Markouts of a symbol the context no longer lists (an expired contract) are not shown: there is no tick size or
  multiplier to convert with. The symbol is looked up once, when its first markout is read.
- Enums are written by name, so renaming a `MarkoutTag` value breaks reading old files.
- A `.markout` file written before 2026-11-23 has no `MarkoutId` or `ExchangeTimestamp`; its lines are skipped. Delete
  it (a simulation wipes its own at start).
- The strategy's `.fill` file loses fills in a fast backtest (see "Logging's file writes"), and the table now depends
  on it: those fills are counted as unmatched and left out. Live it is complete. Changing Logging so that it is
  complete in a backtest too is open (2026-11-23).
- R2 takes the symbol's `.fill` file as the whole story. It assumes the position was flat before the file's first
  fill, and in a fast backtest, where the file loses fills (above), it pairs the wrong fills, so R2 is not to be read
  there. Live the file is complete.
- R2 leaves out the contracts no opposite fill has closed yet, pools the fills that open a trade with the fills that
  close it, and does not show the sign of the relation (positive at every duration on the gold files).
- `FillsWidget` still finds a fill's symbol through its `InstrumentId`, which has the weekend problem the markouts no
  longer have; the fill line carries the symbol.

## Sorting without allocating (2026-11-20)

.NET's span sort allocates whenever it is handed a comparer: it wraps the comparer's `Compare` in a new delegate on
every call (64 bytes), and a struct comparer is boxed first (24 more). Only two forms are free: no comparer on a type
that implements `IComparable<T>`, and a `Comparison<T>` delegate that already exists. The two shared lists now use only
those, so neither sort allocates:

- **`StackList<T>.Sort()`** sorts by T's own order through the library, as before: free for `int`, `long`, `double`,
  `Timestamp`.
- **`StackList<T>.Sort<TComparer>(comparer)`** is an insertion sort written out in the list, the comparer a struct so
  the JIT inlines `Compare`. It is stable. Its time grows with the square of the count, which suits the short lists a
  stack buffer holds; from about 150 to 200 elements the library's sort would be faster. The overload taking an
  `IComparer<T>` object is gone: through the interface the insertion sort was three times slower than the library at 64
  elements, so a class comparer has no place on this list. Sort `AsSpan()` with it if one is ever needed, and accept
  the 64 bytes.
- **`ArrayList<T>.Sort(Comparison<T>)`** replaces `Sort(Func<T, T, int>)`, which built a closure, a delegate and a
  comparer on every call (176 bytes). A lambda that captures nothing is made once by the compiler, so call sites written
  as lambdas compile unchanged and allocate nothing. The `IComparer<T>` and generic-comparer overloads are gone: nothing
  called them, and an `ArrayList` can be long, so an insertion sort would be wrong for it.

Measured per call with a stopwatch and the thread's allocation counter, fully optimised, sort time including filling
the list (`Price` is an 8-byte struct compared on one int):

| Call | Length | Before | After |
|---|---|---|---|
| `StackList.Sort(struct comparer)` | 4 | 88 B, 56 ns | 0 B, 19 ns |
| | 16 | 88 B, 298 ns | 0 B, 90 ns |
| | 64 | 88 B, 1,381 ns | 0 B, 760 ns |
| | 256 | 88 B, 7,632 ns | 0 B, 10,215 ns |
| `StackList.Sort(comparer object)` | 16 | 64 B, 264 ns | removed |
| `ArrayList<int>.Sort(lambda)` | 16 | 176 B, 372 ns | 0 B, 226 ns |
| | 1,024 | 176 B, 41,925 ns | 0 B, 28,971 ns |

Nothing in this repository or the strategy repositories beside it called the removed overloads. Three insertion sorts
now exist (`StackList.Sort`, `UnsafeStackList.InsertionSort`, `Algo.InsertionSortKeysInplace`); folding them into one is
a hot-path change and has not been done.

## The GC monitor runs on the Clock thread (2026-11-21)

`GCMonitor` writes one console line for each second in which the garbage collector ran. It used a one-second
`System.Threading.Timer`, whose tick runs on a thread-pool worker, and that timer was the only thing in a live strategy
that used the thread pool. The pool it started never settled: on the CME box every strategy (SecondOutright,
SecondOutrightBackup, Nikkei_Testing, MGC; 4 CPUs each, the housekeeping cores) made a new `.NET TP Worker` about
every 42 seconds, in pairs 21 seconds apart and then a gap of about 62, each idle worker leaving after the pool's
20-second timeout. A new worker allocates about 1.4 KB of objects plus 8 bytes more for every worker made since the last
collection (an array of dead workers' queues that grows by one slot each time), and takes about 9.4 KB of a no-GC
region's budget in all, mostly the 8 KB a new thread reserves for its own allocations. At about 2,070 workers a day that
drains the 64 MB region a realtime scenario starts with in a few days, after which the process collects again. The
strategies themselves allocate nothing.

The monitor now schedules its check with a `TickTocker`, as the server-alive check is, so it runs on the Clock thread
and the process has no timer thread and no pool threads. `GCMonitor.Start()` is unchanged for its callers (33 scenario
files across the strategy repositories); `Stop()`, which nothing called, is gone. The line's text is the same; it now
appears on the whole second, where the Clock's timers fall.

**One owner (2026-11-23).** `Scenario.Start` starts the monitor in every realtime process, right after `BuildRealtime`,
so a strategy's scenario no longer starts it itself; a simulation does not run it. `Start` has a guard, so a scenario
that still calls it (32 files in the strategy repositories as of this date) gets one monitor, not two printing every
line twice. Checked with the realtime clock running: three `Start` calls, then collections forced in two separate
seconds, printed two lines and queued one timer. Those calls are now redundant and can be deleted.

Measured on a Linux native-AOT build (4 CPUs, main thread pinned, 64 MB no-GC region), reproducing the box's rhythm
first: with the timer, new workers at 1, 22, 43, 106 and 127 s; with the check on the Clock thread, no thread created
in 130 s and 0 bytes allocated by the other threads over 120 checks. The check reads five counters: 12 ns warm, about
1.2 µs as a once-a-second call finds its memory, 5 µs the worst of 100. The line of a second with a collection costs
about 960 bytes and 0.3 ms to a console (3.9 ms the worst of 50), on a thread that only runs timers; the strategy's read
loop is on the main thread and `Clock.Now` reads the system time, so a late Clock thread delays timers and nothing else.

- A check that runs in a simulation follows simulated seconds, so its "per second" figures would be per simulated
  second. Scenarios start the monitor on their realtime path.
- The alternative, switching the pool's idle timeout off (`System.Threading.ThreadPool.ThreadTimeoutMs = -1`), also stops
  the churn (two workers by 22 s, then none in 20 minutes) but is a per-strategy build setting and leaves the timer, the
  gate thread and two workers in the process. It was set in `PRODUCTION_Second\HFT.targets` until 2026-12-21, when that
  file became the shared strategy build ("One build for every strategy").
- Not verified: a real strategy on the box after a deploy. Anything else in a strategy that uses the thread pool would
  start it again; `ls /proc/<pid>/task` with the threads' names shows it (`.NET TP Worker`).

## The statistics a strategy saves: Mean, StdDev, Factor, Correl (2026-11-22)

A strategy makes a running statistic with `NewMean`, `NewStdDev`, `NewFactor` or `NewCorrel`. Each is a
`Statistic<TPoint>` (`Data/Factor.cs`): a name, the current point, and a `Value` event raised after every update that
changed the point. `Strategy.AttachSeries` needs only those three, so it serves all four:

- **The file** is `<strategy>/Factors/<name>.<class name in lower case>` (`.mean`, `.stddev`, `.factor`, `.correl`),
  written through a `Series<TPoint>` to Logging, which picks its writer from the extension (`FileType`). A new kind of
  statistic therefore needs a `FileType` value and a writer line in Logging, or Logging refuses the connection and
  nothing is written; `Correl = 15` was added for this.
- **Saved** on every update: the `Value` event appends the point as one JSON line.
- **Restored** in Realtime only: at start the statistic takes the point of the file's last line. A simulation starts
  fresh; its Factors folder is wiped with the strategy's others.

`Factor<TPoint>` adds the one-value recursion (`OnValue(double)`, `GetPoint`, `+= value`, the conversion to `double`)
on top of `Statistic<TPoint>`; `Mean`, `StdDev` and `Factor` derive from it. `Correl` takes two values, so it derives
from `Statistic<CorrelPoint>` directly and has its own `OnValues(x, y)` and `correl += (x, y)`; `correl += x` does not
compile. Its line also carries the computed `Correl` and `Beta`, which are ignored when read back.

- **A restored statistic is not bit-for-bit the saved one.** The file keeps 15 significant digits. Measured on a
  simulation's files (NQ, 333,778 points): a `Correl` restored from one line and fed the pairs of every later line
  stayed within 8.5e-15 relative of the saved variances and 3.3e-15 of the saved correlation; a `Mean` within 5e-17.
- **Cost.** Splitting the base changed nothing measurable: `Mean`, `StdDev` and `Factor` updates took the same time
  before and after (within 0.05 ns of 4.1, 4.4 and 7.5 ns in the same harness, three runs each), 0 bytes allocated.
  `correl += (x, y)` with a subscriber: about 4 ns, 0 bytes.
- **Deploy.** Logging must be the build that knows `FileType.Correl` before a strategy calls `NewCorrel`.
- Not run: the Realtime restore itself (`AttachSeries` reading the last line at a live start) for a `Correl`; the test
  did the same two steps by hand on a simulation's file.

**The start: a plain average, then alpha (2026-11-22).** A moving average that gives every value the fixed weight
alpha starts at 0 and climbs: with a 600-period half-life alpha is 1/866, and a volatility that is really 2 bp reads
0.21 after 10 periods, 1.41 after one half-life and 1.94 after four. A score divides by that, so early scores were too
big. Each statistic now weights its next value by the larger of alpha and 1 / (the number of values so far, this one
included): `Statistic<TPoint>.GetWeight(alpha, warmUpCount, count)`, where `warmUpCount` is `1 / alpha`. So for the
first `1 / alpha` values (866 at a half-life of 600, about 1.44 half-lives) the estimate is the plain average of
everything seen, and from then on the update is the one it always was. It applies to `Mean`, `StdDev`, both channels
of `Factor`, and the three averages of `Correl`; `Factor.GetValue`, the inverse of the score, uses the same weights for
the value it solves for.

- Worked example, returns +2, −1, +3 at a half-life of 600: the old StdDev read 0.07, 0.08, 0.13; it now reads 2.00,
  1.58, 2.16, the root of the average square each time.
- Steady 2 bp volatility, 4,000 trials: the new estimate averages 1.96 to 2.00 at every length, with a typical error
  of 22% after 10 periods, 10% after 50, 5% after 200 and 3% from one half-life on. It is noisy early, not low.
- The update rule after the warm-up is unchanged, but an estimate made the old way is still low at that point (63% of
  the truth for a variance) and only meets the new one as its start-up error halves each half-life.
- A `Factor`'s first score is always +1 or −1 (it was `1 / sqrt(alpha)`, 29 at a half-life of 600). Neither is a
  signal: gate on `IsInitialized`.
- **Seeds.** `NewMean` and `NewStdDev` take a seed. A seed other than 0 starts the statistic at the seed with `Count`
  set to the half-life, so the rule treats it as one half-life of observations: the seed's share of the estimate is
  96.8% after 10 values, 47.1% after one half-life and 5.9% after four at a half-life of 300, against 97.7%, 50.0% and
  6.3% before. Two consequences: a seeded statistic is `IsInitialized` from the start (it used to wait a half-life of
  real values), and its `Count` is the half-life plus the values applied. A seed of 0 is no seed.
- **Who sees a difference.** A statistic restored from its file with a `Count` at or past `1 / alpha` behaves exactly as
  before. Every backtest, a live statistic with no file yet, and one restored with a smaller `Count` (younger than
  about 1.44 half-lives) do not: the last weights its next values by `1 / count` until it reaches `1 / alpha`.
- **Cost** (native AOT, the statistic held in a field, after the warm-up): `Mean` 3.33 to 3.45 ns per update, `StdDev`
  3.33 to 3.55 ns, `Factor` 3.65 to 3.63 ns; 0 bytes. During the warm-up each update also divides once.

**What the points hold (2026-11-22).** `FactorPoint.Score` is a property, `Mean.Mean / MeanStdDev.StdDev`, NaN before
the first value, for a non-finite input (`Mean.Value` NaN) and while the spread is 0, so `FactorPoint` is 56 bytes,
was 64. It is still written to the file (properties are, as `Correl` and `Beta` are) and ignored when a line is read
back, so old files restore. `FastFactor` and `FastStdDev`, which used approximate square roots, are deleted: they were
no faster (within 0.05 ns of `Factor` in every run, native AOT) and nothing used them; `StdDev` and `Factor` are sealed.

- **Deploy Logging first.** A strategy sends each point to Logging as raw struct bytes and Logging reads them as its
  own copy of the struct (`ObjectWriter<T>`, `MemoryMarshal.Read<T>`). A newer Logging reads an older strategy's
  longer `FactorPoint` (it takes the first 56 bytes); an older Logging cannot read a newer strategy's shorter one, and
  those lines are lost. The same holds for any change to a point struct's size.
- **Kept, and why.** `MeanPoint.Value` and `StdDevPoint.Value` (the input): the NaN input is marked there, and several
  of Adrian's strategies and MarketMaking store their last mid in `Point.Mean.Value`. `Count`: the warm-up and
  `IsInitialized` read it. `StdDevPoint.StdDev`: as a property it was slower almost everywhere, since every read pays
  the square root (a StdDev read once per update 3.8 to 4.5 ns; a factor's score read three times 5.7 to 9.1 ns).
- **Measured, not done.** `FactorPoint.MeanStdDev` repeats two fields the mean channel holds (its `Value` is always
  `Mean.Mean`, its `Count` always `Mean.Count`; nothing outside `Factor.cs` reads them). A channel holding only `Var`
  and `StdDev` makes `FactorPoint` 40 bytes and old files still restore, but it was no faster (within 0.2 ns) and
  needs a new struct type.

**Every point carries its time, so the chart can plot it (2026-11-22).** `MeanPoint`, `StdDevPoint` and `CorrelPoint`
have a `Timestamp`; `FactorPoint` has two (one per channel) and a `Timestamp` property that reads the mean channel's, so
every saved line starts its members with it. Sizes: 32, 40, 72 and 56 bytes. Where the time comes from:

- `stat += (timestamp, value)`, `OnValue(timestamp, value)`, `correl += (timestamp, x, y)`, `OnValues(timestamp, x, y)`
  and `Regression.OnValues(timestamp, inputs, target)` stamp the time given: a timer's tick, or the message's time. No
  clock read; the update costs what it did (4.2 to 4.7 ns, native AOT).
- `stat += value`, `OnValue(value)`, `correl += (x, y)` and `OnValues(x, y)` stamp `Clock.Now`: one clock read, 25 ns
  live, free in a simulation, where `Clock.Now` is a field. `Regression.OnValues(inputs, target)` reads it once for all
  its pairs. Existing callers compile unchanged and so pay it until they pass the time.
- `GetPoint` (a preview) stamps nothing, so it reads no clock and costs what it did (3.3, 9.6, 15.3 and 14.2 ns for a
  mean, stddev, factor and correl).
- A time from `Client.ExchangeTimestamp` is the exchange time of the last message from any instrument, and those can
  interleave a little out of order: a simulation's factor stamped that way went back by 64 µs and 14 µs once each in two
  hours. The chart drops a point earlier than the one before. `Clock.Now` never goes back.
- Old lines have no time: they restore (the field reads as default) but are not plotted.
- **Deploy Logging with the strategies.** Every point's size changed (see "What the points hold").

**Charting a statistic.** Add Series in the chart offers `.mean`, `.stddev`, `.factor` and `.correl` files. For one of
those it reads the file's last line and lists every numeric member, nested ones as paths (`Score`, `Mean.Mean`,
`MeanStdDev.StdDev`; `Correl`, `Beta`; a NaN written as `"NaN"` counts), and plots each one ticked as its own line,
named `<file> <value>`, against the line's `Timestamp`. A line without a time or a finite value there is not plotted.
The chosen value is saved with the workspace (`ChartSeriesState.Value`); a statistic's file with no value is refused.
The dialog is `SelectNamesDialog`, which Remove Series also uses (it replaced `RemoveSeriesDialog`, the same window for
one purpose). Tested off-screen on a simulation's NQ files (235,252 lines each): every point with a time and a finite
value plotted, less the factor's two whose time went back; saved and reloaded to the same series; one removed through
the dialog. The picker itself opens the system file dialog, which the off-screen test cannot drive.

### Regression (2026-11-22)

`Regression` (`Data/Factor.cs`) is a rolling regression of one target on several inputs, all taken as zero-mean: the
betas that best explain the target as the sum of beta × input. `Correl` is the one-input case (its `Beta`); with
several inputs that are alike, separate betas count their shared move more than once. Example in volatility units,
correlations EMD–ES 0.85, EMD–NQ 0.70, ES–NQ 0.90: the separate betas are 0.85 and 0.70; the joint ones are 1.16 and
−0.34.

- **Made of one `Correl` per pair of series**, not a statistic with its own point: each input with the target, and
  each input with every other input, so `n (n + 1) / 2` Correls for `n` inputs (6 for three). It then takes any number
  of inputs, needs no `FileType` or Logging change, and is saved and restored through `NewCorrel`
  (`Strategy.NewRegression`). The betas solve (the inputs' covariance matrix) · betas = (each input's covariance with
  the target) by Cholesky after every update, and once at construction, so a restored regression has its betas at once.
  Declined: one statistic with a fixed-size point. It would be one file with the betas on every line and half the
  moving averages, but a point must be fixed-size, so it caps the inputs and needs a field per pair, a `FileType` and
  a Logging writer. Worth revisiting if the Logging client count (one per Correl, 1,024 at most) becomes the limit.
- **The betas are not saved**, only the pairs. A strategy that wants to chart them adds a `Series` per beta.
- **`GetPoint(inputs)`** (2026-12-09) is the target the betas give for these inputs, without adding them: the theoretical
  point, NaN until the betas solve. It is the preview, as `GetPoint` is on the other statistics, but it returns the
  target, not a point struct, because a regression has none.
- **The time** (2026-11-22): `OnValues(timestamp, inputs, target)` stamps every pair with the time given;
  `OnValues(inputs, target)` reads `Clock.Now` once for all of them, not once per pair.
- **A pair's name and file** are `<name> <input>-<input>` with the two names in sorted order (`<name> <input>-Target`
  for the target), and the pair is fed in that order. The same pair so has the same file however the inputs are
  ordered; naming pairs by position would reload another pair's file after a reorder. Input names must be distinct.
- **Ridge.** `ridge` × the mean of the inputs' variances is added to the diagonal before solving; 0 is plain least
  squares. Like inputs make the plain solution unstable: at a correlation of 0.9 between two inputs it divides by
  1 − 0.81 = 0.19, so an error of 0.02 in one measured correlation moves each beta by about 0.10. Measured on three
  inputs correlated about 0.94, a half-life of 2,000: the first beta wanders ±0.028 with no ridge, ±0.015 at 5%. The
  price is betas shrunk towards 0 (their total size fell from 1.22 to 0.79 in that test).
- **Linearly dependent inputs** (a pivot below 1e-12 of its diagonal entry) give NaN betas, not huge ones; with a
  ridge they are solvable, and two identical inputs split the beta evenly.
- **An observation with a non-finite value is skipped whole**, so every pair counts the same observations.
- **Pairs with different counts throw at construction.** That happens when the files are of different lengths at a
  restore: after a crash between two pairs' writes, or when an input was added. Their covariances would then be of
  different histories. Accepted cost: the operator deletes that regression's `.correl` files and it starts afresh.
  Declined for now: tolerating a small difference.
- **Measured** (scratch harness, 16 checks): three known betas (0.4, 0.6, −0.2) recovered to 0.001 on average; one
  input equal to `Correl.Beta` to 2e-16; equal to hand-kept averages solved by Gaussian elimination to 2e-15, with and
  without ridge; restore and reorder exact; 0 bytes over 1,000,000 updates. About 0.7 µs per update of three inputs
  against a Debug build of Data; not measured in Release or AOT.
- Out of contract: an `inputs` span of a different length from the input names.

## Telegram: one config file per destination (2026-12-02)

A Telegram destination is one file, `<folder>/Telegram/<channel>.telegramconfig`, holding whole-file JSON
`{ "ApiToken": "...", "ChatId": "..." }`: the bot and the chat it writes to. `Context.GetTelegramFilePath(directoryPath,
channelName)` builds the path and `new Telegram(configFilePath)` reads the file and sends to that chat. The folder is a
server's or a strategy's and the channel is the file's name, so a new destination is a new file, not new code. The
files hold secrets and live under the directories root, outside source control.

- **What reads one today:** only Logging, and only the server's `Alert` file
  (`S:\Servers\<mode>\<server>\Telegram\Alert.telegramconfig`). `LoggingServer` builds one `Telegram` from it at startup
  and every alert writer of that server sends through it: the strategies', the Workspace's, the Local Mirror's and the
  C++ server's alerts all reach the server's alert chat. Two servers can have two chats.
- **No file, Realtime:** Logging throws at startup, naming the file, and does not start: a Realtime server must have
  its alert chat (the user's rule, 2026-12-02). The server it belongs to then has no Logging to connect to.
- **No file, Simulation:** the alerts are written to their `.alert` files and nothing is sent; Logging logs one line at
  startup naming the missing file. This is every simulation unless a file is put in its server's folder (until
  2026-12-02 every backtest's alerts went to the one real chat).
- **A bad file** (not JSON, or an empty `ApiToken` or `ChatId`) throws in `Telegram`'s constructor and Logging does not
  start: fix the file and start it again.
- **Read once**, when Logging starts; an edit takes effect at its next start.
- **Who may send:** `Telegram` allocates and makes HTTP calls, so only a process with no hot path builds one. A trading
  process hands its text to Logging, as alerts do.
- **Replaced:** `S:\Telegram.json` (`AlertChatId`, `NotificationChatId`, `ApiToken`; one chat for every server) is no
  longer read.
- **Not built (the user's plan, 2026-12-02):** a strategy's own `Telegram` folder, so its alerts go to its own chat, and
  a `Notification` channel for info messages a strategy sends through Logging. Each is a file plus a
  `GetTelegramFilePath(folder, channel)` call in Logging.

## Profit is valued by PointValue; Multiplier stays the contract size (2026-12-04)

(Layout superseded 2026-12-05 by "Instruments: definitions, periods, names and venues": `PointValue` and `Multiplier` now
sit together in `InstrumentDefinition`, at @32 and @40 of the header, for every type. The valuation below is unchanged.)

Profit was the price move times `Multiplier`, and `Multiplier` is the contract's size in its own unit: 500 bushels for
MZC, $100 000 of face for ZN. That is money only when the price is quoted in the currency per that unit. It is not for a
product quoted in cents (ZC, ZS, ZW, ZL, MZC, MZS, MZW, MZL, LE, HE, GF) or in percent of face (ZN, ZB, ZF): each was
100× too big. MZC bought 2 at 450.00 and sold at 453.00 read 3 × 500 × 2 = 3 000; the truth is 3 × $5 × 2 = $30. The
contract size and what a price move is worth are different facts, and both are kept.

- `InstrumentHeader.PointValue` sits right after `TickSize`: what a price move of 1.0 is worth in the contract's
  `Currency` (ES 50, MZC 5, ZN 1 000), 0 when unstamped. `DisplayFactor` stays: the C++ CME server uses it.
- The header's layout, measured (the user's, the same day): `Currency` moved up beside the other one-byte fields, with
  three reserved bytes after it. The 4-byte header @0, `InstrumentType` @4, `CoreGroupId` @5, `TradingStatus` @6,
  `ProductGroupId` @7, `Currency` @8, reserved @9 to @11, `Exchange` @12, `Root` @20, `TickSize` @28, `PointValue` @36,
  `InverseTickSize` @44, `DisplayFactor` @52, `InstrumentHeaderId` @60, `InstrumentId` @64, `ExchangeInstrumentId` @68,
  `ProductGroupRoot` @72, `TradingStatusTimestamp` @76, `ExchangeMakerFee` @84, `ExchangeTakerFee` @92, `ClearingFee` @100, ending at
  108 of the struct's 128 bytes, so no overlay changes size. The 8-byte fields now sit 4 bytes off an 8-byte boundary
  (before the move the four doubles and the timestamp were on one, the fees were not). None crosses a cache line: a
  shared-array row's value starts on a cache-line boundary, and no 8-byte field spans offset 64.
- Why the point value is stored and not the tick's worth: the tick value is `PointValue × TickSize`, not a fact of its
  own, and a contract's tick size changes over its life (the catalog holds the first tick size and a schedule of
  changes). A stored tick value must be rescaled at every change, in the import, in the catalog's replay and in the
  simulator, and one miss halves or doubles every profit figure. SR3's tick halves from 0.005 to 0.0025 and its tick
  value from 12.50 to 6.25; its point value is 2 500 throughout. So `InstrumentHeader.TickValue` is that product,
  derived and never stored or serialized, and cannot disagree with the tick size; the Instrument Headers widget shows
  both. (First built the same day as a stored `TickValue` with the rescaling, and replaced before it was committed, on
  the Databento import's finding.)
- `Multiplier` is unchanged everywhere: the catalog, `FutureHeader`, `LeggedHeader`, `Instrument.Multiplier`, the
  Instrument Headers column. It means the contract size, and hedge ratios (lots of one contract per lot of another)
  compare it.
- `Instrument.PointValue` is the header's, read once in the `Future` constructor, because profit reads it per fill and
  it never changes for a contract. Spreads and Forex keep 1.0, as their `Multiplier` always was; a spread's fills post
  to its legs.
- `UsdMultiplier` is renamed `UsdPointValue` (`PointValue` × the currency's rate), since it is no longer the multiplier.
  `GetValue`, `GetProfit`, both `PositionHeader.OnFill` calls in `Server.OnFill`, the position transfer and the markouts
  go through it. Per fill the cost is what it was: one field times the rate, no allocation.
- `ServerContext.AllocateInstrument` refuses a future whose `PointValue` is not positive
  (`ThrowIfPointValueIsNotValid`, beside the exchange-rate check and above the lock; `!(x > 0)`, so NaN is refused too).
  There is no fallback to `Multiplier`: it would keep the grains 100× wrong without a word. Until the Databento import
  writes `PointValue` and the catalog is regenerated, a backtest refuses every future.
- The simulator copies `InstrumentDetails.PointValue` into the header. A scheduled tick-size change touches only
  `TickSize` and `InverseTickSize`, in the simulator and in `InstrumentDetails.OnInstrumentDetail` alike.
- Where `PointValue` comes from (the Databento import, a separate codebase): a point value per product in its config.
  Databento's `min_price_increment_amount ÷ display_factor` is a tick value and agrees with the contract specs for most
  products (ES 12.50, NQ 5, CL 10, GC 10, HG 12.50, LE 10, ZL 6, MZC 2.50, NIY ¥2 500, 6E 6.25), but not for ZC, ZS, ZW,
  ZO and KE (it gives 1, the truth is 12.50), XC, XK and XW (0.01 for 1.25), ZN, ZB and ZF (0.001 or less) or SI (5 for
  25); the Databento session counts 45 such roots of 308, among them ZT, UB, 6S, 6M, TTF and the trade-at-settlement
  variants, and every spread row is empty. Those take CME's published specs. Its update binaries must be rebuilt on the
  new `Data.dll` before anything writes the field, or each re-save of a catalog file drops it; and every catalog file,
  expired contracts included, needs a one-off backfill.
- `Currency.USc` (above) has no job once the grains carry `USD` and a real `PointValue`. The value stays, because it is
  on the wire, and its 0.01 rate is still seeded.
- For everything traded today (equity index, Nikkei, FX) the point value equals the multiplier, so their figures do not
  change.
- Verified in a scratch program on the built libraries: the offsets above, as measured; MZC Multiplier 500, PointValue 5,
  derived TickValue 2.50, 2 lots 450 → 453 = $30; ES 50, 50 and 12.50; ZN Multiplier 100 000, PointValue 1 000, derived
  TickValue 15.625, half a point on 1 lot = $500; a future with `PointValue` 0 refused with the message, and the next
  future allocated normally after it; a scheduled halving of a 0.25 tick left `PointValue` at 50 and the derived
  TickValue went from 12.50 to 6.25, and the instrument allocated after it read PointValue 50; the header's JSON holds
  `PointValue` and no `TickValue`; a catalog file without `PointValue` reads 0.

## Risk limit requests (2026-12-04)

A server workspace can ask for new firm limits instead of setting them, and a server workspace answers the ask. It is a
process, not a permission: anyone may request, approve or deny, and "Edit RiskLimit" still sets a limit at once in every
workspace. Until 2026-12-25 a strategy workspace could ask for its strategy's limits too; now it only edits them.

- `RiskLimitRequest` (`Provider/Allocate.cs`, `ControlType.RiskLimitRequest = 203`) carries `OrderId` (a template: the GUI that
  sent it and the server position whose limit it asks for), `State` (`None` 0, `Requested`
  1, `Approved` 2, `Denied` 3) and a `RiskLimit` holding the limits asked for, 0s and `Timestamp` MinValue until the
  server stamps it. It travels on the instrument's execution channel, like `ControlRiskLimit`, so the CoreGroup thread
  that owns the limit row also owns the request row. `State` is written by name in the audit, so renaming a value breaks
  old audit lines.
- The waiting request lives in `<server>/ServerRiskLimitRequests`: one row per server position. The server's CoreGroup
  thread is its only writer; every context reads it (`GetRiskLimitRequest(serverPositionId)`), and the
  Mirror copies it like any other array. A blank row is written at position allocation, beside the limit row, so a
  reused row never shows the request its last owner left.
- `Server.OnRiskLimitRequest`: a `Requested` replaces whatever was waiting and is stamped `Clock.Now`. `Approved` and
  `Denied` are copies of the request they answer (`RiskLimitRequest.NewAnswer`), and count only while the row still
  waits with the same stamp, so an answer to a request since replaced or already answered changes nothing. Approved
  applies the waiting limits through `SetRiskLimit`, the write `OnControlRiskLimit` makes (one `.risklimit` line, as
  an edit writes); either answer clears the row, so it leaves every widget showing it on that widget's next refresh.
  Example: a strategy asks for MaxPosition 20 at 10:00:00 and the desk sees 20; it asks for 50 at 10:00:01; the desk's ✓
  on the 20 at 10:00:01.1 carries the 10:00:00 stamp and is ignored; the 50 stays waiting and shows on the next refresh.
- The Risk Limits widget's row menu has "Request RiskLimit" under "Edit RiskLimit": the same dialog, the request built
  from its result by `ControlRiskLimit.NewRiskLimitRequest(instrumentId)`; it and Import Requests are in a server workspace
  only. The dialog's title says which it is. `OnControlRiskLimit` and an approval share
  `SetRiskLimit(orderId, in RiskLimit)`, fed by `ControlRiskLimit.NewRiskLimit(instrumentId)` and by the waiting row.
- The Risk Limits widget's Requests tab lists the firm's waiting requests on the rows its Limits tab lists, refreshed every
  250 ms, in a server workspace; a strategy workspace has no such tab (2026-12-30): its limits are edited at once, never asked for.
  Each row shows only the limits asked for, with a white ✓ on green and ✗ on red (the limits now are on the Limits tab: the
  user found the two side by side "too confusing", 2026-12-17); ✓ All and ✗ All above the grid answer every
  row shown. The row buttons sit in a cell template, and their clicks bubble to one handler on the grid. While a request
  waits and the Limits tab is shown, the Requests tab's header shows a red "!". Import Requests (right-click anywhere on
  Limits, then Files… or Folder…) sends a request per picked `.risklimit` file, or per one directly in the picked folder:
  the file name is the symbol, matched to a Limits row, and its last line, as the server loads it, is the limits asked for.
  The pickers open in the principal's directory: a strategy workspace's strategy folder, a server workspace's server folder.
  The file's InstrumentId is not used (another server numbers its instruments its own way); a file whose symbol is no
  row, or an empty file, is skipped without a word. In a strategy workspace the same menu item is Import Risk Limits
  (2026-12-30): the same files and rules, each file an edit of the strategy's own limits, applied at once with no question. A file saved before
  2026-10-15 has no MaxFillsPerSession and sets 0, which refuses every algo order, as when the server loads it. Desk only: Android's pickers give no folder path. Until 2026-12-17 the requests were a
  widget of their own (Risk Limit Requests); the user merged the two, and one refresh pass now fills both tabs. A saved
  layout that names the old widget opens without it.
- Accepted: a waiting request is not reloaded after a server restart; the strategy asks again. Every request and answer
  is in the sending GUI's audit. Two requests on one row stamped in the same nanosecond would share a stamp, so an
  answer to the first would answer the second; that needs a simulation whose clock does not move between them.
- Verified in a scratch program on the built libraries, on the real path (a strategy client; a strategy workspace and a
  server workspace, each window showing Risk Limits and Risk Limit Requests; their manual clients; the socket; the
  server's CoreGroup read), 19 checks, all passed: a request waits, stamped; a new one overwrites it with a new stamp
  and leaves the firm's row alone; an approval of the overwritten one changes nothing; each widget shows only its own
  principal's requests (2 and 0, then 2 and 2); a row's ✓ applies the limits and clears the row; a second approval of
  an answered request changes nothing; a row's ✗ clears the row and leaves the limit; ✓ All applies both of the
  strategy's; ✗ All clears both of the firm's and leaves its limits; both widgets are then empty; Edit still applies at
  once; the server workspace's ✓ sets the firm's limit. The `.risklimit` files gained exactly one line per applied
  change (strategy MZC 3, strategy ES 1, firm ES 1) and none for a denied, stale or repeated answer; the strategy GUI's
  audit holds all 11 requests and answers. (That was with a strategy's own requests, gone since 2026-12-25.) Layout: 41 bytes,
  `OrderId` @4, `State` @12, `RiskLimit` @13.

## Who started a trade: AggressorSide (2026-12-05)

`Trade.Direction` was a signed byte, +1 a buyer, −1 a seller, 0 no aggressor, and the book took a trade's lots off the side
the negated number named. A number cannot say why there was no aggressor, and stocks need the reason: a trade against a
hidden or midpoint order took no displayed level, and if it arrived as a buy or a sell it would wrongly take displayed size
off our book.

- `Trade.AggressorSide` (`Data/Tick.cs`) is an enum in the same signed byte: `Sell` −1, `None` 0, `Buy` 1 (the old
  numbers, so the C++ server's trades and the message's 37 bytes are unchanged), `Auction` 2 (an auction's uncross), and
  `Hidden` 3 (against liquidity the book never showed). Never renumber.
- Only a `Buy` or a `Sell` takes displayed levels: `MarketByPrice64.OnTrade` tests for exactly those two, where it used
  to negate the number (which would have read `Auction` as a side).
- `AggressorSides.GetSign()` gives +1, −1 or 0 (`None`, `Auction`, `Hidden`). Code that signs a trade uses it, never the
  number: a strategy multiplying by the raw value would weigh a `Hidden` print three times as a buy.
- Not UpTick/DownTick (the user's first idea): those say how the price moved from the last trade, which a buyer can make
  either way. The aggressor is the exchange's fact; the tick direction can be worked out from consecutive prices.
- The simulator keeps its own signed numbers for matching (an order's side) and uses the enum where a `Trade` message is
  read or built. Its recorded trades and its `PublishTrade` calls are `Buy` or `Sell`; nothing writes `Auction` or
  `Hidden` yet. The converter or the simulator must set them when stock or auction data needs them.
- Behaviour is unchanged for all existing data: every trade there is `Buy`, `Sell` or `None`, and `GetSign` returns the
  numbers the code read before.
- Outside the repo (backed up first): `PRODUCTION_Equity` (`Nikkei/NikkeiLadderAlgo.cs`,
  `SecondOutright/LeadForecaster.cs`), `PRODUCTION_Metals` (`Ladder/LadderAlgo.cs`, `Ladder/LeadForecaster.cs`) and
  `Features/Features/Strategy.cs` read the sign through `GetSign`. `PRODUCTION_Second` still reads the single-level
  trade removed on 2026-12-02 and was left for its own update; `Features` has the same older handler and does not build
  against the current library either.
- Verified: the library builds, and `PRODUCTION_Equity` and `PRODUCTION_Metals` build against it (in scratch copies). A
  scratch program, 7 checks, all passed: a buyer takes 3 off the 101 offer; a seller takes 3 off the 100 bid; `None`,
  `Auction` and `Hidden` at either price take nothing; `GetSign`; the enum is one signed byte with the old numbers.
- Hot path: the book's test is two integer compares where it was a negate and a compare; no allocation. Not benchmarked.

## Implied trades: ImpliedBuy, ImpliedSell, LegBuy and LegSell (2026-12-07)

A trade takes its lots off the outright book as soon as it arrives ("A trade moves the book"). Lots matched through implied
liquidity (from the spreads and the other legs) never rested in this outright book, so taking them off removed outright levels
that were still there. On the grain books this showed live on CME production. CME's trade message does not say whether a
trade was implied, and one aggressor's fill can be part outright and part implied, even at one price.

- **Split.** One trade entry with implied lots becomes two `Trade`s with the same exchange timestamp: first the outright
  part (`Buy` or `Sell`, outright lots per price), which takes its lots off as any trade does; then the implied part
  (`ImpliedBuy` or `ImpliedSell`, implied lots per price), which moves nothing. A fully implied fill sends only the second; a
  fully outright fill is one `Trade` as before. A price can be in both, with different lots. No layout change: the `Trade`
  message, the tick files and P62 are as they were. (A per-level implied quantity was the alternative: a new level type in
  `Trade`, a new tick-file format and a C++ change for the same result.) The user's choice, 2026-12-07.
- **Values.** `AggressorSide` (`Data/Tick.cs`), all on the wire and in tick files:
  - `Buy = 1` / `Sell = -1`: the aggressor took displayed orders in this book.
  - `ImpliedBuy = 4` / `ImpliedSell = 5`: the aggressor's lots in this book that matched through other books; nothing here was taken.
  - `LegBuy = 6` / `LegSell = 7` (added the same day): an aggressor in another book whose implied match took displayed asks (bids)
    here. Before them a leg print was `None`, so a book waited for the update to drop those lots.
  - `Auction = 2`: an uncross, fills on both sides and no aggressor. `None = 0`: unknown.
  An earlier draft had one `Implied = 4`, which could not keep the side; it was never committed.
- **The book.** `AggressorSides.TryGetTakenSide` is the one owner of "did this trade take displayed lots, and from which side":
  the asks for `Buy` and `LegBuy`, the bids for `Sell` and `LegSell`, none for the rest. `MarketByPrice64.OnTrade` (server and
  every client), the simulator's queues and its traded-prices bookkeeping, and `OwnOrderFilter` all ask it. The server still
  broadcasts every kind.
- **The sign.** `GetSign()` is the direction of an aggressor in this book, for order flow: +1 for `Buy` and `ImpliedBuy`, −1 for
  `Sell` and `ImpliedSell`, 0 for the rest, legs included (their aggressor was in another book, where it is counted once as
  implied). So the forecasters, which treat records of one exchange time and one sign as one message, merge the outright and
  implied halves into the message they saw before the split, a leg adds nothing to them (as `None` did), and a ladder algo's
  sweep run does not flip. Code that moves a book or fills a queue never uses `GetSign`; it uses `TryGetTakenSide`.
- **The rule, live and in backtests alike** (agreed 2026-12-07 by this session, the CME session and the Databento session). Per
  instrument, per trade entry: one entry of CME's trade message (template 48) and the orders it lists, never pooled with other
  entries of the same TransactTime (Databento's T row and the F rows after it):
  1. The entry lists the orders it filled, in sequence. An event's orders are one queue: each trade message's entries join its
     end and its orders are dealt from its front, so an entry's orders can continue in later messages of the same TransactTime,
     including messages that carry new entries of their own (ILink3, 40 hours: on channel 340 7 such, against 291 continuations
     with no entries; on 318 1 against 504, so every channel needs the queue). ZSF7 at the 2026-12-07 open, TransactTime 1796653830140115287: 43 entries and no orders, then 28 entries
     and 29 orders all owed to the first message, then 85 orders. Only the live parser deals the queue: Databento writes each
     T row with its own F rows, at the packet that completes them (that event's 330 F rows of 55 ZS entries all on their T
     row's instrument and price; 7,315,737 F rows over 98 ZL days, none without an open entry), so the converter needs
     nothing. Under an aggressor entry the first listed order is the
     aggressor's own, which is skipped. Template 48 has no aggressor-order field (the entry holds price, size, security, RptSeq,
     order count, aggressor side, action and trade entry id), so Databento takes the T row's order id from this list; it writes
     the aggressor's F row only when that order already rested in its book, and then always first, for the entry's size (ZL
     2026-11-24: 1,985 such entries; the other 58,648 aggressors were fresh and have no F row).
  2. A listed order on the side opposite the entry's aggressor is that entry's outright lots: `Buy`/`Sell`.
  3. Every other listed order (under a no-aggressor entry, or on the aggressor's own side) is leg lots on the side it rested:
     `LegBuy` if it was an ask, `LegSell` if a bid. The own-side case is real: 18 lots on ZL on 2026-11-24.
  4. An aggressor entry's lots less its outright lots and its own-side leg lots are implied: `ImpliedBuy`/`ImpliedSell`
     (corrected 2026-12-09; it was size less outright, which counted the own-side legs twice). The entry's size counts
     everyone on the aggressor's side at the price, so own-side orders filled through the spreads are inside it: on ZL on
     2026-11-24 (security 42013109, TransactTime 1795502927717015287) a `Buy` of 5 listing three resting 1-lot bids, with no
     seller in that book, is `ImpliedBuy` 2 + `LegSell` 3, not 5 + 3. Every entry prints exactly its size; the lots listed
     after the aggressor's own order (outright plus own-side legs) above it are a bug (the converter throws).
     Evidence: Databento, 98 ZL days, 681 entries with own-side fills, the aggressor's own row (where listed, 45 of them)
     equal to size less outright less own-side every time; ILink3 on the wire, 19 such entries in 40 hours of channel 340,
     every one with outright 0 and the aggressor's LastQty exactly that remainder. A grains case: of 5,806,331 aggressor
     entries on 318 in the same hours, none had an own-side fill.
  5. A no-aggressor entry whose orders rested on both sides: `Auction`. One side only is a leg (step 3), the one-sided prints
     of an opening uncross included. Why per entry: two side-N entries of one TransactTime in different packets (ZLF7-ZLH7,
     13:09 CT, 13 lots filling bids then 1 filling asks) are two legs, and pooled they looked like an auction. On the wire
     (ILink3, grains opens and reopens on 2026-12-07 and 12-08, channel 318's reopen) a both-sided entry of size q lists
     exactly 2q, buys equal to sells, a one-sided one exactly q, and none lists between.
  6. One `Trade` per kind, in the order outright, implied, leg, at the entry's exchange timestamp. Live, every entry goes
     out at the end of the packet it is read in (the user's decision, 2026-12-11, replacing the wait of 2026-12-07): lots
     whose orders are not listed yet count as outright (`Buy`/`Sell`) and come off the book, and nothing corrects them when
     the rest of the list arrives (its orders are dealt from the queue and dropped); a no-aggressor entry's unlisted lots stay
     `None`. Why: on a sweep the trade must move the book before CME's book messages, which follow it by a median 0.42 to
     0.58 ms (channels 310, 318, 326; 0.9 ms on grains 340, 1.2 ms on FX 314), and the list's continuation comes about
     10 µs after the first packet. A trade only removes lots, so an early outright label can make the book thinner for that
     half millisecond, never crossed, and the event's close restates every traded price. Late aggressor entries whose
     unlisted lots were partly implied (ILink3): 310 0 of 776, 318 3 of 6,095 (15 lots), 326 0 of 39 in 52 hours; 314 28 of
     51 in 12 hours; 340 258 of 271 in 40 hours. Backtests keep the full list's label (the user's decision, 2026-12-11): the
     converter labels every lot from the entry's whole list, so the simulator never fills a queue with implied lots that live
     showed as outright for half a millisecond. Live and backtest labels differ only on those late entries.
  A listed order's side comes from the order table: live the CME server's, seeded from the market-by-order snapshot, in
  backtests the converter's. An order the table does not hold keeps its lots (live: its side from the best bid/ask before the
  event; Databento: the F row's own side) and is counted as a `GhostFill`, one counter per channel live, one per conversion
  in the converter; after a seeded start a non-zero count is a table bug. A no-aggressor entry's lots that no listed order
  covers stay a `None` print and are counted (`UnlistedTradeLots`, 0 on ZL that day). On ZL on 2026-11-24 (Databento, per entry): 183,791
  aggressor lots = 151,617 outright + 32,156 implied (17.5%) + 18 own-side leg lots; 64,272 leg lots under one-sided side-N
  entries; 23 auctions of 661 lots. Pooling by TransactTime gave 27 lots the wrong kind. The converter's staging run of that
  day (cataloged instruments only, so no butterflies, user-defined or ZL-MZL spreads) matched an independent scan of the raw
  file lot for lot: outright 151,121, implied 32,093, legs 62,240, auction 22 entries / 660 lots, 0 GhostFills, 0 prints in
  the wrong array. Under step 4 before its correction it read implied 32,111: the 18 lots are the 6 entries' same-side fills
  the raw file shows, and nothing else moved. ILink's earlier structural rule (98.6% agreement) is replaced by this one.
- **Tick files.** A print stays `MarketByOrderAction.Trade`; its side byte holds the `AggressorSide` (`Order.AggressorSide`,
  `Order.NewTrade`). Files written before this hold only `Buy` (bid array), `Sell` (ask array) and `None`. YM, RTY, NQ, NKD
  and EMD on 2025-11-25 were counted, and every changed path (book, simulator, own-order filter) treats those three as before.
  A seller's print (`AggressorSides.IsSeller`: `Sell`, `ImpliedSell`, `LegSell`) rides the ask array, every other print the bid
  array. The Databento converter applies the rule from Databento's T and F rows (each F row follows the T row whose orders it
  lists); no fill rows go into the file, and the add, reduce and cancel rows do not change. All history is re-converted with
  the contract-month migration.
- **The simulator.** Pass 1 of a market-by-order message handles one kind at a time, in live's order (`Buy`, `ImpliedBuy`,
  `LegBuy`, then the same for sells), each published as its own `Trade`. `OnPrint` is the one step for a print at one price,
  shared with replayed `Trade` files: a trade that took lots goes through the queues (`OnTrade`), an implied one only joins the
  published trade. So our simulated orders fill on outright and leg lots, never on implied ones, and a leg's queue moves the
  moment its trade arrives. `None`, `Auction` and `Hidden` prints are not published, as before. A leg print is a historical
  trade on its side, so it also decays that side's Mask; a masked recorded order at our price can then cross our resting
  order. Checked on the converter's staging ZLZ6 file for 2026-11-24 with the Testing strategy:
  - the simulator saw every print in the file, per kind, lot for lot;
  - of 167 maker fills, 54 came from an outright print, 61 from a leg print only, 45 from a logged cross (2 of them beside an
    implied print, which filled nothing), and 7 from both;
  - none came from an implied print.
- **Own orders.** `OwnOrderFilter` shares our resting orders' recorded fills with the prints that took lots from their side
  (`Buy`/`Sell` and now `LegBuy`/`LegSell`), and finds our aggressive orders' prints by `GetSign` (outright and implied).
- **Open.**
  - Overflow (decided 2026-12-07: wait, rule step 6): CME sends a long order list on in later template-48 messages, in later
    packets, with the same TransactTime (2 of 1,991 trade messages on grains, 11 of 71,930 on channel 318, none on ES, 6 to
    30 µs later), dealt from the event's one queue (step 1). Each entry is sent once its own orders are in, so only an
    overflowing sweep's tail waits; the converter stamps each entry with the packet its orders completed in (Databento: 254 F
    rows in 91 ZL trades, 2.2 to 17.1 µs later). No C++ reads the order list yet (P71, P76).
  - Step 1's first order is the aggressor's own: verified on ILink3's recordings (2026-12-07 00:16 to 12-08 16:05 CT), all
    6,150,966 aggressor entries on 340 and 318. It is never a resting order on the opposite side; 6,088,546 were never seen
    resting in the recording (no snapshot read, so a few may have rested before it began), 62,420 had rested on the
    aggressor's side first; its LastQty is q less own-side lots in every one.
    A check at the first production restart can confirm nothing changed.
  - Acceptance test: one full recorded day of MDP3 (channels 340, 318, 310) run through the CME server's code offline, against
    the Databento conversion of the same day; every Trade's side and levels identical per instrument and exchange time. Needs
    the user's OK to record.
  - Our own live aggressive order filled through implied takes leg lots in other books; the filter works per instrument, so
    those leg prints still fill the simulated queues there.
  - Not about implied: ZL matches by CME's Configurable algorithm (K), not first-in-first-out. The simulator fills by it since
    2027-01-02 (see "Pro rata matching").

## Implied volume: a ladder shows what the linked books make (2026-12-29)

While the exchange matches implied prices in a spread (`InstrumentState.IsImpliedMatching`), an order there also trades through its legs' books. The ladder shows that
volume on rows of its own (the user's).

- **What it is.** `Spread.NewImpliedMarketByPrice(the legs' books)`: what an order would trade through the legs, price by price, each resting lot of a leg used once.
  Example, long March and short May: March is bid 540.25 for 50 and May offered at 440.00 for 50, so 50 can be sold at 100.25. When one leg's level is used up, its next
  one takes its place. Only for legs of the spread's own product, as the band ("Tick limits").
- **Units.** A leg's price counts times its weight and the ratio of the two `DisplayFactor`s: the calendars of ZQ, SR1, SR3, TBF3 and TI3 are quoted in basis points, their legs in percent.
- **Between two of the spread's ticks** it trades at the worse one, a bid down and an offer up (euro, 9 of 9 recorded trades, 7 to 11 Dec 2026).
- **The link button** (2026-12-30, the user's; it replaced two buttons made earlier that day) steps the ladder through three: the implied volume only while the exchange is matching it
  (blue, the default), hidden (gray outline), and always (orange): also while the exchange is not matching it, when nobody can trade it. What comes through a spread is being matched while
  `IsImpliedMatching` is on both in the spread and in the ladder's own instrument (`LadderWidget.IsShowingImplied`). The rows look the same either way. Saved with the layout; an older layout
  opens with the default.
- **An outright's ladder** (2026-12-30, the user's) shows what each calendar it is in makes with that calendar's other month
  (`Spread.AddImpliedMarketByPrice`), added up over the calendars listed on the server; no lot counts twice, since each has a
  different other month. Example, gold on 2026-11-05 at 16:18:05 UTC: Dec is bid 4,110.7 and Dec less Feb offered at -33.5, so Feb is
  bid 4,144.2, where Feb's own book shows 4,143.2. CME does trade it: from 2 to 7 November 2026, 6,468 lots took a price in GC Feb27
  through spreads and 3,153 took its own orders. Against the trades printed as implied in an outright on one day, from three of its
  calendars: GC Feb27 839 of 861 had all their lots at the computed price and SI Mar27 801 of 811 (5 November), ZC May27 164 of 251
  (9 December; the grains also trade through butterflies and condors, below).
- **A spread's ladder: only its two outrights.** CME also implies through other spreads. Of 1,405 implied trades in ten grain and livestock calendars (8 to 10 Dec 2026), 901 came from the
  two outrights alone, 503 needed a butterfly or a condor and 1 is unclear; none came from other calendars, with or without outrights. The server lists futures and
  one-to-one calendars, so those other spreads are not there to read, and what is shown is the least there is: where a trade took a whole price, CME had exactly this at
  the best implied price 496 times of 596, and more the other 100 times.
- **The rows.** At one price, going away from the market: my first order with the regular volume, my further orders, then the implied volume, dimmer and in italics. A price
  with implied volume only has that row only. In a first in, first out market the implied lots do trade last (crude and natural gas, 4,155 of 4,171 prices); in
  grains and livestock (40% first in, first out, 60% pro rata) they share with the regular ones, and stand behind all the same.
- **Collapsing the empty prices** (2026-12-31, the user's; it replaced hiding those between a spread's whole ticks). Every ladder has a second title-bar button that steps through every
  price (the default), ×5, ×10 and fully collapsed, where no empty price has a row (`LadderCollapse`). It shows the step as a price, 25 or 50 for BTC in 5s, and a long title is cut short to make room for it
  (`WidgetContainer`). At ×5 an empty price has a row only at a multiple of 5 ticks; a price with volume, implied volume or my order always has one.
  64 of the shown steps a side, and all between the bid and the offer. Saved with the layout, by name. Example, BTC in 5s, bid 49,140 and offered at 49,235: 18 empty rows between them, 4 at ×5
  (49,225, 49,200, 49,175, 49,150), 2 at ×10, none fully collapsed.
- **The view stays on the market's middle.** Rows come and go above it, and each would push every price down a row, so `LadderWidget` moves the scroll by as many. For
  every ladder, an outright's too: it is now held on the middle of the bid and the offer, not on the offer, and my further orders no longer move it.
- Worked out in the GUI at each refresh, from the books on the server or a remote desk's copy of them. The order window's small ladder shows the spread's own book only.
- **Residual:** 64 of the spread's ticks a side, as in every book. The legs are read one after the other, so for one refresh a number can mix two moments.

## Implied quote: the tightest price through the spreads (2026-12-30)

The user's. A strategy that trades calendars holds months whose own books are nearly empty while the calendars are tight, so a
profit marked at each month's own mid means nothing.

- **What it is.** `Instrument.TryGetImpliedQuote(out ImpliedQuote)`: on each side the best there is, the instrument's own book or any
  chain of calendars and outrights linked to it. Prices, never ticks, since a spread and its legs can tick differently; and the lots on
  each side, the least that any book on the chain holds at its best price. It counts whether or not the exchange matches implied
  prices now: it is a fair price, not one to be filled at.
- **Example**, GC Feb27 at the time above: its own book is 4,143.2 bid and 4,146.4 offered. Dec is 4,110.7 / 4,111.0 and Dec less Feb
  -33.6 / -33.5, so through Dec it is 4,144.2 / 4,144.6. The implied quote is 4,144.2 / 4,144.6.
- **How.** Selling an outright turns its contract into cash; selling a calendar turns its long month into its short one. So each book
  links two contracts, or a contract and cash, at a price: its bid one way, its offer the other. The bid is the most that selling the
  instrument fetches along any chain, the offer the least that buying it costs. Each link is tried both ways until none makes a chain
  better (`ImpliedNetwork.GetBestChain`). A chain never returns to a contract it has been at: books that disagree for a moment would
  pay for going round and round. When they do, bid and offer can cross for that moment; the mid stays between them.
- **Which spreads.** `Instrument.Spreads`: a spread adds itself to its legs' lists as it is built, which is when it is first subscribed.
  A strategy's process so uses what it subscribed. A GUI builds every instrument listed on the server first
  (`ServerContext.BuildInstruments`). Only calendars (`Spread.IsCalendar`: two months of one product, one for one): across products a
  spread is not quoted as its legs' difference.
- **Which books.** A strategy's own; a GUI's are the server's (`Context.TryGetImpliedQuote`). The two agreed on 32,818 quotes of 32,818.
- **What marks to it.** `Position.ImpliedProfit`: the profit series, the Positions widget and the ladder's header. `Position.Profit`
  still marks at the instrument's own book, because strategies read it for their own loss stops, one on its hot path.
- **Cost.** Which book links what is worked out once (`ImpliedNetwork`, one per instrument asked) and again after a new spread; asking
  reads the books and searches, and allocates nothing. The profit series asks for every position from its first pass, flat ones too, so
  live no network is built in the middle of trading. Measured (.NET 10 JIT, a busy Threadripper): 0.07 us with no spreads; 0.6 to 1.1 us
  with 10 months and 19 calendars (29 books, 232 comparisons); 4 us with 16 months and all 120 calendars between them; 21 us with every
  gold month and calendar in the catalog, 36 and 626.
- **Checked** against every path there is, tried one by one, on 6,000 small networks of gold months and calendars with random quotes and
  empty sides. Books that agree: 48,896 quotes, all the same. Books that disagree by up to 1.0 each: 48,690 the same, 293 looser by at
  most 1.80 (the best chain through a contradiction is not always found), none better than a path.
- **Result**, on the metals calendars' backtest of 2 to 5 November 2026: 5,760 minutes, the book marked each minute three ways.
  At each month's own book, as before: -796,917 to +564,236 dollars, up to 796,616 away from what the spreads made (each spread
  marked at its own book), 573,042 in one minute at worst, and a held month without a mark in 5,668 minutes. At the implied quote: -921
  to +74, never more than 122 away from what the spreads made, at worst 180 in one minute (the spreads' own worst 164), and without
  marks only while the market was closed (240 minutes). GC Dec27's own book was 418.58 wide on average, its implied quote 0.70.
- **A backtest's leg prices** (the user's choice, 2026-12-30). A simulated spread fill books its second leg at the middle of that month's
  implied quote, rounded to its tick, and derives the first from the spread's price (`ServerSimulator.FromExchangeToNicToClient_Fill`). It
  was that month's own mid, 0 when its book was empty: GC Feb28 was sold at 0.00 and Dec27 bought at -30.60, and GC Feb28's own profit
  read -858,564 to -413,158 dollars; now -31,114 to -221. No order moves, and the root's, the group's and the book's totals are the same
  to the cent, since a leg price only moves profit from one month to the other. Live, CME sends the leg prices.
  Declined: CME's own rule, the month that traded last at that trade's price and the other derived (its page for silver calendars). The
  prices CME assigns are in no recorded data: GC Dec26-Feb27 traded 1,343 times against its own orders on 3 November 2026 with no print
  in either month at the same time.
- **Not covered.** A month linked to nothing quoted has no implied quote and no mark, and a backtest books its leg at its own mid as before.

## Refused ticks: the book counts them (2026-12-07)

A `MarketByPrice64` applies an update only if it is not older than the last one it applied (`ExchangeTimestamp`; an equal
time is applied). An older one is refused. That rule stays: it stops a stale message overwriting newer data. What changes is
that a refusal is no longer silent.

- **The count.** `MarketByPrice64.RefusedTickCount` (an `int` after `NicTimestamp`) counts every refused tick. `TrySet` and
  `TrySetAsDeltas` share one helper, `TryStamp`, that either stamps the three times or refuses and counts; `OnTrade` goes
  through `TrySetAsDeltas`. The book's own writer is the only writer (the server's CoreGroup thread for the shared row, under
  its lock). The count survives `Clear` (a snapshot) and starts at 0 when the instrument is allocated
  (`Context` writes a new `MarketByPrice64`).
- **Why it matters.** A refused removal leaves a level the exchange no longer has: bid 6000.25 × 5 stays, the asks come down
  to 6000.25, and the book is crossed with nothing to say why. Before the count, nothing recorded the refusal.
- **What a non-zero count means.** A bug in the builder that fed that instrument. CME never sends an instrument's updates out
  of time order: packets are applied by sequence number, and A/B duplicates and replays are dropped by sequence, not by time.
  Every refusal seen on CME production came from our own builder stamping a book ahead of time: snapshot recovery stamped it
  with the snapshot packet's send time, and a trade published partway through a packet carried a later stamp than the book
  message after it. The CME server now keeps a per-instrument monotonic stamp; replays show 0 refusals on 318 and the
  grains, and its 15 crossed-book resyncs on 318 are gone. The count guards every source alike (Databento backtests, future
  feeds).
- **Who reads it.** It sits in the book row in `<server>/MarketsByPrice`, so the CME server's health output, a GUI or `od` on
  the box reads it there. A strategy's own book counts its own refusals the same way.
- **Layout.** `MarketByPrice64` grows 4 bytes, so the shared array's row does too: the C# and C++ servers and every client
  deploy together (C++ P69; bundled with the next CME production restart, which already breaks the layout).
- **Order change in `TrySetAsDeltas`.** The snapshot check now comes before the time check. A snapshot passed there is a
  misuse either way, so nothing that worked behaves differently.

## The future header carries the contract's own month (2026-12-05)

(Superseded the same day by "Instruments: definitions, periods, names and venues": the three byte fields became the
8-byte `ContractPeriod` inside `FutureDefinition`, and the name itself is now the contract's period.)

CME names a contract by its contract month (tag 200: `YYYYMM`, `YYYYMMDD` for a daily or weekly contract), not by its
last trade date, and the two differ: CLF7 is the January 2027 crude contract and last trades on 2026-12-21; SR3U6 is the
September 2026 SOFR contract and last trades on 2026-12-15. The header had only the last trade date (`MaturityDate`).

- `FutureHeader` holds it, after `IsFrontMonth`: `ContractYear` @145 in years since 2000 (27 for 2027; a byte holds
  2000 to 2255), `ContractMonth` @146 (1 to 12) and `ContractDay` @147 (its day for a daily or weekly contract, 0 for a
  monthly one). All three 0 means not stamped. `FutureHeader` grows from 145 to 148 bytes, inside the 256 it overlays;
  nothing moves.
- Why the future's header and not every instrument's (the user's, the same day; first built in `InstrumentHeader`'s
  three reserved bytes): only a future has a contract month. A spread's identity is its legs and an FX pair has none,
  and `FutureHeader` already owns the future's own dates. An option's month will need its own fields anyway, since
  CME's option months carry week codes (`2026-12w1`) a day byte cannot hold.
- `InstrumentDetails.ContractYear`, `ContractMonth` and `ContractDay` carry it in the catalog as the full year, the month
  and the day (Databento's `maturity_year`, `maturity_month`, `maturity_day`), 0 until the import writes them. The
  simulator copies them into a future's header, beside `MaturityDate`; a file without them leaves the three at 0.
- Nothing reads them yet: names, short symbols, month filters and expiry logic still use `MaturityDate`. They are the
  ground for naming contracts by contract month, a change not made here.
- Verified in a scratch program on the built libraries: `FutureHeader` 148 bytes and `InstrumentHeader` 128; CLF7 (last
  trade 2026-12-21) published with contract month 2027-01 reads year 27, month 1, day 0 from its future header; a daily
  published as 2026-12-10 reads 26, 12, 10; a catalog file without them reads 0, 0, 0; the future header's JSON names
  the three, and the instrument header's holds neither them nor its reserved bytes.

## Fees: a file per product, stamped on its headers, taken out of profit at each fill (2026-12-04)

The header had two fee fields and nothing filled them, and no profit figure knew a fee. Now the server owns the fees,
and every fill pays them.

- `<server>/Fees/<exchange> <root>.fees` (`XCME ES.fees`), one file per product: every expiry of an
  exchange's root pays the same fees. It is static JSON, the whole of a `Fees` struct (`Data/Fees.cs`): `Exchange`,
  `Root`, `ClearingFee`, `ExchangeMakerFee`, `ExchangeTakerFee`, each for one contract and in dollars whatever the contract quotes in. The
  exchange charges one fee when our order was the passive one and another when it took liquidity; a negative fee is a
  rebate. `Context.FeesDirectoryPath` and `Context.GetFeesFilePath(directoryPath, exchange, root)` name the folder and
  the file; the folder is made with the context's others.
- `InstrumentHeader` carries `ExchangeMakerFee` @84, `ExchangeTakerFee` @92 and `ClearingFee` @100 (the single
  `ExchangeFee` of 2026-11-17 is gone). `ServerContext.OnInstrumentHeader` stamps all three on each header as it is
  published, from `GetFees(exchange, root)`: the file is read at the product's first header and kept in
  `_feesByExchangeAndRoot`, so a product with forty expiries reads its file once. A header's builder (the simulator,
  the CME server) leaves the three fields alone.
- No file means no fees: all three are 0. A file whose `Exchange` and `Root` are not the product it is filed under is
  refused loudly, naming the file (a copied file that was never edited). An edit to a file takes effect at the next
  server start.
- **A spread pays its legs' fees (2026-12-28).** Its header's three fees are its legs' own, each times the leg's contracts in one
  spread (`ServerContext.NewSpreadFees`), so a spread row's fees and profit after fees equal its legs' added up. Before, it took
  its root's file as if a spread were one contract. Why the legs and not the file times the contracts: the legs may be on two
  roots with different fees (SR1 minus ZQ: 0.34 + 0.31 = 0.65, not 2 × 0.34), and a spread's root may have no file (NOB). A file
  for such a root is not read. Example: ZC with maker 0.40, taker 1.38, clearing 0.15: a calendar carries 0.80, 2.76 and 0.30, a
  1 by 2 carries 1.20, 4.14 and 0.45.
  - **A spread's legs are published before it, in simulation and live alike (the user's, 2026-12-28).** `OnInstrumentHeader` reads the legs'
    headers, so a spread whose leg is not published yet throws. The simulator always had this order. The CME server published in catalog
    order, a spread by its nearer leg's expiry, so 101,165 of 102,183 spreads in Production's week of 2026-12-20 came before one of
    their legs (HFT_cpp's count): it must first hold back all products' spreads until every other instrument is published. Header ids move, which nothing keeps: they are a run's
    own, and the week's files find an instrument by its exchange id or symbol.
  - A leg charged in basis points throws too. A basis-point fee depends on its leg's price, which a spread's header cannot hold.
  - Position rows are not restated: a spread row saved before this keeps the fees it booked.
  - Verified in a scratch program, 11 checks, all passed, the ones on spreads failing on the code before: the figures above; ZC minus ZQ; a
    spread root with no file; both refusals, which publish no row; and through `Server.OnFill`, 2 spreads bought (maker) and sold
    (taker) a point higher: 100.00 on price less 7.12 and 1.20 reads 91.68 on the spread's row and on its legs together (95.84 before).
- At each fill `PositionHeader.OnFill(in fill, instrument)` works out the fill's two fees — contracts ×
  `Instrument.GetExchangeFee(fill.FillType)` (the maker's for a `Maker` fill, the taker's for every other, an `Auction`
  fill included) and contracts × the header's `ClearingFee`, both dollars already, so no rate is applied (the user's:
  fees are in dollars; only the price profit converts) — adds
  them to the row's `ExchangeFees` and `ClearingFees`, and takes both out of `RealizedProfit`. So `RealizedProfit`, and
  every profit figure built on it, is after fees; the two totals say how much of it was fees, negative meaning earned.
  A `Transfer` fill pays nothing: the server moved a position between two books and nothing traded. Both rows a fill
  touches (the server's and the strategy's) do the same.
- Example, ES with maker 0.40, taker 1.38, clearing 0.25: a maker buy of 2 at 6000.00 then a taker sell of 2 at 6001.00
  earns 100.00 on price and pays 0.80 + 2.76 in exchange fees and 1.00 in clearing fees, so `RealizedProfit` reads 95.44,
  `ExchangeFees` 3.56 and `ClearingFees` 1.00.
- `PositionHeader` is 128 bytes, two cache lines after its row header (a shared-array row's value starts on a cache-line
  boundary): the first 64 hold what the order path reads, ending with `AlgoStatus` @56 and seven reserved bytes; the
  second starts with `ExchangeFees` @64 and `ClearingFees` @72 and is otherwise spare. The row's length in its shared
  array goes from 128 to 192 bytes, so a server that still holds the old position regions must have them deleted while
  stopped. Position file lines carry the two totals by name, so they survive a restart; an old line reads 0 for both.
- The Positions widget has ExchangeFees and ClearingFees columns; its Profit and Realized columns are after fees.
- A strategy that subtracts its own fee estimate from these profit figures now counts fees twice wherever a fees file
  exists.
- Per fill, on the server's CoreGroup thread: two more multiplies and three more adds per row, no allocation.
- Verified in a scratch program on the built libraries, 14 checks, all passed: the folder and file name; the first ES
  expiry carries maker 0.40, taker 1.38, clearing 0.25, and the second carries them with the file deleted in between;
  a product with no file reads 0; NIY, a yen contract, carries a maker rebate of −0.30 dollars; a file filed under XCBT
  ZC that names XCBT ZS is refused. Then, on the server's own position row, as `Server.OnFill` applies them: a maker buy
  of 2 (exchange 0.80, clearing 0.50, realized −1.30); a taker sell of 2 a point higher (3.56, 1.00, 95.44); a transfer
  of 3 (unchanged); an auction sell of 3 (7.70, 1.75, 90.55); the position's profit reads 90.55. On the yen contract at
  a rate of 0.0064: a maker buy of 1 reads exchange −0.30, clearing 0.20, realized 0.10, with no conversion; a taker
  sell 10 points higher adds a price profit of 10 × 500 yen × 0.0064 = 32.00 and reads 0.65, 0.40, 30.95. Layouts
  measured: `PositionHeader` 128 with the offsets above; a position line's JSON round trip
  keeps both totals, and an old line reads 0 for both. Not driven by a live exchange fill: the three call sites in
  `Server` and the transfer dialog pass the instrument and compile.

## Fees per contract or in basis points (2026-12-05)

(Offsets superseded the same day by "Instruments: definitions, periods, names and venues": the three fees are at @96, @105
and @114. Everything else below stands.)

Forex venues and their clearers charge basis points of the traded value, not dollars per contract. Each of the three fees
is now a `Fee` (`Data/Fees.cs`): a `Rate` and a `FeeType`, `PerContract` (0, the rate is dollars per contract, as before)
or `BasisPoints` (1, the rate is basis points of the fill's dollar value). The file, the header and the fill all carry the
same struct.

- File: each fee is an object, `"ExchangeMakerFee": { "Rate": 0.2, "FeeType": "BasisPoints" }`; a fee with no `FeeType`
  is per contract. No fees file existed before this change, so nothing had to be converted.
- Header: `Fee` is 9 bytes, packed (`Rate` @0, `FeeType` @8): `ExchangeMakerFee` @84, `ExchangeTakerFee` @93,
  `ClearingFee` @102, type bytes at @92, @101 and @110. Why packed: three 16-byte aligned fees need 48 bytes and the header
  has 44 from @84; the second and third rates sit off alignment but inside one cache line, and measured no slower.
- Fill: `PositionHeader.OnFill` works out one contract's dollar value at the fill price, `Instrument.GetValue(price)` (the
  point value in dollars, so a yen contract's value is converted), and each fee's `Fee.GetCost(contractValue)`: the rate
  for a per-contract fee, rate × 0.0001 × |value| for a basis-point one. Contracts × cost is what the row banks, as before.
  `Instrument.GetExchangeFee(fillType)` returns the maker's or the taker's `Fee` by reference.
- Example, 6E (point value 125,000) with maker 0.2 bps, taker 0.3 bps, clearing 0.10 per contract: a maker buy of 3 at
  1.0850 pays 3 × 135,625 × 0.00002 = 8.1375 and 0.30 clearing; a taker sell of 3 at 1.0860 pays 3 × 135,750 × 0.00003 =
  12.2175 and 0.30. The price profit is 375.00, so `RealizedProfit` reads 354.045.
- Per fill: one predictable branch and, for a basis-point fee, two multiplies. Measured with BenchmarkDotNet on the fee
  lines of `OnFill` over 1,024 fills: 2.09 ns before, 1.99 ns per contract, 2.28 ns in basis points; no allocation.
- Verified in a scratch program on a copy of the repo, 16 checks, all passed: `Fee` 9 bytes, the header 128 with the fees
  at @84, @93 and @102; the cost of 0.2 bps on $135,625 is 2.7125, a negative value charges on its size, a negative rate
  is a rebate, an empty fee costs 0; a written file names the type and the rate and a hand-written fee with no type reads
  as per contract; headers carry their product's fees and a product with no file has none; on the server's own position
  row, ES per contract reads 3.56, 1.00 and 95.44 exactly as before; 6E reads the example above; a transfer pays nothing;
  NIY at 2 bps of 50,000 × 500 yen × 0.0064 = $160,000 pays 32.00.

## Template server: every backtest server starts from CME_Template (2026-12-15)

A backtest server's folder used to start empty: no fees, no rate for any currency but the dollar (so a yen contract was
refused at allocation), and rate limits and message efficiency at the simulator's maximum. Every new server name had to be
set up by hand, and Ags's three Forex servers each held their own copy of the same ten fee files.

- `S:\Servers\Simulation\CME_Template` holds the files every backtest server needs. `Scenario.TemplateServerName` (default
  `"CME_Template"`) names it. In simulation only, `Scenario.Start` copies, before `BuildSimulation`, each template file the
  scenario's server does not have yet, folders included. A file the server already has is kept: a server's own fees (Ags's
  Forex), its own message-efficiency lines. A file added to the template reaches every server at its next start; to take
  a changed template file, delete the server's copy. A missing template throws, naming the folder. Live servers are not
  touched. `ServerSimulator` still seeds `CoreGroups\Simulation.coregroup` itself, so a simulator built without a scenario
  (`Simulator/Program.cs`) runs as before.
- **Fees:** 495 files, one per root of the backtest catalog (`D:\Cold1\InstrumentDetailsStaging\Databento-NoSchedule`, 514
  roots) that the CME Group schedules in `S:\CME\Fees` price: CME 2026-11-23, CBOT 2026-12-01, NYMEX/COMEX 2026-12-07.
  - Exchange fee: the first member tier's Globex rate, in the product's futures column, per contract, maker and taker the
    same. A TAS code uses the tier's Globex TAS rate and a BTIC/TACO/TMAC code its BTIC row. This is the rule Ags's files
    already followed (6E 0.34, M6E 0.05; the template's copies are byte-identical to his).
  - Clearing fee: 0.03 for micros, nanos and spot-quoted futures, 0.15 for the rest (the user's).
  - The full mapping, with each rate's sheet, column and row, is `S:\CME\Fees\CME_Template fee mapping 2026-12-15.tsv`.
  - Readings of merged or tiered cells: Nikkei/TOPIX and the 20- and 30-year Treasuries take the merged member cell (NIY
    0.80, ZB and UB 0.14, every Treasury TAS 0.17). A fee that falls with time to expiry takes its nearest tier (GIE, H2O,
    AST, AQT, the Bloomberg indices). A waived fee keeps its scheduled rate (European dairy EBT and ESP 0.51, HRS 0.30),
    because a fees file holds one rate for every day and the waivers cover only part of the history.
  - No file, so no fees, for the 19 roots no schedule prices: CME's test products (06E, 0HE, 0NANH, 0NI, 0SR) and the other
    0-prefixed codes that no Globex reference lists (00C, 00N, 0YM, 0ZQ, 0GC, 0OZ, 0CJ, 0CU, 0NG, 0UL), plus GD, LVE, OSF and
    NNE, which have no column or row in any schedule.
- **ExchangeRates:** one line per currency, for every G20 currency and every fiat currency in `Currency` (21 files). The ECB's
  reference rates of 2026-12-14, and exchangerate-api's of 2026-12-15 for CNH, ARS, RUB and SAR, which the ECB does not
  publish. The two sources agreed to within 0.5%. A replay values each currency at that rate on every day.
- **MessageEfficiency:** the 244 files of `S:\CME\MessageEfficiency`, CME's benchmarks per product group. A group without a
  file starts at the simulator's maximum limits, as before.
- **RateLimits:** empty, so the `Simulation` CoreGroup runs at `RateLimit.GetMaxLimits`, as before.
- `Currency` gains the rest of the G20's currencies, appended: INR 19, BRL 20, KRW 21, IDR 22, ARS 23, RUB 24, SAR 25,
  TRY 26. No instrument pays in them yet. The rate array is already 32 rows, so the Mirror's layout does not change.
- Verified 2026-12-15 on a brand-new server, `ClaudeTemplateCheck`, one day (2026-12-10), quoting ES, MES, NIY and 6E Dec26.
  The server received 495 fee files, 21 rates and 244 message-efficiency files. An `XCME MES.fees` planted before the start
  (9.99) was kept. NIY, which pays in yen, was allocated. Each position's fees equal contracts traded × its file's rates: ES
  7,841 × 0.40 = 3,136.40 and × 0.15 = 1,176.15; 6E 167 × 0.34 = 56.78 and × 0.15 = 25.05; NIY 415 × 0.80 = 332.00 and
  × 0.15 = 62.25; MES 7,181 × 9.99 = 71,738.19 and × 0.03 = 215.43. A missing template refused to start, naming it, and
  created no server folder.

## Market by price from orders (2026-12-06)

A strategy reads `MarketByPrice64`: each side's best price and the 63 ticks behind it. A market-by-order feed (Databento's
MBO in backtests, CME MDP3's order book live) says which order moved, not what a level now holds, so something has to turn
order events into level totals and those totals into the 64-tick book. That is `MarketByPriceFromOrders` (`Data/
MarketByPriceFromOrders.cs`).

- **Full depth.** Each side keeps every level's total (`PriceLevelsByTicks`): an array over 131,072 ticks centred on the
  side's best price at the last snapshot (or its first level), an occupancy bitmap that finds the next level in a few word
  reads, and a short list (64) for a level outside the array. An add puts its lots on its level, a reduce or a cancel takes
  them off; a print moves nothing (the feed states the resting side's change as its own event).
- **The book.** After each event the level's new total goes into the `MarketByPrice64`. When the event empties the book's best
  level, the window moves to the next best and reaches further than before. Every level between the old window's far edge
  and the new one's is put back from full depth, and the next best is found in full depth when nothing was left in the old
  window. A book fed only the levels that change misses those levels until they happen to change: on EMD on 2025-11-24 the old
  path had a wrong best level 71 times and a wrong level among the best ten 65,779 times; NKD lost only its farthest level.
- **Snapshot.** Both sides are rebuilt from scratch and the book is filled from full depth. A snapshot comes in one message
  (the recorded feed) or in parts, as CME's order-book snapshot feed sends it: `BeginSnapshot` empties full depth and the
  book, centring each side's array on the best price the caller knows (CME's 10-level book) or, when it passes none, on that
  side's first order; `AddSnapshotOrders` adds one side's orders per call; `EndSnapshot` fills the book and makes it valid.
  The one-message snapshot is those three calls. The book is not valid while a snapshot loads; a part that cannot go in, or
  a `Reset` before the end, leaves it empty and not valid until the next snapshot.
- **A feed it cannot apply.** A level going negative, an unknown action or a 65th far price empties the book and sets
  `IsValid` false until the next snapshot, so nothing quotes off a wrong book. `RecordedMarket` turns that into an exception
  naming the contract and the time: a recorded file that does this is broken (see "Broken tick data"). `Reset` does the same for a fault the feed handler sees
  itself: a packet gap, a channel reset, or the book disagreeing with the exchange's own 10-level book.
- **The simulator.** `InstrumentSimulator` keeps the recorded market's own 64-tick book (`RecordedMarket`, without our orders) and passes every
  level the converter writes, refills included, through a struct receiver (`IPriceLevelChanged`, no delegate) into the
  update it already runs through the MBP pipeline. A snapshot goes through as the converter's book. `GetMarketQuantity`
  reads full depth from it. `MarketByPriceByOrder` and `SideByPriceByOrder` are deleted.
- **Live.** The class is hot-path grade: no allocation after construction, no lock, delegate or exception per event. The C++
  CME server ports it to turn MDP3's order book into the book it publishes (P66). The book is outright only: MDP3's order
  book has no implied orders, and no implied prices are published today. The feed handler keeps the order-id table (each
  live order's side, price and quantity) and turns MDP3's actions into the class's events: New is an add; Delete is a cancel
  of the order's whole remaining quantity; a Change to a smaller quantity at the same price is a reduce by the difference;
  a Change of price, or to a larger quantity, is a cancel at the old price and an add at the new (the order loses its
  place, as at CME).
- **Prices at the ends of the int range (2026-12-07).** The array's offset (`ticks − _baseTicks`) and the book window's far
  edge (`best ± 63`) are worked out in 64-bit, and the array's first ticks are clamped so the whole array stays inside the
  int range. In 32-bit they wrapped: a bid at `int.MinValue + 10` beside an ask at `int.MaxValue − 10` landed in the wrong
  slot, and the walk in `Fill` or `Refill` went round for ever, hanging `EndSnapshot`. No real contract trades near ±2.1
  billion ticks, so only a garbage price reaches it; the fix keeps the live feed thread from freezing on one. Found by the
  C++ session (its §29); in scratch the case that hung gives the right bests, before and after both are cancelled, and
  ordinary prices give the same book as before. The converter keeps a resting order priced outside the int range out of
  the book and counts it per day, and throws only on a trade there (Databento session, 2026-12-10; live CME has the same
  rule). Before that it threw on any such price (2026-12-07), and before that it wrapped one: the recorded M6E file shows
  a crossed book for the 22 hours a 1-lot ask at 30,000,000.0 rested.
- **Width (2026-12-10).** The array was 65,536 ticks, half of it (32,768) about 31% of NQ's price in ticks. NQ keeps a
  ladder of resting asks from about 140,000 ticks (NQ 35,000.00) up. When NQ opens near 101,000 to 105,000, every rung
  lies past the array's top edge and the 65th fails, so the book goes not valid. Live, CME's 2026-12-07 recording had more
  than 64 such asks against a market near 105,700. In backtests, the Databento NQ December contract over 29 sessions
  (2026-11-02 to 2026-12-04, each array centred on the day's opening snapshot) failed at the opening snapshot on 11-22,
  11-23, 11-25, 11-26 and 11-27 (91 to 111 far asks), and the simulator threw as if the file were corrupt; 11-20 reached
  63. At 131,072 (±65,536, ±62% of NQ) none failed, and the most far levels held at once were 5 asks and 9 bids. MNQ, same
  ticks, on 11-22 to 11-27: at most 41 far asks at 65,536 (none failed) and 10 at 131,072. The width only decides whether
  a book breaks, never what it shows: the 64-tick book is the same at any width while the book is valid. Live CME already
  used 131,072; this makes it the one default for both. Cost: about 1 MB per instrument instead of 0.5 MB, and a snapshot
  clears twice as much; speed unchanged (65,536 against 131,072, best of 7, snapshot clears included: NKD 18.1 against
  18.1 ns an event and EMD 18.2 against 18.2 on 2025-11-25, NQ 33.0 against 31.8 on 2026-12-02's first 21.6 million
  events). A width per instrument was rejected: one more rule both sides must compute alike, to save memory. A far level
  past a full list still empties the whole book by design: dropping it would leave a wrong total, or a negative one when
  it is cancelled. (ILink3 session and this one.)
- **Speed**, measured on whole recorded days, best of 7 passes: 15 to 25 ns an order event including the book write; the old
  aggregation plus its changed-levels path, which did less, 19 to 21 ns.
- **Verified:**
  - In a scratch program on a copy of the repo: the book against the exact answer (each side's best price and every level
    within 64 ticks of it, from full depth) after every message of NKD and EMD on 2025-11-24, 25 and 26. That is 2.9 million
    messages and 0 wrong books, with the default array and with a 256-tick array that forces the far-price list.
  - `MarketByOrderBookTest`: 100,000 random events on a 64-tick array, checked against the full order book every 1,000 and
    after a snapshot round trip. Passed.
  - A one-day replay through the simulator (NKD and EMD, 2025-11-25): no exception, 383 fills on each.
  - The snapshot in parts (in scratch, NKD and EMD on 2025-11-25): every snapshot fed in parts of 7 orders, with arrays
    centred on the first order, gives the same book after every message as the one-message snapshot (0 different). A
    `Reset` empties the book, makes it not valid and ignores updates until a snapshot; the book is not valid while a
    snapshot loads; a `Reset` while loading, or a part that cannot go in (far-price list of 1), leaves it empty and not
    valid.

## Instruments: definitions, periods, names and venues (2026-12-05)

An instrument's facts were typed three times: in its catalog file, in its header, and by the simulator copying one into the
other field by field (and forgetting some: ExchangeInstrumentId was never copied). Futures were named by their last trade
date, which the exchange can move, so names changed and files were renamed, sometimes halfway. Only futures, spreads and a
stub forex type existed. The plan both sessions agreed is `InstrumentModelPlan.md`; this is what was built.

**Definitions.** Each fact is defined once, in a struct the catalog owns. `InstrumentDefinition` (64 bytes since 2026-12-14) holds what every
type has and nothing that changes after listing: type, currency, tick rule, exchange, root, product group, the venue's id,
`PointValue`, `Multiplier` and `DisplayFactor`. Each type adds its own: `FutureDefinition` (last trade, first position day,
contract period, settlement type), `OptionDefinition` (strike, last trade, contract period, option, exercise and settlement
type), `StockDefinition` (ISIN, primary exchange, listing date for a reused ticker, round lot), `PerpetualDefinition`
(funding interval, inverse). A pair (`Forex`) and an index need nothing of their own; a spread's legs are named in the
catalog and resolved to rows. The catalog record (`InstrumentDetails`, one class, only the type's own section present)
holds the very same structs, and one builder, `InstrumentDetails.NewInstrumentHeader`, copies them whole.

- `Multiplier` is one contract in its unit for every type: 50 for ES, 5,000 bushels for ZC, 0.00001 BTC, 1,000,000 EUR,
  1 share. `PointValue` beside it is what a price move of 1.0 is worth on one contract.
- `Currency` is what the contract is valued and paid in: a pair's quote, a linear perpetual's settlement, an inverse
  perpetual's base. Pairs name themselves by their `Root` ("BTC-USDT"); no separate base/quote fields repeat it.
- `TickSizeRuleType` is CME's variable tick size rule (tag 6350), an enum named by CME's numbers (`Rule1` … `Rule18`: every value
  seen on 2025-11-24 and 2026-11-24; ES options are on rule 17, NQ options on 18; only options and spreads use one, every future
  is `None`). Databento's 255 is written as `None`. The rule's price
  bands are one table per rule, shared by every instrument on it (see "Tick size rules" below).

**Run time.** The row's second half, `InstrumentState`, holds what changes or is stamped: ids, CoreGroup, trading status and its
time, `TickSize` and `InverseTickSize`, the three fees. `TickSize` is run time because it can change during a contract's
life: the catalog record keeps the listing value (`InstrumentDetails.TickSize`), and every later change is a
`TickSizeUpdate` generic tick (103, see "Generic ticks"); `InstrumentState.SetTickSize` is the one place the grid moves,
writing both fields. A future's `IsFrontMonth` is run time the same way. The definition is never written after the header
is built.

**No schedule (2026-12-13, the user).** The catalog record holds no dated changes any more: `Schedule`, its entry classes
(`InstrumentDetail` and its five leaves), `Replayed` and `InstrumentDetails.ApplyScheduled` are deleted, and so is the
simulator's walk over them (`ApplySchedules`). Each thing a schedule carried went where it is simplest:
- **Tick size:** a `TickSizeUpdate` in the contract's generic tick file, written on a change and restated in each day's 00:00
  UTC block, so a backtest (always starting at a day's start) has the grid in force on its first tick. About 100 changes a
  year, all STIR halvings in the Sunday gap. Live never changes a grid intraday (the C++ server reads definitions at start),
  so it sends none. The simulator reads the grid from the instrument header (`InstrumentSimulator.TickSize`), never the
  catalog's listing value, so its quotes, pick-off fair value and own-order filter follow a change (2026-12-13). The tick
  files are on the grid in force (Databento session, 2026-12-13, from its parser and data): the day's tick size comes from
  that day's definition, and at a change the file itself cancels every carried order at its old ticks and adds it back at
  the new ones (SR3, the 2026-11-15 halving: 1,038 of 1,038 held orders replaced), during the closed Sunday book. So the
  simulator rescales nothing. Accepted: carried orders' queue priority restarts at a change; the simulator's own resting
  orders are not moved, so a strategy holding orders through a halving weekend would have them on the old grid.
- **Front month (backtest):** `ServerSimulator.SetFrontMonths` at clock start, with Databento's rule: per exchange and root,
  futures sorted by last trade, each is front from the previous future's last trade (the first from always) until its own.
  It sets the flags in force at the run's start and one Clock reminder per flip inside the run, never one at or past its end.
  The rule reproduced the catalog's old `IsFrontMonth` entries on all 322 futures of ZC, ES, SR3, CL and ZN (scratch,
  2026-12-13). Live, the C++ server takes CME's lead-month list (P47); the two can disagree in a contract's last days
  (accepted).
- **Match rule and tick size rules:** fixed catalog fields (below), no generic tick. Nothing replays a change of either: the match
  rule's settings come from one sheet (2026-12-07), and a backtest fills every day by them (see "Pro rata matching"; live, CME matches),
  and tick size rules are options-only, which are not replayed. Tick size rules did change once (rules 17 and 18, 2026-06-28); the
  catalog holds the current tables.
Old catalog files still load: the `Schedule` property is ignored on read.

**Match rule (2026-12-11).** `InstrumentDetails.MatchRule` is how CME allocates fills among resting orders at one price:
the algorithm (`MatchType`, CME tag 1142) and its settings in one `MatchRule` record, a fixed catalog field since 2026-12-13
(was a schedule entry). One setting per column of
CME's Globex Product Reference Sheet (S:\CME\Reference\globex-product-reference-sheet.xlsm, sheet dated 2026-12-07, tabs
"All Futures and Options" and "Delisted", header row 3):

| Setting | Sheet column |
|---|---|
| `MatchType` | "Algorithm*" |
| `TopPercent` | "Top Order Percent Allocation" |
| `TopMinimumLots` / `TopMaximumLots` | "Top Order Allocation Minimum" / "Maximum" (lots: ZC 1 / 500, SR3 0 / 50,000) |
| `FifoPercent` / `ProRataPercent` | "FIFO Percent Allocation" / "Pro-rata Percent Allocation" (both kept: 6E-6E SD and IQB-IQB RT publish FIFO 20 and a blank pro-rata) |
| `ProRataMinimumLots` | "Pro-rata Minimum Allocation" |
| `IsLevelingEnabled` | "Residual Allocation - Pro Rata Leveling/FIFO": Leveling true, FIFO false |

- The sheet's percents are fractions (0.4); the catalog holds whole percents (40), and the converter throws on one that is
  not whole. Top order is on when `TopPercent` is above 0; the sheet has no separate switch, so neither does the record.
- A blank cell is 0 or false: LE, GF and HE are K with only FIFO 1, so FIFO in practice; SR3's top minimum 0 is a real 0.
  `IsOnSheet` is false when the sheet does not list the product, and every setting is then 0; `MatchType` is still known
  from the definition (tag 1142). The sheet has no lead market
  maker column, so the record has no such setting. A spread with its own row (Strategy Type) takes that row.
- Example, ZC: `{ "MatchType": "Configurable", "IsOnSheet": true, "TopPercent": 100, "FifoPercent": 40, "ProRataPercent":
  60, "IsLevelingEnabled": true, "TopMinimumLots": 1, "ProRataMinimumLots": 1, "TopMaximumLots": 500 }`. SR3 (A): top 100%
  of 0 to 50,000 lots, FIFO 0, pro-rata 100 with a 2-lot minimum, residual FIFO.
- **Layout (2026-12-13):** a 20-byte struct, small enough for a generic tick's 32-byte payload should it ever need to travel:
  `MatchType` @0, `IsOnSheet` @1, `IsLevelingEnabled` @2, the three percents @3-@5 as bytes (a percent never exceeds 100:
  the user's rule), two reserved bytes, then ints: the two minimums @8, @12 and `TopMaximumLots` @16 (wide, so no lot count
  on a future sheet overflows).
  A record written before has no `IsOnSheet` and reads it false, so the catalog is rewritten.
- Rounding, from CME's algorithm page as relayed by the Databento session (the sheet gives none): pro-rata lots are rounded
  down and the remainder passes to the next step; leveling gives at most 1 lot to each order that got 0 from pro-rata,
  then FIFO takes what is left.

Catalog JSON only: live CME does the matching, so no header field and nothing for C++. The simulator fills by these settings
(see "Pro rata matching").

**Periods and names.** A future or option is named by its own period, `ContractPeriod` (8 bytes: `PeriodType`, year,
month, day, week), never by a date the exchange can move. `PeriodType` is Month, Day (a daily or weekly future named by
its day, CME tag 200 `yyyyMMdd`; an OPRA option by its expiry), Week (a weekly option, `yyyyMMwN`) or Quarter (a delivery
quarter). The text writes the period, so a monthly, a weekly, a daily and a quarterly of one root never share a name:
`Future XLME CA 2027-01`, `2027-01w3`, `2027-01-20`, `2027-Q1`. Where the exchange lists one instrument for a date, that is
one contract whatever cycle the date belongs to (LME's third-Wednesday monthly is the daily prompt for that date).
`Strategy.GetFuture` and `GetFutureChain` select by contract, never by last trade date (2026-12-09): given a `ContractPeriod`, they
take the root's futures of that period whose contract is that one or later, nearest first (sorted by contract, not row order), and
`GetFuture` the first. One rule, nothing else: a contract that has stopped trading is still chosen, so a caller passing this month
(`ContractPeriod.FromTimestamp(Clock.Now)`) on 2026-12-09 gets CL Dec-26, which stopped on 2026-11-20. Matching across products
works whatever their last-trade rules: HO Jan-27 stops 2026-12-31, CL Jan-27 on 2026-12-21, and `GetFuture("XNYM", "CL",
hoJan.Contract)` is CL Jan-27, where the old last-trade cut gave CL Feb-27. The period comes from the contract, so a chain never
mixes periods; the `months` filter reads the contract's month, so `[1]` finds CLF7, not the contract that stops trading in January.
`Strategy.GetNextMonth(future)` is the first other future of the same root and period from the future's contract on: the next
listed contract (corn's May after its March), not the next calendar month.

| Type | Name | Short |
|---|---|---|
| Future | `Future XNYM CL 2027-01`, daily `Future XCBT ZCD 2026-12-10` | `CL Jan27`, `ZCD 10Dec26` |
| Spread | `Spread XNYM CL -2027-01 +2027-02` (legs in contract order) | `CL -Jan27 +Feb27` |
| Option | `Option XCME EW1 2026-12w1 C6025`, `Option XNYM LO 2027-01 P-2.5`, `Option OPRA AAPL 2026-12-18 C200` | `EW1 Dec26w1 C6025` |
| Stock | `Stock EQUS QQQ`, a reused ticker `Stock EQUS META~2022-06-09` | `QQQ` |
| Index | `Index XCME SPX` | `SPX` |
| Pair, perpetual | `Forex BINANCE BTC-USDT`, `Perpetual BINANCE BTC-USDT` | `BTC-USDT` |

Tick files carry the same names. `TickHistory.FromFilePath` reads a file name from the right, so a dot inside a symbol (a
strike `C110.5`, a share class) no longer breaks it.

**Flat by.** `FutureDefinition.FlatByTimestamp` (with `Future.FlatByTimestamp` forwarding to it since 2026-12-07; see
"Calendar") is the earlier of the first position day's open and the last trade: the last moment a
holder who never takes delivery may hold the contract. First notice, first and last delivery and final settlement stay in
the catalog only; history before CME's Reference Data API has none of them, so they stay unknown unless a rule derives them.

**Venues.** Byte 1 of every tick (`TickHeader.Venue`, was reserved) names where it happened; `Own` (0) is every CME tick and
every file written before venues. `OrderTarget`'s last reserved byte names where an order goes. One stock is one instrument
with every venue's ticks in its files.

**What the server refuses.** Allocation needs `PointValue` above 0 for every traded type (a spread's fills post to its legs
and an index is never traded, so those two are exempt) and refuses an inverse perpetual.

**Instrument rows (2026-12-14, the user).** A row of `<server>/InstrumentHeaders` is one 256-byte `InstrumentHeader` in two
halves: the first is what the catalog fixes, the second what the server allocates or the feed moves, so where a field sits says
whether it can change. Before, a 128-byte common header (its own `Header`, the definition @4, then the run-time fields) sat
inside a 256-byte overlay (`InstrumentHeader256`), the type's fields after it and the tick size bands in the last 64 bytes.
- **@0 `InstrumentDefinition`** (64 bytes): `Header<InstrumentType>` @0 moved into it, so the row's first byte is its real type
  (was `InstrumentType.Instrument`, 50, on every row); the catalog JSON still names it `"InstrumentType"`. `Currency` @4,
  `TickSizeRuleType` @5, `Exchange` @8, `Root` @16, `ProductGroupRoot` @24 (a `String8`, was a `String4`: CME's groups reach 8
  characters, e.g. SNVDA), `ExchangeInstrumentId` @32, `PointValue` @40, `Multiplier` @48, `DisplayFactor` @56.
- **@64 the type's definition** (64 bytes each): `FutureDefinition` (`Contract` @16, `AssetClass` @25), `OptionDefinition`
  (`Contract` @16, `AssetClass` @27), `StockDefinition`, `PerpetualDefinition`; a spread has `LegCount` @64 and six legs @72-@119.
  A pair and an index have none.
- **@128 `InstrumentState`** (80 bytes, 72 before 2026-12-29): `InstrumentHeaderId` @0, `InstrumentId` @4, `CoreGroupId` @8, `TradingStatus` @9,
  `ProductGroupId` @10, `UpperTicksBound` @12, `LowerTicksBound` @16, `TradingStatusTimestamp` @20,
  `TickSize` @28, `InverseTickSize` @36, fees @44, @53, @62, `IsImpliedMatching` @71, `TickBandWidth` @72 (row offsets add 128).
- **@208 the type's state** (@200 before 2026-12-29): `FutureHeader.IsFrontMonth` @208, `OptionHeader.UnderlyingInstrumentHeaderId` @208,
  `StockHeader.ShortSaleStatus` @208, `PerpetualHeader` funding rate, next funding, mark and index price @208-@239; the rest
  of the row is free.
- **Access:** `row.Definition.X` and `row.State.X`, the same on every typed view (`row.AsFuture().Definition`,
  `.Future`, `.State`, `.IsFrontMonth`), so `instrument.Header.State.TickSize`. `ServerContext.OnInstrumentHeader` copies the
  row it is given before stamping ids and fees (it used to write through its `in` parameter; the one caller, the simulator,
  never read it back).
- Rows live only in shared memory, never on a wire or in a file, so no record format changed; every process reading them
  (C# and C++) must be rebuilt together.

**Tick size rules** (named "tick rules" and "tick bands" until 2026-12-29, which now means the exchange's band around its reference: see "Tick limits"; the user's). The catalog
files keep the key `"TickRuleType"` they were written with. CME's variable tick size rule says which step an order may trade on at a price: rule 1 on a 5 grid trades in 10s
below −500, in 5s from −500 to 500, in 10s above 500. Bands can be negative and asymmetric, and CME changes them (rules 17
and 18 went from two to four levels a side on 2026-06-28), so they are run time, not definition.
- **One table per rule (2026-12-14, the user):** every instrument on a rule has the same bands (115,000 ES options share rule
  17), so the row holds only `TickSizeRuleType` and the bands live once, in the server's `<server>/TickSizeBands` shared array: 256
  rows of 64 bytes indexed by `TickSizeRuleType`, created after `ExchangeRates`. `Context.GetTickSizeBands(tickSizeRuleType)` reads one.
  Before, each row carried a copy in its last 64 bytes.
- **Bands:** up to eight `TickSizeBand { int FromTicks; int StepTicks }`, lowest first, in ticks of the rule's finest step (the
  instrument's grid). A band applies from its price up, inclusive. An exclusive bound is the next grid price: CME's "P > 500"
  on a 5 grid is `FromTicks` 101. The lowest band starts at `int.MinValue`, and a slot with `StepTicks` 0 is unused. A rule
  with no file, and `None`, are a fixed grid.
- **Source:** `<server>/TickSizeRules/<rule>.ticksizerule`, one static JSON `TickSizeRule { TickSizeRuleType, TickSizeBands }` per rule, loaded by
  `ServerContext` in write mode at startup. The catalog record's `TickBands` array is gone (ignored on read). Only options
  have a rule, options are not replayed, and CME's tables have at most four bands a side, so no simulation server has a file
  yet. `TickSizeBands.FromBands` refuses more than eight bands, bands out of order and a step below one tick, loudly.
- **Grid:** a variable-tick instrument's grid (`TickSize`) is the rule's finest step, and its bands are counted in it, so
  `Server.OnTickSizeUpdate` throws on a tick-size change for an instrument with a rule (`TickSizeRuleType` not `None`) rather
  than leaving the bands on the wrong grid; the converter never writes one.
- **Use:** `TickSizeBands.GetStepTicks(priceTicks)` is the tradable step at a price: 1 on a fixed grid or below every band. It
  takes at most eight compares; BenchmarkDotNet over 1,024 prices measured 0.48 ns on a fixed grid and 1.6 ns on rule 1's
  three bands, with no allocation. `Instrument.GetStepTicks` had no caller and is deleted. Nothing refuses an off-step order
  yet; the exchange does.
- **Widget:** the Instrument Headers widget's TickSizeBands column shows the row's rule's bands in prices, "from:step"
  ("-inf:10 -500:5 505:10").
- **Verified** in a scratch program on a copy of the repo, 23 checks, all passed (2026-12-13, bands then in the row):
  - Layout: 8 and 64 bytes, every type's header at most 184, the bands at @192.
  - Rule 1's steps at ±500, ±505, 510, 0 and both int extremes.
  - Empty bands and prices below every band step 1.
  - Eight bands fit; nine, out-of-order and a zero step are refused.
  - A schedule entry writes them, and a later entry replaces them (schedule entries removed 2026-12-13).
  - A `TickSize` entry is refused under bands but still applies on a fixed grid (now `Server.OnTickSizeUpdate`).
  - The catalog JSON round-trips them, `int.MinValue` included.

**Catalog file.** `{ "Symbol", "TickSize", "Definition": {...}, "Future" | "Option" | "Stock" | "Perpetual": {...},
"Legs", "UnderlyingSymbol", "Description", "DatabentoSymbol", "Units", "MatchRule", the future's catalog-only
dates }`; `Schedule` was removed on 2026-12-13 and `TickBands` on 2026-12-14 (now per rule, see "Tick size rules"); both are
ignored on read. `Sessions` was removed on 2026-12-11: nothing read it, and trading hours reach us as `TradingStatusUpdate`
records; a date-only catalog date is 00:00 UTC of that date. `Symbol` is written for a reader and ignored on read. The old format does not load:
the catalog is rewritten from the raw downloads, with a one-to-one map of old to new names kept for the tick files and the
S: files named by symbol (keyed by file name and by the file's own symbol, since some old files were renamed halfway).

**Verified** in scratch on a copy of the repo:
- The solution builds. A layout program: 149 checks, all passed. They cover 15 struct sizes and 47 field offsets, names for
  all seven types built and parsed back and unique, a monthly, a weekly, a daily and a quarterly of one root (four names,
  each parsing back, sorted by start), a quarter inside a spread name, a dot inside a tick file name, the catalog JSON of
  every type written, read and written again byte-identical, and the builder (definition copied whole, the listing tick
  size and its exact inverse, legs in contract order, ratio weights, an option's underlying row, an OPRA option with
  none; seven legs, a missing section and a wrong-type access refused).
- Today's Databento catalog converted: NKD and EMD with 0 failures. All 132,265 records converted with 0 header failures;
  the name collisions were weeklies the test converter guessed from symbol letters, which the rebuild takes from CME's
  contract day.
- A one-day replay (NKD and EMD, 2025-11-25, real MBO data), old build on today's files against new build on the converted
  catalog and renamed tick files: every header field identical at clock start and stop. The one difference is
  ExchangeInstrumentId, which the old simulator never copied. Fills cannot show equality: the Testing strategy reacts to
  measured latency, and the old build against itself gave 340 then 301 EMD fills.

**Not built yet:**
- The stock simulator rules: MBO per day instead of per run, and publishing prints with no aggressor. These are for when
  EQUS data arrives.
- `QuantityTraded` as long.
- An option's underlying resolved to an Instrument; the header carries its row.
- Refusing an order whose price is off its band's step.
- Inverse perpetuals.

## Profit series: a strategy's profit by contract, by root and in total (2026-12-04)

Every strategy records its profit at a set frequency (`ProfitSeries.Frequency`, a minute unless the scenario sets another,
such as a second or ten, before its strategies get their positions) as `Point` series in its Series folder: `Profit` for the client's whole
book, `Profit ES` for each root and `Profit ES Dec26` for each contract (its short symbol). `Strategy.GetPosition` starts
them, the first time a position is got, beside its markouts.

- Beside them, the position: `Position ES Dec26` (the contract's quantity) and `Position ES` (the root's), a point each
  time one changes; none for the whole book (the user's, 2026-12-05: quantities of different products do not add up).
  A root's position is the sum of its contracts' quantities now, not a running total: a quantity is a state, not a
  history, so it corrects itself (a contract flattened by hand while the strategy was stopped). The consequence is that
  a contract dropped from the strategy while not flat leaves the root's position; a strategy rolls flat, and the
  server's Positions widget shows the book as it is. A position that never leaves flat writes no point.

- The roll is why none of them is a sum of the positions held now. A position's profit lives on its contract: when ES
  Dec rolls off and the strategy starts the next month holding ES Mar, a sum would drop by everything Dec made. So every
  series is a running total fed by changes. Each minute, for each position, the change is its profit now minus the
  last point of its contract's series; the contract's series takes the new profit, and the change is added to its
  root's and the book's. A contract that has left the strategy leaves what it made inside the root and the book.
- A live strategy resumes each series from its file's last point (`Strategy.NewSeries` already loads it in Realtime),
  so the totals carry on across a restart, and the first minute after a start counts whatever a position's profit
  moved by while the strategy was stopped. The contract's series is therefore exactly the position's profit as the
  Positions widget shows it, after fees.
- A contract that already has profit but no series file yet puts that whole profit into its root's and the book's
  series in its first minute: the first live day of this feature, each root and the book step up by what their current
  contracts have made so far. A backtest starts every series at zero.
- An open position with no quote has no profit figure (not a number), so its minute writes nothing and a later minute
  catches up. A minute in which nothing changed writes nothing.
- **A spread** (2026-12-30): its fills land on its own row and on its legs' rows, so its profit is there twice. The legs are the
  ones that count: `ProfitSeries.Add` adds a spread's legs with it, and only they feed the root, the groups and the book. The
  spread keeps its own two series (`Profit ES -Dec26 +Mar27`, `Position ES -Dec26 +Mar27`), which feed nothing; a group that
  names a spread stays at zero. A position is added once however it arrives: by itself, or as the leg of one spread or of two.
  Before, a spread was skipped and its legs were recorded only if the strategy got their positions itself; Equity's Spreads does
  not, so its `Profit` series stayed empty. Verified on that strategy, 1 to 6 October 2026: at each of 4,075 minutes a root equals
  its legs and the book equals every leg; realized 297.90 both by legs and by spreads; the same trades as before.
  Every position is marked at its implied quote (`Position.ImpliedProfit`, the same day; see "Implied quote"). Before, an open leg
  was marked at its own mid, and a far month's book can be off at a release or at the close (the book read 3,158.80 for the minute
  of 2026-10-01 14:00, between -2.45 and 21.30) or be empty all day.
- The names belong to `Position` (`ProfitSeriesName`, `PositionSeriesName`, and the two words `Profit` and `Position`
  the root's and the book's use), and the file to `Context.GetSeriesFilePath<T>`, so the GUI, which cannot see the
  Strategy project, builds the same path (2026-12-14). The Positions widget's "Open Equity Curve", under "Open Ladder",
  opens a chart of the contract's profit series from the workspace's Series folder. It is greyed when the file does not
  exist: a server workspace (no strategy records there), or a position no strategy has got.
- `ProfitSeries` (`Strategy/ProfitSeries.cs`) is one per client, kept by the scenario (`Scenario.GetProfitSeries`),
  because several strategies can share one client's book (Grains builds one per family): they share the book's series
  and a root's. Two strategies cannot get the same position (each would open its markouts file), so a position is added
  once. The pass is a `TickTocker` at that frequency; live it runs on the Clock thread, off the strategy's loop,
  so the two lists are replaced whole when a position is added, never edited in place. It allocates only when a
  position is added. Each series is its own logging channel, as every series is.
- Verified in a scratch program on the built libraries, two runs, 12 checks, all passed. Run 1, two strategies on one
  client holding ES Mar27 and NQ Jun27, and ES Jun27: ES Mar reads 100 then 250 with no point for the minute its open
  position had no quote; ES Jun 50; NQ −40; the ES root 100, 150, 300, one point a minute; the book 100, 110, 260; six
  series. Run 2, a restart on run 1's series files with ES Mar gone, ES Sep27 added and ES Jun's profit moved by 30
  while stopped: ES Mar's series is left at 250; ES Jun reads 80 at the start; ES Sep starts from zero and reads 75; the
  ES root carries on 300, 330, 405; NQ −40 then −20; the book 260, 290, 365, 385. The resume from a file was exercised
  through a test strategy applying the Realtime branch of `NewSeries` in a simulation (a simulated strategy wipes its
  Series folder); not run in a live process. Run 1 again with the frequency set to 10 seconds and to 1 second: the same
  values, their points on 10-second and 1-second marks (00:00:30, 00:01:30, 00:03:30) where a minute gives 00:01, 00:02,
  00:04. The position series (2026-12-05), 4 more checks in run 1, all passed: ES Mar's position 1, 0, −1 and ES Jun's 2;
  the ES root's 1, 0, then 1 with ES Jun at 2 and ES Mar at −1 open together; a position that never left flat (NQ) wrote
  no point; no book position series. In run 2 ES Jun reads 0 again and the ES root 0, ES Mar's −1 having left with it.

### Groups (2026-12-15)

A strategy can record one profit series for several roots or contracts together, such as a micro and the full-size
contract it hedges with: `Scenario.GetProfitSeries(strategy).AddGroup("M6E+6E", "M6E", "6E")` writes `Profit M6E+6E`.
- **Members are profit series names without `Profit `** (the user's, 2026-12-15): a root (`M6E`, every expiry) or a
  contract's short symbol (`M6E Dec26`, that expiry only). A short symbol carries the year, so `M6E Dec` matches nothing.
- **A running total fed by changes**, like a root's. Each pass, each contract's change goes to every group that names the
  contract, and each root's change (the sum of its contracts') to every group that names the root. A group of roots
  therefore runs on across expiries, and a rolled-out contract keeps what it made; a group of contracts stops moving when
  they expire.
- **No position series**, as for the book: different contracts' quantities do not add.
- **Rules.** A root or contract may be in several groups. A member that matches nothing stays at zero, since the strategy
  may trade it later in the run. Adding a group of the same name with the same members does nothing (two strategies on
  one client may both add it); with other members it throws. A group naming a root and one of its own contracts throws,
  since that contract would be counted twice.
- A group added mid-run starts at zero from then; live, it resumes from its file's last point like every series.
- **Verified 2026-12-15:** a scratch backtest of 2026-12-10 quoted ES Dec26 and MES Dec26 with groups `ES+MES` (roots),
  `Dec26 pair` (`ES Dec26`, `MES Dec26`), `ES alone` and `Typo` (`ESX`). At every one of the 1,363 minutes with a point,
  carrying each series' last value forward, `ES+MES` equalled `Profit ES` plus `Profit MES`, `Dec26 pair` the two
  contracts' sum, and `ES alone` `Profit ES`. Each ended at −43,616.88, −43,616.88 and −39,856.25. `Typo` wrote no
  point. The same group added again was accepted; `ES+MES` with other members, and a group of `ES` with `ES Dec26`, were
  refused with their messages.

## Calendar (2026-12-08; replaces the 2026-12-07 window)

The calendar warns a strategy that something which moves or stops its market is near:
- an economic release;
- a USDA report;
- a currency's bank holiday, for the trader only (see "Holidays are economic events" below);
- one of its contracts' dates;
- a weather model run;
- a CME product group's or market segment's change of trading state (see "Session events" below).

It carries what the sources publish ahead, such as an economic release's forecast and previous figure. It has no actuals.

The code is in the `Calendar` project. It holds the event types, the files, the rings, the publisher, the strategy feed and
`CalendarPublisher.exe`; `CalendarDownloader.exe` is its own project.

**Event types.** Each type is its own struct, and each starts with `CalendarEventHeader` (24 bytes):
- the type @0;
- `IsCancelled` @4;
- `Timestamp` @8: when it happens, in UTC;
- `NicTimestamp` @16: when this version was first seen; 0 means always known (history files only: a live download never
  stamps 0 since 2026-12-15).

**Sizes are 64 or 128 bytes** (the user, 2026-12-16): 64 when the type fits, else 128, padded with `StructLayout(Size = N)`.
A ring slot is the 64-byte row header plus the event, rounded up to 64, so a type of 65 to 128 bytes costs a 192-byte slot
whatever its size; the rule leaves each type room to grow without a layout change. `CalendarRings.NewCalendarRing` throws
on any other size. The header had a `Name` (String64 @24) until 2026-12-16: only an economic event's title is the event,
so it moved into `EconomicEvent.Title`; a contract carries its root and period for display; every other type's name was a
copy of its own fields.

| Type | Size | Its own fields | Same event when | From |
|---|---|---|---|---|
| `EconomicEvent` | 128 B | `EconomicEventType` @24 (Release, Speech, Testimony, Decision, Meeting, Auction), `ImpactType` @25 (Low, Medium, High, Holiday), `Currency` @26, `Previous` @28, `Forecast` @36, `Title` @44 (String64) | same `Timestamp`, `Title` and `Currency` | Forex Factory, hourly |
| `ReportEvent` | 64 B | `ReportType` @24 (18 NASS reports), `ReleaseId` @28, `Commodities` @32 | same `ReleaseId` | NASS, daily |
| `ContractEvent` | 64 B | `ContractEventType` @24 (FirstPosition, LastTrade, FlatBy), `InstrumentId` @28, `Root` @32, `Contract` @40 (`ContractPeriod`) | same instrument and date type | the allocated futures' headers, hourly |
| `WeatherEvent` | 64 B | `WeatherModel` @24 (Gfs, Gefs, EcmwfHres, EcmwfEnsemble, CpcOutlook), `RunTimestamp` @32, `EndTimestamp` @40 (last data out) | same model and run | the timetable, then the public buckets' landings, every 5 minutes |
| `SessionEvent` | 64 B | `ProductGroupRoot` @24 (tag 1151; empty on a segment's event), `TradeDate` @32 (tag 75; 0 on a segment's), `MarketSegmentId` @40 (tag 1300), `TradingStatus` @41 | same `Timestamp`, `ProductGroupRoot` and `MarketSegmentId` | CME TradingSessionList.dat, hourly |

- An economic event has one type, even when two things happen together. A press conference is a Speech.
- `Currency.All` marks an event that moves every currency (OPEC).
- `Previous` and `Forecast` are kept as the source shows them, up to 8 characters ("3.85|3.4" means revised|first).
- `Commodities` is a `Bitset64` (bit n = `Commodity` n), filed as its bare number (`"Commodities":32` is Wheat): a report can
  cover several (Grain Stocks covers corn, soybeans and wheat). Filters are plain `Bitset64` too, read with `IsEmptyOrContains`
  and `IsEmptyOrOverlaps`; the typed `Bitset64<TEnum>` was dropped on 2026-12-16 (it filed `{"Bitset":32}`).
- A weather run has no commodities. Which ones a run matters to depends on the month the strategy trades, so the strategy
  decides.
- Every enum value is a file and shared-memory value, so never renumber one. `CalendarEventType` 2 was Holiday (until
  2026-12-15), and 3 and 4 were Corporate and Index.

**Versions.** A change is never an edit. It is a new version of the event: new, amended or cancelled.
- A cancel is a copy with `IsCancelled` set. It is made for a filed event inside the span the download covers in that
  event's folder that the download no longer lists. A later version without the flag restores the event.
- **Spans are per folder** (`CalendarDownload.SpansBySubdirectory`, keyed by `GetSubdirectory()`; 2026-12-15). Forex Factory
  and NASS have one, the root folder (""). CME's session file needs one per product group and segment, because each group
  lists its own trade dates: in the 2026-12-13 file NY lists 15–18 Dec and the test group $TNDF only the 13th, so no window
  is common to all, and one span would cancel real events of the groups that stop early.
- `NicTimestamp` is when the version was first seen. It lets a strategy tell a release known for a week from one announced
  this morning.
- **A download never changes the past** (the user, 2026-12-15). An event that has already happened is never added, amended
  or cancelled, so what live saw then stands. Why: a source's view of the past is partial or late. A new CME file starts a
  day or two back with only some groups listed, so the segment state it gives there is wrong; before the rule, the 11-29 file
  cancelled segment 68's real Friday 22:00 close and added "always known" opens and closes that contradicted it. The cost:
  a downloader started mid-week does not file the week's earlier events, and history before it ran comes from the history
  folders (Forex Factory scrape, Databento sessions).
  A source can move that line back (`CalendarDownload.ObservedStart`, default: no move): weather does, by a day, because a
  run's landing is only seen after it happens.
- **Sessions file their whole week (the user, 2026-12-16).** A CME file lists its week whole, so a session download moves the
  line back to the start of the file's own week (`TradingSessionList.NewWeekStart`): 00:00 UTC on the Sunday before the first
  Monday trade date on or after the earliest trade date the file lists. Every listed group and segment event from then on is
  filed although it has happened; an event before it never is. Why: a downloader started mid-week, or a new environment's
  folder (the box's own Z, filled first on Wednesday 2026-12-16), otherwise had no Monday or Tuesday.
  - Why the Sunday and not the Monday trade date's first session: some groups open Monday's trade date on Friday or Saturday
    (segment 68 has a Saturday 11:00–23:00 session of trade date 12-14), while last week's groups, which the new file does
    not list, still trade. A segment's state derived there is partial, the 11-29 problem above; filing from Monday's first
    session filed 114 such Friday and Saturday files in the first test. From the Sunday on, every real session belongs to a
    trade date the file lists: the only events of a Sunday trade date in the history (29 on 12-13) are CME test groups
    (`#I` TEST FXS+, `$M` TEST EQFC, `$TNDF` and others), filed before the test filter, which is also where segment 68's
    Sunday "Open 16:00, Closed 21:00" in that history came from.
  - Example: the 2026-12-13 file's earliest trade date is Monday 12-14 (1,228 real groups; 62 start on Tuesday and one, on
    segment 68, on Wednesday), so its week starts on Sunday 12-13 00:00, and a downloader started on Wednesday files Sunday
    evening's opens and Monday's and Tuesday's sessions too.
  - An event already filed with the same bytes writes nothing, so a history filed live keeps its versions; a past event
    filed late carries the `NicTimestamp` of the pass that filed it, so a backtest sees when it was learnt.
- **No repeats.** A source keeps the latest filed version of each event from the earliest span start on, read from the files
  at its first download. An event listed again with the same bytes (ignoring `NicTimestamp`) writes nothing, so the same
  download an hour later, or after a restart, appends nothing (verified on three CME weeks, below).

**Files.** `<type folder>/<GetSubdirectory()>/<yyyy-MM-dd>.<type>event` (`CalendarEventFiles`), e.g.
`Z:\EconomicEvent\2026-12-15.economicevent` or `Z:\SessionEvent\CME\Production\ProductGroup\ES\2026-12-15.sessionevent`.
The extension was `.calendarevent` until 2026-12-15; no such files existed.
- **Live and backtests read the same files (2026-12-16, the user's rule).** Each type has one folder,
  `CalendarEventFiles.GetDirectoryPath(type)` = `CalendarEventFiles.DirectoryPath` (default `Z:\`) / `<type>Event`:
  `Z:\EconomicEvent`, `Z:\ReportEvent`, `Z:\WeatherEvent`, and one per CME environment, `Z:\SessionEvent\CME\<environment>`. CalendarDownloader appends there, and every server, live or backtest, reads
  there, in the one format, so what live downloads is backtest history as soon as it is filed. Until 2026-12-16 live filed
  under `<server>/CalendarEvents/<type>`, and the economic history was a different format (a whole-file JSON array per
  day, read by its own `ReadJsonDayFiles`, now deleted), which nothing could append to.
- There is one file per downloaded type, folder and UTC day of the event, with one JSON line per version, only ever
  appended. Reads take every subfolder.
- They are the history a backtest replays: each version appears when live first saw it.
- A torn last line, left by a crash mid-append, is skipped on reading and cut by the next append. Any other line that does
  not parse throws, naming the file and line.
- Contract events are derived, never filed: a backtest derives them from its own headers. Weather events are filed since
  2026-12-16 (they were derived from the timetable before).
- **One writer:** only CalendarDownloader writes, one at a time (see "CalendarDownloader" below). Two writers would each
  file the other's changes again, since a source reads the filed versions only at its first download.

**Economic history (2026-12-15).** `Z:\EconomicEvent` holds Forex Factory's history, and live appends to the same folder
(see "Files" above).
- **Layout:** every type's: `Z:\EconomicEvent\<yyyy-MM-dd>.economicevent`, one per UTC day of the event, one JSON line per
  version. Written 2026-12-16 by live's own `CalendarEventFiles.Append`, read by `ReadVersions`.
- **Content (rebuilt 2026-12-16):** Forex Factory from 2023-12-31 to 2026-12-18 (the scrape's end), 14,992 events
  (362 holidays) in 959 files, from a slow scrape of Forex Factory's own week pages (155 weeks, 2026-12-15; raw pages,
  JSON and a CSV in `Z:\EconomicEvent\Source\ForexFactoryScrape`). The first build (2026-12-15, 14,484 events from two
  archive CSVs that Codex downloaded) is kept in `Z:\EconomicEvent.backup-2026-12-16`; the arrays of the morning of
  2026-12-16 (holidays at 00:00 New York, to 2026-12-15) in `Z:\EconomicEvent.backup-2026-12-16b`.
  - Each New York week went through live's own parser, `ForexFactory.FromJson`, so the event type, currency and holiday
    date are live's.
  - `NicTimestamp` is the Sunday 00:00 New York that starts the event's week, when live's weekly export first lists it.
    So the publisher shows each event when live would have.
  - The time is Forex Factory's own (`dateline`), which is what live's export gives, including for a row with no clock
    time ("All Day", "Day 2", "Oct Data": OPEC-JMMC at 09:15 UTC, a catch-up release a minute or two before its slot).
  - `Previous` is Forex Factory's raw previous value, which the live export shows (20 of 20 revised rows checked on the
    export of 2026-12-08); the first build held the revised one.
  - A label other than All Day or Tentative is kept in the title ("PPI Input m/m (Feb Data)"). Catch-up releases put
    several months on one day (GBP PPI on 2025-10-22: Feb to Aug Data), and without the label they would share one
    identity (time, title, currency) and replay as versions of one event.
  - Actual values are not kept: `EconomicEvent` has no field for them, and the live export has none, so a strategy
    cannot see a release before it happens.
  - History has one version per event and no cancels.
- **The rebuild against the first build**, every difference classified (`Z:\EconomicEvent\Source\ForexFactoryScrapeConvert.cs`, its diff beside it, 2026-12-16): 14,090 events
  matched by identity. Of those, previous differs on 3,900 (revised to raw) plus 1 that was empty; forecast on 61 that
  were empty and 5 changed (December 2026, where the old 2026 CSV was out of date); impact on 2 (RBA Press Conference,
  Unemployment Claims, December 2026). 382 labelled rows moved from 00:00 London or UTC to Forex Factory's time, and 2
  clock times changed (Lloyds HPI 07:00 to 07:04, Federal Budget Balance 19:00 to 18:58). Added: 362 holidays, 25 HMRC
  Payrolls Change (missing from the archive), 17 December 2026 changes, 37 outside the old range. Removed: 10 December
  2026 rows Forex Factory no longer lists there. Nothing unexplained.
- **The line rewrite against the arrays** (2026-12-16, same converter): the 362 holidays moved to Forex Factory's time on
  the same local date (USD +8 h, CAD +8 h, GBP +3 h, CHF +1 h, EUR +1 to +2 h, JPY −5 h, CNY −4 to −5 h, AUD −7 or −8 h,
  NZD −8 or −9 h from 00:00 New York), 77 events of 16 to 18 December were added, and the other 14,553 are identical in
  every field. Read back through `ReadVersions` from Z: 14,992 events.
- **Accepted residual:** days between the scrape's end (2026-12-18) and live's first download are filled only by a
  top-up scrape: a download never files the past.
- **Tested 2026-12-15:** a scratch backtest of ES on 2026-12-10 quoted a tick either side of mid and pulled
  (`AlgoBehaviour.Pull`, reason `EconomicEvent`) from a minute before to a minute after each high-impact USD event.
  The four CPI events (13:30 UTC, first seen Sun 2026-12-06 05:00) reached the strategy when the clock started.
  Nothing rested from 13:29:01 to 13:31:00 (0 of 118 window seconds, against 82,680 of 86,283 outside). On the FOMC day
  2026-12-09, two separate windows (19:00, and the 19:30 press conference) each pulled within their first second,
  0 of 236 window seconds had orders resting, and none of the day's 10,493 fills fell inside a window. The first fills
  came 42 ms after quoting resumed at 19:01:00.

**Report history (2026-12-16).** `Z:\ReportEvent` holds NASS's releases of the 18 kept reports from 2024 on, built from
NASS's own calendars (`Z:\ReportEvent\Source`: the builder, the calendars, the checked release list and its report).
- **Sources:** each year's annual .ics as archived by the Wayback Machine (2024: 2 versions, 2025: 4), the 2026 annual
  and the live .ics of 2026-12-15 (2026 and 2027). NASS no longer serves past years. Every file went through live's own
  `Nass.FromIcs`, so types and commodities are live's. The archived files are New York local times, converted to UTC.
- **When known:** a year's first calendar at its `DTSTAMP` (2024: 2023-10-13, 2025: 2024-10-15, 2026: 2025-12-04).
  Each later calendar's added and dropped releases at its own `DTSTAMP`, or at the NASS notice that announced them, if
  earlier: Cold Storage moved (2024-02-23), July Cattle cancelled (2024-04-09), the 2025 shutdown (2025-10-01 00:01 ET
  for releases to 12 November), NASS's November plan (2025-10-31, to the end of November), rescheduled releases (the
  notice of 2025-11-19), and the moved December Livestock Slaughter (2025-12-22). As live, nothing is changed after it
  happened. A release first listed only after its own time is filed as known at that time.
- **Ids:** 2026 on keeps the live calendar's `nass-release-N` ids, so live files no duplicate. The archived calendars
  have a new GUID per version, so 2024 and 2025 use `-(yyyyMMdd * 100 + ReportType)` of the release's date: a moved
  release there is a cancel and a new release.
- **Content:** 656 versions, 28 of them cancels, 600 releases standing (2024: 153, 2025: 139, 2026 and 2027 from the live
  calendar: 308). Against the checked list (444 releases, each date confirmed in ESMIS or by a notice): 0 missing, and 2
  more: the slash-titled Winter Wheat seedings of 2024-01-12 and 2025-01-10, real releases (ESMIS 768626 and 768625).
- **Release times** are NASS's scheduled ones: 12:00 ET for Crop Production, Grain Stocks, Acreage, Prospective
  Plantings, Small Grains Summary, Rice Stocks and the seedings, 16:00 ET for Crop Progress, 15:00 ET for the rest. ESMIS
  times are all 12:00+0000, so it gave dates only.

**Rings.** There are five shared arrays under the server's name, one per type (`<server>/HolidayEvents` was removed on
2026-12-15; `<server>/SessionEvents` added 2026-12-16, after the others, so the Mirror's layout hash changes):

| Ring | Slots |
|---|---|
| `<server>/EconomicEvents` | 1,024 |
| `<server>/ReportEvents` | 256 |
| `<server>/ContractEvents` | 256 |
| `<server>/WeatherEvents` | 1,024 |
| `<server>/SessionEvents` | 4,096 (the allocated groups and their segments: about 25 changes a group a week) |

- The server allocates none of them. The first process to open one creates it, through `CalendarRings` and
  `Context.NewSharedArray`, which is now public so that each ring registers with that context for the Mirror.
- Each ring has one writer, the publisher. It appends each version in the slot after the last, wrapping, and never
  rewrites a slot.
- **Reading in order** (`CalendarEventReader`). A reader keeps the slot it read last and that slot's sequence.
  - Every append is one `Write` (+2) in slot order, so all slots of one lap share a sequence, and slot 0 of the next lap is
    2 higher.
  - The next slot holds a new entry when its sequence equals the last one's (2 more at slot 0).
  - Lower means nothing yet, and one lower means it is being written.
  - Higher means the publisher lapped the reader. This is counted in `LappedCount`, and the reader starts again from the
    oldest entry left.
  - A new reader starts at the oldest entry.
- Worked example, with 8 slots and 10 entries written:
  - Slots 0–1 hold entries 9–10 at sequence 4; slots 2–7 hold entries 3–8 at sequence 2.
  - A new reader sees that slot 0's lap (4) is the newest and that slot 2 is the first older slot. It reads slots 2–7
    (expecting 2), then slot 0 and slot 1 (expecting 4).
  - It then waits at slot 2, which shows 2 and has to reach 4.
- **A killed publisher** leaves its slot odd forever. The next one finishes that slot by copying the row and calling
  `ReleaseLock`, which lands it on the lap's sequence. It does not use `RecoveryWrite`, which would jump a lap and make every
  reader think it had been lapped.

**The publisher** (`CalendarPublisher`) is the same class live and in a backtest.
- Each version is published at the later of two times: a week before its event (`PublishLead`) and when it was first
  seen. So the ring holds what a trader knew then: a release appears a week ahead, and an amendment when it was made.
- **At the clock's start** it schedules every filed version from the start of today (UTC): economic, report and weather
  events, and the sessions of the allocated product groups (`ProductGroup/<root>`, the root from each allocated instrument's
  `Definition.ProductGroupRoot`) and of the segments their events name (`MarketSegment/<id>`). In a backtest it stops at
  the day after the run's end plus the lead. Then it runs the first hourly pass.
- **Every whole hour:**
  1. Live, it schedules the versions CalendarDownloader filed since its last read, a group allocated since included. In
     a backtest it reads only the sessions of a group allocated since (once, whole), and of a segment new with it. It keeps each day file's count of
     full lines read, and reads only the lines after it (`ReadVersions` with `lineCountsByFilePath`). A last line without
     its newline is not read yet: the downloader is writing it, or a crash left it and the next append cuts it.
  2. It derives the allocated futures' dates and schedules them.
- Live and a backtest differ in one condition only: a backtest's files are complete at its start, so it reads them once.
  It never downloads; neither does live since 2026-12-16 (see "CalendarDownloader" below).
- **Restart.** A publisher may start on a ring that still holds entries: CalendarPublisher restarted while a strategy or the
  Mirror kept the ring mapped. It then carries on after the newest entry. It skips any version the ring already holds,
  meaning one with the same bytes apart from `NicTimestamp`.
- **Verified 2026-12-16** in a scratch one-day backtest (2026-12-02, the Equity group: YM, RTY, NQ, NKD, EMD) reading the
  new Z: folders: a test strategy received 7 high-impact economic events, 1 report (DairyProducts 12-03), 40 GFS runs and
  33 session changes (groups YM, RY, NQ and ME, and segment 68; right trade dates); no exceptions. NKD got none: its
  recorded status ends 2026-11-27.

**Production calendar processes (the user's design, 2026-12-16; built 2026-12-16, P86).** Until then Calendar.exe
(`Calendar <ServerName>`, P85) had to start before the server, and `ServerContext.Connect` refused a realtime server
without it. Two processes:
1. **CalendarDownloader** (below): one, running 24/7, downloading every source to files.
2. **CalendarPublisher** (`CalendarPublisher Production|NewRelease`, the `Calendar` project's program, renamed from Calendar.exe):
   one per CME environment, for its server `CME_<environment>` (until 2026-12-16 evening it took the server's name). It publishes the files into that server's rings on a realtime clock, alerts as
   `<server>/Calendar.alert`, and downloads nothing.
- **The publisher.**
  - At start it posts its process id in the letterbox `<server>/CalendarHeader` (`CalendarHeader`, `Provider/Allocate.cs`:
    `CalendarProcessId` int @0, 4 bytes). A second publisher for the same server is refused while the first is alive.
  - Every second it peeks `<server>/ServerHeader`:
    - Empty: no server yet. It keeps running and peeks again, so it can start before the server.
    - A header naming a live process: it attaches read-only, starts publishing, and from then on watches that process.
    - A header naming a process that has exited (a stale header that another process, e.g. the Mirror, still maps): treated
      as empty, so it keeps waiting.
  - When the watched server process exits, the publisher exits. A restarted server posts a new header, so it needs a new
    publisher.
- **The server decides, outside the context.** `ServerContext.Connect` no longer checks anything about the calendar.
  - A server that wants a calendar checks before posting its header. If `<server>/CalendarHeader` does not name a live
    process, it throws: start its environment's `CalendarPublisher` first. It opens the box, peeks (empty reads 0),
    closes it at once and tests the process. The check stays one library helper, `ServerContext.ThrowIfCalendarNotRunning`,
    public: `Connect` does not call it, the server does (C++ the same, P86; ILink3's request).
  - A server that does not want one skips the check, and a publisher started later still attaches to its live header.
  - C#: `Server.IsCalendarRequired` (static, default true, checked in realtime only: a backtest's ServerSimulator
    publishes itself). C++: CmeServer's own setting (P86).
- **Start orders:**
  - Publisher, then a server that requires one: works.
  - A server that requires one, with no publisher: refused.
  - A server that does not require one: either order works.
- Residual, unchanged: the server checks only at its start, so a publisher that dies later leaves the server trading
  without calendar updates.
- **Verified 2026-12-16** on Windows, in a scratch harness running the real CalendarPublisher.exe:
  - `Connect` alone posts a header with no publisher.
  - The server's check with no publisher is refused (process 0).
  - A stale server header naming an exited process keeps the publisher waiting.
  - With the publisher running, the check passes; a second publisher is refused.
  - A server started after the publisher ends its wait, and the publisher attaches.
  - After the publisher is killed, the next check is refused (process 0): the box went with it.
  - Not run on Linux, where the region goes when the last process holding its lock lets go. Not run against a full server:
    the fake server had no Logging, so the publisher's alerts never connected.

**CalendarDownloader** (`CalendarDownloader.exe`, no arguments; 2026-12-16, the user's design) downloads every source
24/7 and files what changed on Z:. It knows no server: every server, live and backtest, reads the files.
- **Every hour** (the user, 2026-12-16 evening: a pass a minute was excessive) it calls each source's
  `CalendarSource.DownloadChanges`, which downloads when due (Forex Factory, each CME environment's TradingSessionList.dat
  and the weather buckets every hour, NASS every day; due once the interval has passed since the last try, and at every
  pass while it is failing) and appends the new, amended and cancelled versions, stamped with the time it saw them. It
  prints a line when it filed anything. Accepted cost: a weather run's landing is filed up to an hour after it lands, so a
  strategy hears of it that late, live and in a backtest alike (the landing time itself is the bucket's, exact; a landing
  is looked for for `WeatherRuns.LandingWindow`, a day). Earlier the same day it passed every minute and polled weather
  every 5 minutes.
- **No repeats across restarts:** a source compares each download with the latest filed versions, read from the files at
  its first download, so a restart files nothing that is already there.
- **Failures:** a failed download, or a failed write to Z:, alerts once per streak and is tried again at every pass until
  a download is filed; a failed write is not counted as filed, so the next try compares against the files again and
  files it then (`_latestCalendarEvents` is reset). The streak flag is cleared only after a filed download, so a source
  whose download works but whose filing keeps failing alerts once, not every try. One failing source does not stop the
  others.
- **Stale CME file:** `TradingSessionList.Download` throws when the file's last change is more than 3 days old (its
  last change is its last trade date's Friday close, and CME publishes the next file on Sunday), so a file CME stopped
  publishing alerts.
- **Alerts** go to the console and to its own Telegram, `<DirectoriesRoot>/CalendarDownloader/Telegram/Alert.telegramconfig`
  (S:\CalendarDownloader\Telegram\Alert.telegramconfig). The file must exist: the downloader does not start without it.
- **One at a time.** Every hour it rewrites `<DirectoriesRoot>/CalendarDownloader/CalendarDownloader.heartbeat`
  (`CalendarDownloaderHeartbeat`: machine, process id, time; whole-file JSON written through a temporary file). A second
  downloader refuses to start while the first is alive: on the same machine, while its process is alive; on another
  machine, while its heartbeat is less than 2 hours old (an hour between heartbeats, and a pass's downloads can hold the
  next back). A heartbeat that cannot be written (S: away) alerts once per streak and the downloads go on. Residual: two
  started on different machines within the same minute both run, and a stopped downloader's heartbeat, which stays,
  blocks one on another machine sharing its S: for up to 2 hours.
- **Stop** (the user, 2026-12-16): Ctrl+C or SIGTERM runs the `Application` exit chain, whose "Stop CalendarDownloader"
  action asks the loop to stop and waits until it has. The loop finishes the source it is downloading and filing, starts
  no other, and wakes from its hourly wait at once; Telegram sends what it holds (its `Dispose` waits up to 10 s); then the
  exit action returns and the process ends (exit code 143 on SIGTERM, 130 on Ctrl+C). Why wait in the exit action: the
  signal ends the process as soon as the exit actions return, which before cut the process wherever it was, an append to
  a day file included. Verified in WSL with Z: and S: on private tmpfs: SIGTERM 3 s into the first pass let the
  Production sessions finish filing and stopped before New Release and weather (4 s); SIGTERM and Ctrl+C in the hourly
  wait stopped within 15 ms; Ctrl+C mid-pass stopped after the source in hand (20 s, a whole week of Production sessions).
- **Verified 2026-12-16** in a scratch harness compiling the real `Program.cs` with Z: and S: pointed at a copy (the real
  economic history, empty report and session folders):
  - First pass: 6 economic versions, 14,918 session versions, NASS failed (a passing DNS failure, alerted, retried).
  - Restart: 0 economic and 0 session versions; NASS then filed 158 reports in 112 day files.
  - A second downloader on the same machine was refused, naming the first.
  - The publisher's hourly read took exactly one appended version, skipped a torn line after it, and read the line once
    the next append cut and rewrote it.

**Sources.**
- **Forex Factory** (`ForexFactory.ThisWeekUrl`): this week's export.
  - The title becomes `Title`, cut to 64 characters (the longest in three years is 40). The time is converted to UTC from the feed's offset.
  - The country becomes `Currency`. `CNY` (18) and `All` (255) were added on 2026-12-07. An unknown code throws, so it is
    added to `Currency` rather than dropped, and the next hour retries.
  - The impact is High, Medium, Low or Holiday (see "Holidays are economic events").
  - The type comes from a table of title words in `Economic.cs`: "Speaks" and "Press Conference" are Speech.
  - The span is the New York Sunday-to-Sunday week of its first event.
- **Holidays are economic events (2026-12-15).** The user's decision: a holiday is for the trader, who sees why a market
  is thin; algos act only on exchange hours, which become session events. So a Forex Factory "Holiday" row is kept as an
  `EconomicEvent` with `ImpactType.Holiday` (3), and `HolidayEvent` (CME breaks named from Nager.Date) is gone.
  - Forex Factory gives a currency and a title such as "Bank Holiday" or "Italian Bank Holiday", and no type. The day it
    picks is the currency's market holiday (US Thanksgiving 2025-11-27 is "US Bank Holiday", USD).
  - A holiday starts at about 8 am local (the user's rule, 2026-12-16), which is Forex Factory's own time, kept as it is:
    07:00 to 09:00 in the currency's market on the real holiday date (US 08:00 New York, Japan 09:00 Tokyo, Italy 08:03
    Rome). Before, it was filed at 00:00 New York: first on the New York date, which put 99 Asia-Pacific holidays in three
    years a day early, then on the currency's date. The export's span holds every row it lists, so no holiday falls
    before it.
  - The export also marks a daylight-saving shift Holiday. A Holiday row whose title lacks "Holiday" is skipped.
  - `EconomicEventFilter` passes a holiday only when its `ImpactTypes` names Holiday; an empty set (any impact) excludes
    it, so an algo's subscription never gets one.
  - In the widget a holiday is an Economic row with impact Holiday, its currency as the subject, and no type or values.
  - Verified 2026-12-15 on the saved export of 2026-12-08: "Italian Bank Holiday", EUR, at 2026-12-08 05:00 UTC; the
    default filter dropped it and a Holiday filter passed it; a daylight-saving row was skipped; the span was unchanged.
- **NASS** (`Nass.ReleaseCalendarUrl`): the release calendar (.ics).
  - 18 reports are kept by their exact titles, each with its commodities. The rest are skipped. Winter Wheat and Canola
    Seedings has two titles: NASS wrote "Winter Wheat/Canola Seedings" in 2024, 2025 and 2027 (added 2026-12-16).
  - The span runs from the first release to the last.
- **Session events (2026-12-15)** (`Session.cs`: `SessionEvent`, `TradingSessionList`). The user's decision: one source,
  CME's TradingSessionList.dat, for both kinds; the Reference Data API is not used (`CmeTradingSchedules`, its downloader,
  was deleted, and with it the holiday rule that read breaks from it).
  - **The file:** one per environment, `TradingSessionList.GetUrl(CmeEnvironment)`:
    `ftp://ftp.cmegroup.com/SBEFix/Production/TradingSessionList.dat` and New Release's `.../SBEFix/NRCert/...`, anonymous FTP
    (it does not answer over HTTPS), read with `FtpWebRequest`, which is obsolete but .NET's only FTP client. CME publishes
    it weekly (the copy of 2026-12-15 was last modified Sunday 2026-12-13 09:31 UTC): one FIX 35=BJ line per product group,
    SOH-separated. Tags: 1300 segment, 1151 group, 75 trade date, then 336 state and 341 its start (UTC,
    yyyyMMddHHmmss plus 6 fraction digits); 625=30 (no-cancel) is dropped.
  - **One folder per CME environment** (the user, 2026-12-16, evening; reverses the one-folder decision of that morning):
    `CmeEnvironment` (`Production` 0, `NewRelease` 1) names each. CalendarDownloader files each environment's own file into
    `Z:\SessionEvent\CME\<environment>`; `CalendarPublisher <environment>` publishes that folder to `CME_<environment>`; a
    backtest reads Production's. Why: the files differ. This week's two (downloaded 2026-12-16), compared on the segment
    events this code derives: Production 276, New Release 262, differing on segments 42, 44, 46 and 74 only. Segment 46
    is open 06:45-17:15 UTC weekdays on Production but 00:00-22:30 on New Release, 44 has no segment events on New Release, 42
    opens at 12:00 on Production but 00:00 on New Release, and 74's weekend close differs. New Release's six served segments
    (64, 68, 70, 71, 78, 88) are the same this week, as ILink3 found on the week of 2026-11-08. New Release's own
    maintenance windows (Wednesday 05:00-12:00 CT, daily 16:15-17:00 CT) are in neither file.
  - **No New Release history:** CME's FTP site keeps only the current week's file (`SBEFix/NRCert/Archive` holds none), so
    `Z:\SessionEvent\CME\NewRelease` starts with the week of 2026-12-13.
  - **States:** 21 PreOpen, 17 Open, 2 Halted, 26 PostClose, 4 Closed, 18 NotAvailableForTrading. Any other throws, so a new
    state is mapped rather than misread. These six were all the file held on 2026-12-13.
  - **A group's events:** each change, sorted by time (a line lists trade dates, and a day's states, out of time order); at
    one instant the later trade date's state wins; a state equal to the one before is dropped. Test groups are skipped:
    those in segment NONE, and those whose product complex (tag 1227) names TEST or AUTOCERT. Why the second: CME lists some
    test groups on real segments ($E "TEST MINI S&P FUTURES" on 64, #C and #I on 88), open through the daily maintenance, so
    until 2026-12-16 segment 64 opened at 22:01 UTC instead of 22:45 (found by ILink3). `Name` is "ES PreOpen". Folder
    `ProductGroup/<root>`.
  - **A segment's events:** Open once any of its groups is PreOpen, Open, Halted or PostClose, Closed once none is (the iLink
    rule agreed with the CME server's session), decided once per instant so groups swapping at one time do not blink it.
    `Name` is "Segment 64 Open", `TradeDate` 0. Folder `MarketSegment/<id>`.
  - **Spans:** a group's runs from its first listed change to its last; a segment's over all its groups' changes.
  - **Folder:** `TradingSessionList.GetDirectoryPath(CmeEnvironment)`, `Z:\SessionEvent\CME\Production` and
    `Z:\SessionEvent\CME\NewRelease`: sessions are data, not a server's state. CalendarDownloader files them hourly; the
    publisher puts the allocated groups' and their segments' into `<server>/SessionEvents` (2026-12-16). The CME server reads
    its served segments' folders itself, at start and hourly, and refuses to start when one is missing or empty (ILink3, CME
    75a8699).
  - **Moving to the environment folders (2026-12-16):** the old `Z:\SessionEvent\CME\{MarketSegment,ProductGroup}` (65,200
    files) were copied into `...\CME\Production` (backup `Z:\SessionEvent\CME.backup-2026-12-16`) and removed once the CME
    server's reader took `<root>/CME/<Production|NewRelease>` by default (ILink3, CME 68ade25; Cert reads NewRelease's;
    `CmeServer.json SessionEventDirectoryPath` still overrides it). `...\CME\NewRelease` starts with the week of 2026-12-13.
  - **Each box has its own Z (the user, 2026-12-16).** Every machine running the library mounts its own S and Z; the CME
    box's `/mnt/Z` is its own drive (a bind of `/home/bigaj/Z`), not this share, and nothing syncs them. Its calendar files
    come from a CalendarDownloader running on the box, started there on 2026-12-16; it filed both environments' sessions
    and the other types from that day on, and since the whole-week change it files each file's week from its Sunday.
  - **Verified 2026-12-15** on the weekly files of 11-22, 11-29 and 12-13, in a scratch harness:
    - ES in the 11-29 week gives the 15 changes of the recorded Databento status checked earlier (PreOpen Sunday 22:00 and
      weekdays 22:45, Open 23:00, Closed 22:00), each with its trade date and segment 64.
    - No two events of one download share an identity.
    - Each week: the first download appended its future events (19,478, 21,778, 21,948); the same file an hour later and a
      restart appended nothing.
    - The 11-29 file cancelled 5 events, all a segment's Closed or Open at the trailing edge of the 11-22 file (segment 38,
      CME's internal test segment, Sun 17:00 and Mon 10:00; 68 Mon 14:30; 88 Mon 15:40; 74 Mon 22:00). There the older
      file lists only some of a segment's groups, so the segment state it gives is wrong. Each was cancelled a day before it
      would have happened.
    - Times: parsing a week 0.14 s; the hourly compare about 2 s (it is quadratic); a restart 3.5 s, but 33 s when the
      files were written seconds before (measured twice in one process: 33 s, then 3.5 s for the same read).
  - **Residual:** a segment event at the trailing edge of a file can be wrong until the next weekly file cancels it. That is
    safe only while CME publishes on Sunday; an alert for a file older than 7 days by Monday is proposed, not built.
  - **History (2026-12-16)** in `Z:\SessionEvent\CME` (now `...\CME\Production`), built from the recorded Databento status (`Z:\TickHistory\Databento`,
    the outright futures' `TradingStatus` tick files; builder, log and diffs in `Z:\SessionEvent\Source`):
    - A group's change is a (time, state) pair that at least half of the day's busiest count of its contracts carry, on a
      whole second (CME's schedule is whole seconds; a velocity-logic pause, e.g. ES Mon 07:55:48.084545 CT, is market data
      and is dropped: 10,531 such pairs), then live's rules: the last state at one instant wins, a repeated state is dropped.
      The group root comes from the catalog (`Z:\InstrumentDetails\Databento`), the segment from CME's file of 2026-12-13.
    - **Trade date:** the first CME business day on or after the Chicago date of the group's next Closed. Business days come
      from the data: a Chicago date on which at least half the groups trading that week close (in 2024-09 to 2026-12 every
      weekday but the holidays; Labor Day 2026 and Thanksgiving 2026 have one group closing and are not). Past the data's
      last business day, the next weekday.
    - Segment events by live's own `TradingSessionList.AddMarketSegmentEvents`. Each event first seen when CME's weekly file
      listed it: the Sunday 09:30 UTC at or before it.
    - After the ticks end (2026-12-06 23:00), CME's file of 2026-12-13 as live would have filed it: what it lists after it
      came out (21,948 events, first seen 2026-12-13 09:30). The days 2026-12-07 to 12-13 09:30 have no sessions.
    - **Content:** 180,169 events (148,898 group, 31,271 segment) of 206 groups, 2024-09-01 to 2026-12-21, in 65,200 files;
      read back whole; no two share an identity.
    - **Against CME's own files** (11-22 and 11-29 weeks, the history's groups, each group over its own span): 3,054 and
      3,486 changes matched; trade dates differ on 0 and 0. Every other difference is a limit of the recorded status, which
      has four states only (Open, PreOpen, Closed, Halted): CME's NotAvailableForTrading shows as Closed (63 and 109: the
      grains' 13:30 CT break, the crypto groups' Saturday 08:00 maintenance, Thanksgiving); the PostClose and the 22:00
      Closed that follow it are missing (90 and 165); the trade-at-settlement groups (TA, TP, TW...) pre-open at a random
      second after 22:45, recorded as Halted at 22:45:00 and PreOpen at 00:00 (41 and 51 missing, 12 and 15 extra);
      the crypto groups' staggered pre-opens show the same (6 and 9, 2 of them Thanksgiving closes at 21:00); a Saturday
      08:00 NotAvailableForTrading after a Friday Closed is a repeat in the recorded status (17 in the 11-22 week); NKD's
      recorded status stops on 2026-11-27 (15). That accounts for all 154 and 240 of CME's changes not in the history.
    - Not covered: groups with no outright future in the recorded data (options-only groups), before 2026-12-13. So a
      segment's Open and Closed before then are computed over the history's groups only, a subset of the segment's; a backtest
      reading segment hours from that period sees the rule over that subset (ILink3, 2026-12-16).
- **Contract dates:** derived every hour from the allocated futures' headers: FirstPosition (physically settled only),
  LastTrade and FlatBy. A new date is always known (0); a moved one is first seen now. They are in the calendar for the
  GUI: a strategy reads its own contract's dates straight from its header (`Future.FlatByTimestamp`), with no wait.
- **Weather** (`WeatherRuns`, 2026-12-16; derived from the timetable until then). CalendarDownloader files each run in
  `Z:\WeatherEvent` every 5 minutes: from 8 days ahead (`Lookahead`) at its timetable's times, then, once its first or last
  file lands in the public bucket (AWS S3, anonymous listing of the exact key), at the landing time. Landings are looked
  for from an hour before the timetable's time until a day after it (`LandingWindow`, also the download's `ObservedStart`,
  so a landing is filed although it has happened); a run whose data lands more than a day late keeps its timetable time.
  - Keys: GFS `noaa-gfs-bdp-pds` `gfs.t<HH>z.pgrb2.0p25.f000` and `.f384`; GEFS `noaa-gefs-pds` `gec00 ... f000` and
    `geavg ... f384`; ECMWF `ecmwf-forecasts` `<day>/<HH>z/ifs/0p25/oper` (HRES) and `/enfo` (ENS, the `ef` files), last
    step 360 h at 00z and 12z, 144 h at 06z and 18z. ECMWF's first data goes to its paid feeds first and is never seen, so
    its time stays the timetable's; CPC's outlooks are never seen either.
  - **Timetable** (`s_weatherRuns`): median first and last landings in 2026 (ECMWF last since its 2025-10-01 schedule;
    ECMWF first is its dissemination timetable). Delays after the run time (UTC):

| Run | GFS | GEFS | ECMWF HRES | ECMWF ENS |
|---|---|---|---|---|
| 00z | 3:35 / 5:16 | 3:46 / 6:31 | 5:45 / 7:35 | 6:40 / 7:46 |
| 06z | 3:32 / 5:13 | 3:46 / 6:31 | 5:45 / 6:27 | 6:40 / 7:08 |
| 12z | 3:33 / 5:14 | 3:47 / 6:32 | 5:45 / 7:35 | 6:40 / 7:46 |
| 18z | 3:36 / 5:16 | 3:47 / 7:07 | 5:45 / 6:27 | 6:40 / 7:08 |

  The CPC outlook comes at 15:00 New York time, every day.
  - **History (2026-12-16)** in `Z:\WeatherEvent` (builder, landings and the collector's report in `Z:\WeatherEvent\Source`):
    every S3 landing of the four models' first and last files, 2023-12-31 00z to 2026-12-15 06z (17,312 runs, 38,691
    anonymous listings, 12 runs hand-checked to the second), replayed through live's polling: a timetable version 8 days
    ahead, a version at the first 5-minute poll after each landing (no earlier than an hour before the timetable's time),
    the same window and never-change-the-past rule. 44,353 versions of 18,505 runs (CPC included), read back whole; 4
    landings fell outside the window (ECMWF runs up to 38 hours late in September 2024) and were not filed, as live would
    not. Three landings are later overwrites, not the run's (GFS 2026-02-21 00z first, ECMWF ENS 2024-01-31 00z last, HRES
    2026-10-22 00z last): left out, so those runs keep their timetable time.
  - Verified 2026-12-16: the downloader started on a copy of the history filed only real changes: GFS 12z's first file at
    15:33:58, the runs that entered the 8-day window, and nothing again on the next pass.

**Strategies** (`CalendarFeed`). Each Scenario builds one feed, as `Scenario.CalendarFeed`, before its strategies.
- There is one feed per type. A strategy calls `Subscribe(filter, handler)`.
- Every minute on the clock thread, live and in a backtest, each ring's new versions go to every handler whose filter
  matches.
- A filter is a struct holding one bitset per field. An empty bitset matches any value, and `Currency.All` matches any
  currency filter. A holiday passes only a filter that names `ImpactType.Holiday`. `ContractEventFilter` takes instrument
  ids. `SessionEventFilter` takes trading statuses, one group root (empty: any group and the segments) and one segment
  (0: any).
- A handler subscribed before the clock starts gets every entry still in the ring first.
- Handlers run on the clock thread, not the strategy thread. Anything the strategy thread needs, a handler must hand
  across itself.
- Nothing allocates after the subscriptions, and the hot path is untouched.
- If one handler throws, the remaining subscribers miss that entry. The exception goes to `Clock.Exception`, and reading
  resumes at the next minute.

**Mirror.** The rings are arrays that the Mirror copies like any other.
- Both ends open them right after their `ServerContext` exists: `Mirror/Program.cs` (RunLocal) and `Mirror/MirrorRunner.cs`
  (RunRemote). So they register after the server's arrays, in the same order on both ends, and the layout hash covers them.
  The box, the desks and the phone deploy together.
- A remote copy's sequences are the Mirror's, not the publisher's. The widget therefore scans every slot rather than
  reading in order. Strategies run beside the server, on the real rings.

**Widget** (`CalendarWidget`).
- Every second it copies every slot of the five rings and keeps each event's latest version, the one with the highest
  `NicTimestamp`.
- It drops cancelled events and those before yesterday (UTC), and lists the rest by time.
- Columns: time, countdown, type, sub-type, impact, name (an economic title, a contract's root and period, a session's group root or "Segment 64", else empty), subject, details, and updated (the `NicTimestamp`).
- Filters: toggles by type and by impact, plus the column regex filters.
- Past rows are grey and the next event is yellow. "Now" is `Clock.Now` live, and the latest market-data timestamp in a
  backtest.
- It is on the phone as well.
- A layout saved with the old types (Corporate, Index, and Holiday since 2026-12-15) hidden no longer parses, so the widget
  opens with its defaults.

**Removed:**
- the 2026-12-07 window: `CalendarEvent128` and its `<server>/CalendarEvents` array;
- the LoggingServer's calendar thread (Logging does logging only);
- `ForexFactoryCalendar` and `Provider/CalendarEventFiles`;
- the holiday, corporate and index types of that version;
- its FrontMonthRoll and TickSizeChange contract events, and `EconomicEvent.Institution`.

No files of the old layout existed, locally or on the box.

**Flat by.** Kept from 2026-12-07: the decision lives on `FutureDefinition.FlatByTimestamp`, so a contract event is built
from the definition alone. `Future.FlatByTimestamp` forwards to it, and the behaviour is unchanged.

**Residuals.**
- A reader lapped by the publisher skips the entries overwritten in between, and `LappedCount` counts each lap.
- A weather run's first version, filed 8 days ahead, uses today's timetable, in history too; its landed versions replace it.
  ECMWF's first data is never seen (it goes to paid feeds first), so its time is the timetable's, in history too.
- Forex Factory has no ids. A moved release is a cancel of the old one and a new event.
- A holiday's name is Forex Factory's ("Bank Holiday"), not the day's own ("Thanksgiving"), and it has no type.
- Nothing starts CalendarPublisher or CalendarDownloader on the box yet. For a server that requires a calendar the
  publisher starts first (see the C++ handoff, P85 and P86); CalendarDownloader runs on one machine at all times.

**Verified** in a scratch harness against the real files saved on 2026-12-08: the NASS calendar, the 187 CME trading
schedules, and one live Forex Factory download. 26 checks passed:
- **NASS:** every kept release has a type and an id.
- **CME** (the holiday rule, removed 2026-12-15): 17,265 holiday events, with a cancel span of 2026-12-06 to 2027-02-28.
  - ES and ZC list exactly CME's US holidays, 2025-12 to 2028-04: Christmas, New Year, MLK, Presidents, Good Friday,
    Memorial, Juneteenth, Independence, Labor, Thanksgiving and its Friday early close.
  - No daylight-saving weekend appears.
  - Under the first rule (fixed count, whole range), ES had missed its Monday half-days. 5,206 events had been unnamed,
    and crypto, Bloomberg and Black Sea wheat regular breaks had shown as holidays.
  - 1,028 remain unnamed. They are Malaysian, Japanese, Chinese, Mexican and European holidays, crypto and event-contract
    maintenance windows of unusual length, and one weekend on which the Bloomberg index changed its hours.
- **Files:** all 17,265 holidays read back byte-identical. The amended report won. A torn line was skipped and then cut.
- **Source stamping:**
  - New events: first seen now.
  - Amended: first seen now.
  - New but already past: 0.
  - Dropped from the download: cancelled now.
  - Not due within the hour: nothing.
  - A failing streak: one alert.
  - Restarted: nothing new.
  - Listed again: restored.
- **Ring in a simulated clock:**
  - Versions are read in publish order, each within a minute of its publish time and never before.
  - A burst of 10 into 8 slots lapped the reader once, and it went on with the 8 entries left, in order.
  - The EUR filter got only its event and its cancel.
  - A restarted writer republished nothing the ring held.
  - A slot left odd was finished and read once.
  - A late reader read the whole ring, oldest first.

## Generic ticks (2026-12-08, records per type 2026-12-09)

Besides its book and trades, an exchange publishes facts about each instrument: its trading status, the settlement price,
the opening price, open interest, cleared volume, the daily price limits, and for stocks and options the official close,
auction prices and an option settlement's volatility and delta. Databento delivers the statistics in its `statistics` schema
and the status in its `status` schema. Each fact is a **generic tick**, a 64-byte record, so backtests replay them and the live
feed delivers them the same way. The daily price band, implied matching and a stock's short-sale status are also kept on the
instrument's header.

**Which one: two bytes.**
- `TickType.GenericTick` (20) says a record is a generic tick, and `TickHeader.GenericTickType` (@2, formerly a reserved byte)
  says which.
- 20 was `TradingStatus`, and `GenericTickType.TradingStatus` is 0. So a status record written before (byte 0 = 20, byte 2 = 0)
  already is a GenericTick TradingStatus: no file is rewritten and the C++ server's status messages do not change.
- `GenericTickType` 1 to 26 are Databento's `StatType` numbers, so a converter casts. The one exception: Databento's upper (17)
  and lower (18) price limits are one `TickLimit` (17) whose `Side` says which, and 18 is never written.
- **Not kept (the user's decision, 2026-12-11):** 4/5 session low and high and 7/8 session highest bid and lowest offer
  (computed from our own book and trades; 8.8 billion of the 11.3 billion CME statistic rows, 97% of them options), 12
  NetChange and 13 Vwap (computable from trades), 19 BlockVolume, 21-23 the market-wide circuit breaker levels (a halt reaches
  us as `TradingStatus`) and Databento's venue-specific 10001 and 10002 (once given 101 and 102, which no file ever held). The converter skips them and the
  StatType numbers are never reused. Kept although nothing here uses them yet: 10 `FixingPrice` (crypto, yen Nikkei and TOPIX) and
  102 `TradingSessionChange`. **Settled for stocks (2026-12-12):** 11 `ClosePrice`, 16 `UncrossingPrice` and 101
  `ShortSaleStatus` are kept; 14 Volatility, 15 Delta, 20 IndicativeClosePrice and 24-26 the auction collars are not kept,
  because no CME data and none of the five listing stock exchanges' two years (Nasdaq, NYSE, NYSE Arca, NYSE American, Cboe
  BZX, 2024-09-01 to 2026-12-10; Databento session, 2026-12-11) carries a row of them. There, only 1, 11 and 16 occur, each with
  its auction's quantity; Nasdaq also sends an open and a close with no price for a stock it does not list, which the converter
  skips. The consolidated summary feed (EQUS.SUMMARY) is not used (the user, 2026-12-12): stock statistics and status come
  only from the listing exchanges. The CME census behind it (databento-d5, 2026-12-10, every day 2024-09-01 to 2026-12-07): CME sends only
  types 1-10, 17 and 18, never 11-16 or 19-26, with no deletes; the eight free stock venues' statistics are empty; CME
  options carry no volatility or delta.
- HFT's own types start at 100 (moved from 200 on 2026-12-13, the user; no file or live message held one). They come
  from Databento's status records: `ImpliedMatchingStatus` (100) from its `trading_event` 3 and 4, `ShortSaleStatus` (101)
  from `is_short_sell_restricted`, `TradingSessionChange` (102) from `trading_event` 2. `TickSize` (103, 2026-12-13) comes from the definition's `min_price_increment`, written on a change and
  restated in each day's 00:00 UTC block; it replaced the catalog schedule's tick-size entries (see "No schedule").
- `TickType.Settlement` (7) is retired: a settlement is `GenericTickType.Settlement` (3). No file on Z: held a 7 (Databento,
  Refinitiv and RefinitivNew checked on 2026-12-08). The C++ server sent it live and changes in the same deploy (handoff P73,
  L18).
- These numbers are file and wire values: never renumber.

**The records** (`Data/GenericTick.cs`). `Tick` is the 64-byte container; `tick.As<TRecord>()` reads it as its type's record.
Every type has its own record, named after it: `SettlementUpdate`, `OpenInterestUpdate`, `TickLimitUpdate` and so on, each
holding everything its source gives (the user's decision, 2026-12-09: one record per type, nothing cut to fit a shared layout).
What records share is one struct they contain, never copied fields:
- **A statistic** starts with `StatisticHeader` (48 bytes): its `TickHeader` @0, `TradingDate` @32, `StatisticFlags` @40 and
  `IsDeleted` @41. Its own values start @48:

| Own fields | Records |
|---|---|
| `Price` @48, `Quantity` @56 | OpeningPrice, IndicativeOpeningPrice, ClosePrice, UncrossingPrice |
| `Price` @48 | Settlement, FixingPrice |
| `Quantity` @48 | ClearedVolume, OpenInterest |
| `Ticks` @48 (int), `Side` @52 | TickLimit |

- **A status** starts with its `TickHeader` @0, and its own fields start @32:

| Record | Own fields |
|---|---|
| `TradingStatusUpdate` | `TradingStatus` @32, `TradingStatusReason` @38 (@33-@37 reserved; see "Trading status") |
| `ImpliedMatchingStatusUpdate` | `IsImpliedMatching` @32 |
| `ShortSaleStatusUpdate` | `ShortSaleStatus` @32 |
| `TradingSessionChangeUpdate` | none: the event is the fact |
| `TickSizeUpdate` | `TickSize` @32 (double, the grid from now on) |

- Each record's times are the `TickHeader`'s three (exchange, sending, NIC), filled as for any other tick. The simulator
  releases a generic tick at its NIC time like a trade, so a record needs all three. Databento's status schema has no
  `ts_in_delta`, so a status record's sending time is its exchange time; a statistic's is `ts_recv − ts_in_delta`, as a book
  message's. Within a contract's file the NIC time never goes backwards and is never before the exchange time.
- `TradingDate` is Databento's `ts_ref`, at its UTC midnight, and `MinValue` when there is none. Databento sets it for a
  settlement, cleared volume and open interest.
- A price the source leaves undefined is `NaN`; a quantity it leaves undefined is `long.MinValue`. An indicative open always
  carries a quantity; an opening price, a close and an uncrossing price do when the venue provides it.
- `IsDeleted` is Databento's `update_action` Delete: the exchange withdrew the figure.
- `StatisticFlags` is Databento's `stat_flags` byte, stored as it comes, so if a bit's name proves wrong the names change and
  no file is rewritten.
- `TradingStatus` is Databento's `StatusAction` mapped to our full list (see "Trading status"; the comment on each value names
  its CME and Databento numbers). `TradingStatusReason` is Databento's `StatusReason`, with its numbers, so a converter casts.
  The reason says why an instrument halted: a limit-up/limit-down pause, pending news, a regulator, an order imbalance, a
  market-wide halt level. Every value is kept, including order imbalance and the market-wide halts, which the stock history
  never showed: a market-wide halt must not arrive as an unknown number. A reason stays on the rows after a halt (the quoting
  and resume rows), so it says why the stock last halted. Cboe BZX never sends a reason.
- The record holds the state in effect. Databento's action None means "no change", and CME sends such rows only to carry
  an event (ZL: two a day per contract, implied matching on and off). So a row with action None keeps the last state and
  its reason and writes no status record; its event goes in its own record. Without this rule, ZL's records would read
  Unknown for the whole session after each day's implied-matching-on.
- `TickLimitUpdate.Ticks` is the limit in grid ticks, which the converter works out with the tick size in force when the
  limit was set (price × `InverseTickSize`), rounded into the band: an upper limit down, a lower limit up, below zero too, since CME's limits are not always on the
  tick (6CZ8 on New Release: 0.03125 on a 0.5 tick; found by ILink3, 2026-12-29). Files converted before that hold the nearest tick, at most one past the band. `Side.Buy` is the upper limit (nothing buys above it), `Side.Sell` the
  lower. Example: ES at tick size 0.25 with an upper limit of 7193.50 is written `Ticks` 28,774, `Side` Buy.

**Status beyond open and closed.**
- **`TradingStatus.AuctionNoCancel`** (5) is the window before an open when the exchange takes new orders but no change and no
  cancel: Databento's `trading_event` NoCancel, "Order entry is allowed. Modification and cancellation are not allowed."
  `RiskLayer.MaySend` allows a create only (see "Session state is the exchange's TradingStatus"). An algo's change or cancel
  in it waits, as one in a halt does, and goes when the status moves on. The ladder shows it amber, like an auction.
  Live, the C++ server must map CME's own status to it (handoff P73); CME's pages were unreachable on 2026-12-08, so which CME
  tag values mean it is unverified.
- **Implied matching.** `InstrumentState.IsImpliedMatching` (row @139 since 2026-12-14; @67, a former reserved byte, before) says whether the exchange makes
  implied prices in this book now. The server copies it from each `ImpliedMatchingStatusUpdate`. It is on the shared header, not
  the future's, because implied matching is mostly on spreads (ZL: 38 futures, 591 spreads with status files). The converter
  restates it at the start of each day, so a backtest that starts mid-history learns it on its first day.
- **Short-sale status.** `StockHeader.ShortSaleStatus` (@168; the row is 169 bytes) is `AboveBestBidOnly` under the SEC's
  short-sale restriction (Rule 201): a stock may still be sold short, but only above the national best bid. `Allowed` means no
  restriction. From Databento's `is_short_sell_restricted`: `N` writes Allowed, `Y` writes AboveBestBidOnly, `~` writes no
  record. It is `Unknown` until the feed says, which a gate treats as restricted (enum since 2026-12-12; was the bool
  `IsShortSaleAllowed`). Every stock exchange mirrors the same restriction: about 8,800 stocks were restricted at some time in
  two years on each.
- **A new trading session.** A `TradingSessionChangeUpdate` says the exchange began a new session (its trading date moved on).
  Nothing on the header moves; a strategy that keeps session figures resets them.

**Where they go.**
- `Instrument.OnGenericTick`: a status first moves the instrument's own status (and raises `TradingStatusUpdateEvent` on a
  change); every generic tick then goes to `Instrument.GenericTickChanged`. A strategy checks `GenericTickType` and reads
  the record: `tick.As<SettlementUpdate>()`.
- `Server.OnGenericTick` looks up the instrument's header once and switches on the type. A status moves `TradingStatus`, and a
  closed one (`IsClosed`) ends the session (the product group's message-efficiency day and the fills count); a price limit moves its side
  of the band; implied matching and the short-sale status move their header field; a tick size that differs from the
  header's moves the grid (`SetTickSize`), and the daily restatement of the same one changes nothing. Then the tick is published on the
  instrument's ring, so a reader that sees the tick sees its header. A short-sale status for an instrument that is not a stock
  throws: it is a converter's bug.
- The session's end on a close is the CoreGroup thread's work: the fills count's row and the CoreGroup's audit channel have that one writer. The market-data
  thread injects a `ControlSessionClosed` (`ControlType` 205, never on a socket) before it publishes the status, and the CoreGroup thread does both at its next pass, before
  it reads any client's order. Until 2026-12-29 the market-data thread did it itself: with the CoreGroup thread booking a fill in the same row the row's sequence could
  stay odd, and every reader waited for good (HFT_cpp's test: 28 and 39 of 200 batches). An instrument in CoreGroup 0 has no such thread, so the adapter gives it no market data.
- **The simulator.** `ExchangeSimulator.OnTick` drives a contract's simulated session from its recorded status and sends every
  other generic tick to the clients; `ReleaseToServer` hands each one to `Server.OnGenericTick` when its NIC time comes.
  - `InstrumentSimulator` keeps the exchange's last status record whole. A recorded status that says something new is
    forwarded as recorded, with its three times, so it reaches the server at its recorded NIC time plus the latency, as a
    recorded trade does. Before, the simulator rebuilt it with the exchange time in all three, so it skipped the recorded
    exchange-to-NIC delay and reached the server that much early (see Simulator/spec.txt).
  - "Something new" is any field but the header (`TradingStatusUpdate.IsSameStatus`), so a change of reason under
    the same status is forwarded too. Each day's restatement of an unchanged status is dropped, as before.
  - The book and the resting orders are cleared when the status becomes closed (`IsClosed`), not again on a later closed
    record (a PostClose after a Close).
  - A contract with no recorded status gets records built from the session's hours (one time for all three), as before.
- **What CME sends.** This is from Databento's CME page (read only as a summary):
  - daily statistics: settlement, cleared volume, open interest, fixing price;
  - session statistics: opening and indicative opening price, session high and low, highest bid and lowest offer (the last
    four not kept);
  - the limits banding message: the upper and lower price limits.
  - Open interest and cleared volume are said to arrive on the next UTC day, and Friday's on Sunday. CME often sends a
    preliminary settlement first; the final one is the one to use.
- **Stocks and options.** Stocks bring the opening, closing and uncrossing auction prices with their quantity, the trading
  status with its reason, and the short-sale status (counted 2026-12-11; see "Not kept" above). They use states CME does not:
  Quoting (every stock's pre-open on NYSE American, and a halted stock's reopening window), Paused (Nasdaq's
  limit-up/limit-down pause; the NYSE exchanges send a limit-up/limit-down pause as Halted with reason 50) and Suspended
  (routine on Cboe BZX: 16,192 stocks on 515 of 571 days). What each allows is open: their `TradingRules` rows are empty until
  checked. CME options carry no volatility or delta, and OPRA is not bought.

**The file.** One `<contract>.GenericTick.Tick.zstd` per contract holds its status and statistics, in time order. It replaces
`<contract>.TradingStatus.Tick.zstd`.
- The existing status files (75,449 on Z: on 2026-12-08) come back as `.GenericTick` files from the Databento migration's
  re-parse. Nothing is renamed live, because the running daily update would keep writing `.TradingStatus` files beside them
  (decided 2026-12-09).
- A file's kind is parsed from its name, and the backtest file search throws on a name it cannot parse. So until the
  migration, no backtest of a product folder holding a `.TradingStatus` file runs from this code. None is run until then
  (accepted 2026-12-09).
- Writing the file is the Databento pipeline's job. No reader changed beyond the type check: the simulator
  opens every file in a product folder and handles each record by its type.
- Options: one file per contract, for every option product, but only for the days Databento serves free (decided 2026-12-09).

**Tick limits (2026-12-29, the user's).** Named in ticks, not prices: a price is a double, ticks are an int (the user's rule). An exchange refuses a price by two rules, and a refusal stops the algo. So an order it would refuse is not sent
(`RiskLayer.IsWithinTickLimits`, on a create and a replace; a reduce or a cancel always goes).
- **The daily limits** (`UpperTicksBound`, `LowerTicksBound`, below): an order above the upper or below the lower is refused, on either side, by the client's
  risk layer and by the server's, a manual order too.
- **The moving band** (`InstrumentState.TickBandWidth` @72): CME takes a buy no higher than a reference price plus the band and a sell no lower than the
  reference minus it. It sends the band (`MaxPriceVariation`, as the generic tick `TickBandWidth`, 104, `TickBandWidthUpdate { Ticks @32 }`) and never the
  reference. `Instrument.IsWithinTickBand` estimates that by CME's published rule: the last trade, or the best bid when that is higher, or the best offer when
  that is lower. Example, the order this was made for (Mar/May corn, New Release, 2026-12-29): last -10.75, band 2.50, so a buy at -4.75 is not sent; the
  highest is -8.25, as CME's refusal said.
  - **Why not the mid:** it is wrong exactly when the book is thin. March last at 439.00, 438.75 bid, 444.25 offered: the mid says 441.50, the rule 439.00.
  - Only a strategy's client checks it, on its algo's orders: its own feed has the trades and the book at hand, and the server need not read another thread's.
  - **The best bid and offer** are, on each side, the better of the spread's own book and what its legs' books imply, while the exchange matches implied prices there
    (`InstrumentState.IsImpliedMatching`; the user's, 2026-12-29); otherwise its own book alone. CME's rule counts implied bids and offers too. Example, Mar/May corn on New
    Release: its own book was -22.50 / 0.25, the legs 438.75 / 439.00 and 449.25 / 449.50 give -10.75 / -10.25, which is what trades. If its own bid is -10.50, that one
    counts. A side that a leg lacks is not implied. Only for legs of the spread's own product: across products the exchange quotes a spread its own way. A price
    between two of the spread's ticks counts at the worse one, and a leg's price in the spread's unit (see "Implied volume"); the first version took the nearest tick and no unit.
  - **Before the first trade** the process has seen, the reference is only known to lie between the bid and the offer, so a buy is measured from the offer and a sell from
    the bid: only an order certainly outside is refused. 438.75 bid, 444.25 offered, band 9.75: buys to 454.00, sells to 429.00. Measured from the own side (the first
    version, never run) the calendar above took no buy over -20.00, so the test quoter would never have traded (found by ILink3).
  - No band, a band of zero, or an empty book with no trade: not checked, and the exchange decides.
  - **Residual:** it is an estimate. In 7 of the 11 refusals in our logs CME named a curve value (`CrvBnd`), which it does not publish. Where that differs from our
    reference, CME can still refuse an order we send (which stops that algo), or we hold back one it would take.
  - A backtest has no band: Databento's files carry none.
- **What it does to the order:** `TryTarget` drops it, cancels a resting one that would have moved there, and the algo goes on. Strict `Target` sends it and the client's risk
  layer refuses it loudly: `OutsideTickLimits` (61), not discarded, so the algo stops on that position and an alert is raised (see "Strict Target fails loudly").
  A manual order gets the same reason, which the operator sees.
  - **Residual:** a daily limit that moves in the microseconds between a `TryTarget` check and the server's stops that algo.
- **On the desk:** Instrument Headers shows LowerPriceLimit, UpperPriceLimit and PriceBandWidth in prices, blank for none, and keeps the rows of instruments in use current
  (its status column too, which stayed as it was when the instrument was allocated).
- **Hot path:** three compares on the instrument's row, already read, and on the client a few reads of its own books (about 6 ns on an outright, 20 on a calendar with implied prices). No allocation.

**The daily price band** is on every header, so a strategy, the risk layer and the simulator read it without the feed:
- `InstrumentState.UpperTicksBound` @12 and `LowerTicksBound` @16 (row @140 and @144 since 2026-12-14; @68 and @72 before), in grid ticks.
- `int.MaxValue` and `int.MinValue` mean no bound. `InstrumentState`'s field initializers set them, so a row built in C# starts
  unbounded on both sides, and a market with a limit on one side only is still right.
  - Only `new InstrumentState()` runs them; a zeroed row (`default`) has a band of 0/0. Every row is
    built by `InstrumentDetails.NewInstrumentHeader`, which assigns a `new InstrumentState()` into the row first, so a
    built row starts with no band (checked on SR3 2023-11, 2026-12-13). Any other producer (the C++ server, a fixture) must
    do the same. No reader treats 0/0 as no band (raised by the C++ session, declined 2026-12-13): the wrong bounds must
    not be buildable, rather than be repaired by a second rule.
- Only the server writes them. `Server.OnGenericTick` takes a `TickLimitUpdate` and writes its `Ticks` to the side its `Side`
  names, with `Volatile.Write`. A deleted limit makes that side unbounded. The write comes before the tick is published.
- **An empty side is no bound** (the user, 2026-12-13). A source row with no price for a side writes a `TickLimitUpdate`
  whose `Ticks` is `int.MaxValue` (upper) or `int.MinValue` (lower), never nothing. The data says so (Databento session,
  futures on 2026-12-10): the upper side was empty on 96% of limit rows and the lower on 48%; ES's upper empties at 14:30 UTC
  when CME's equity rule lifts the upside limit for regular hours and returns at 21:01; ZN, GC and 6E never have an upper
  side and their lower is one tick, a floor. Before, the converter skipped such a row, so ES's overnight upper stayed in
  force through regular hours.
- **Not restated at 00:00** (the user, 2026-12-13; first approved, then declined the same day). CME sends the next trading
  day's limits at about 22:40 UTC and repeats them at about 00:30 UTC, so a backtest of several days carries them across
  midnight. Restating would have every daily converter run read yesterday's limits back from each contract file's tail.
  Accepted residual: a backtest's first day has no limits from 00:00 to 00:30 UTC. The other states are still in the 00:00
  UTC block (status, implied matching, short-sale status, and tick size from that day's definitions, with no carry-over).
  Limits also change intraday (ES at 13:28, 13:32, 14:00, 14:30, 20:25, 21:01 on 2026-12-10).
- In a backtest, the replayed limit reaches `Server.OnGenericTick` through the simulator, as live does. Live, the C++ server
  writes the band (handoff P73).
- **Layout change.** The pair sits side by side, aligned, from @68. The six fields after them moved down 4 bytes:
  `TradingStatusTimestamp` @76, `TickSize` @84, `InverseTickSize` @92 and the fees @100, @109 and @118. The header stays 128
  bytes.

**Hot path.**
- `InstrumentFeed.OnInstrumentData` and the simulator's `ReleaseToServer` have one constant case for every generic tick, so
  the switch stays a plain jump table. No allocation.
- `Server.OnGenericTick` now looks up the header for every generic tick, not only a status or a limit: two array reads. Then a
  jump-table switch, at most one header write, and the ring write. It allocates nothing. Statistics come a few per instrument
  per day, so the extra lookup is not measurable; not benchmarked.

**Residuals.**
- The flag bits' names and the day open interest arrives come from a summary of Databento's CME page. One downloaded day of
  ES statistics will confirm them. Since the byte is stored as Databento sends it, a correction renames enum values only.
- `GenericTickType` is a public field of every `TickHeader`, so the JSON of a trade's or a book message's header shows
  `TradingStatus` (its 0) there. Only a generic tick's value means anything.
- `Instrument.GenericTickChanged` fires for a status tick too, every time, while `TradingStatusUpdateEvent` fires only on a
  change.
- The band is in ticks of the grid when it was written. A tick-size change while a band holds does not rescale it until the
  next limit arrives.
- The Mirror's layout hash covers each array's element size and capacity, not field offsets. It does not catch the header's
  moved fields, so the lockstep deploy (handoff L18) is the only guard.
- Nothing reads `ShortSaleStatus` yet.
- Databento's `sequence` and `channel_id` are not stored.

**Verified (2026-12-09):**
- Data, Provider, Simulator, Widget, Mirror, Workspace, Logging, Chart, Calendar and Debug build. Strategy and Testing do not,
  because of unrelated, unfinished edits in Strategy.
- In a scratch harness, every `GenericTickType` has its record, each 64 bytes at the offsets above (`StatisticHeader` 48),
  each reads back through `Tick.As` and prints as JSON. `IsImpliedMatching` is @67, `IsShortSaleAllowed` @168.
  `IsSameStatus` is true for a restatement and false for a changed reason. `MaySend` gives the table in "Session state is the
  exchange's TradingStatus".
- Not run in a backtest.

## Asset class (2026-12-08)

What a future or an option trades in: `AssetClass` on `FutureDefinition` @25 and `OptionDefinition` @27 (the headers' @153 and
@155). Both took a reserved byte, so nothing moved and no deploy has to be in lockstep. It is CME's product complex (MDP3 tag
462 `UnderlyingProduct`, Databento's `underlying_product`), with CME's numbers, so a definition's value is cast:

| Value | `AssetClass` | CME products in the 2026-12-06 definitions |
|---|---|---|
| 2 | `Agriculture` | ZC ZS ZW ZL ZM ZO ZR, LE HE GF, DC GD, LBR |
| 4 | `Forex` | 6E 6J 6A M6E |
| 5 | `Equity` | ES NQ YM RTY EMD, and the crypto futures BTC ETH SOL XRP MBT |
| 12 | `Other` | A7E JCC APS A9N |
| 14 | `InterestRate` | ZT ZF ZN TN ZB UB ZQ SR3 |
| 16 | `Energy` | CL RB NG TTF |
| 17 | `Metal` | GC SI HG PL |

- `Unknown` (0) is a catalog record written before 2026-12-08, or an option with nothing to take a class from.
- CME files its crypto futures under Equity, and nothing in the definition separates them. There is no `Crypto` value until a
  venue needs one.
- 17,262 of the 2026-12-06 definitions, all options (EW, ES, LE, HE, OZC and others), carry 255, no class. The Databento
  converter gives such an option its underlying future's class when it writes the catalog, so the catalog holds the fact and
  nothing in HFT derives it.
- On futures and options only, by decision: a stock is equity and a pair is forex.
- Live, the C++ server fills it from tag 462 (handoff P74).
- Verified: `FutureDefinition` and `OptionDefinition` stay 32 bytes, with `AssetClass` at @25 and @27 and at @153 and @155 in
  the headers; the name serializes as `"InterestRate"`.

## Open items

- **Orders held over a weekend or a server restart** (the user, 2026-12-23: later). It would need no cancel at stop, saved
  orders, their re-adoption, and position ids carried into the new week.
- **Queue-position tracker** (CME server): 64 orders per channel; the 65th keeps its create-time `QuantityAhead`. A separate
  job that needs the number of live orders expected per channel.
- ~~**Multiple server workspaces collide**~~ — resolved 2026-10-07: each workspace takes the next free
  `<principal>_GUI<n>` name (see "Workspaces (GUIs)").
- **C++ mirror:** the union rule lives in `Server.OnAllocateInstrument` and must be mirrored in
  `Server.hpp` before live behaves like sim.
- **No `filled > worst` alarm:** a `Done` with `|QuantityFilled|` above the order's worst case
  would apply a negative release (a re-reservation) silently. Nothing checks for it yet; the
  per-order ledger replay from the audit is the only detection.
- **Init thread's first `OnInterject` is unguarded:** `ServerSimulator`'s Init thread calls
  `OnInterject(Timestamp.MinValue)` after the guarded admin drain, outside the Clock and outside any
  try/catch, so an exception from that one `ReadExecution` kills the process (see "Server read loops
  throw; the caller reports"). The C# code is frozen; the fix is to wrap it like the drain.
- ~~**GUI re-allocate re-runs the restart check**~~ — resolved 2026-10-05: the check moved to the
  client constructor (see "Client restart"), so a re-allocate only reseeds `WorkingRisk`.
- **Remote links: encryption and authentication** (pinned certificates were designed, then deferred).
- **An on-screen notice in the Workspace when an order is rejected** (today only the Audit Trail and
  Telegram show it).
- **Server idle-loop prefetch of hot lines** (cuts the mirror's per-pass recall cost, and the recall
  a writer pays when it comes round to a line Logging read on the previous lap). Logging's poll is
  backed off to one pass per 100 ms live (2026-10-13, "Logging polls every 100 ms live"); measure
  what is left before considering a per-ring letterbox.
- **Not planned:** a workspace registering a strategy whose algo has not connected (the server
  workspace covers emergencies).
- ~~**TCP mirror dispatches header-less rows by their first byte (latent)**~~ — resolved 2026-10-07:
  `TCPServer.cs` is deleted; the Mirror dispatches rows by array id and type. Former text: `TCPServer.ReadTCP`
  switches on the first byte of every mirrored row as if it were an `OrderType`/`AllocateType`.
  `OrderRisk` (array id 12, the server's copy) has no `Header`: its first byte is the low byte of
  `_activeTargetsCount`. Today no `OrderRisk` row is shipped: the rows are written by plain ref and
  never seq-bumped, so they read `Empty` (seq 0) and the mirror enumerator skips them, snapshots
  included. If they ever were seq-bumped, a count of 10..14 (possible with `MaxActiveTargets = 29`)
  would hit the `OrderState`/`OrderTarget`/`OrderRejected`/`Fill`/`Position` cases (12 and 13
  forwarded to a client instead of mirrored, 11 mirrored conditionally); 15..17 have no case, reach
  `default:` and mirror correctly. Every mirrored array without a `Header` has the same exposure.
  Predates this work. Keep `OrderRisk` writes plain, or fix on both the C# and C++ ends: dispatch by
  array id (or give `OrderRisk` a header); a C++ mirror dispatcher must not header-dispatch
  `OrderRisk` rows.

### Accepted residuals and declined changes

Each of these was seen in the harness or reasoned through and left as is on purpose.

- **Session-close race (closed 2026-10-21).** Orders in flight when the session closes come back
  `NotInSessionInFlight`, a discarded reason, and do not pause the algo; see "An order in flight
  at a status change". Left: an exchange refusal that reaches the server before the status does.
- **A replay values a foreign currency at today's rate.** The exchange-rate load is `ReadLastLine`,
  matching `.risklimit`, so a 2022 Nikkei backtest marks its yen at the file's newest rate rather than
  2022's. A dated scan was written and then dropped as not worth the code until a yen backtest matters;
  see "Every profit figure is USD".
- **Risk limit lowered mid-flight.** A limit lowered between the client's check and the server's
  read of the order refuses it at the server and pauses the algo. A fix (a discarded
  `RiskLimitChanged` reason) was declined.
- **Manual orders use room the algo cannot see.** See "Manual orders": the algo may be refused and
  paused; that is the user's responsibility. Only the manual order's own refusal is kept from
  pausing the algo.
- **The server rate limit is invisible to `TryTarget`.** A create or replace over the limit is
  refused with `TooManyOrdersPerSecond`, which is discarded: dropped silently, no pause, and
  `TryTarget` still returned true for it.
- ~~**Startup window.**~~ Resolved 2026-10-07: the server admits a client only once every previous
  order's state row is Done, and `Recover` runs milliseconds later (see "Client restart"). Former
  text: A previous order's final fill that lands in the microseconds between the
  client connecting and its restart check passes the check (the order is now `Done`) and can be
  counted twice in the client's `WorkingRisk.Position`: once in the seeded position row, once when
  the new process reads the forwarded `Fill`, which also releases a reservation this process never
  made.
- **Near-vs-far room priority (harness C25).** Phase 7 creates are sent before Phase 6's delayed
  aggressive reprices, so in `TryTarget` a new far level can take room the near, more aggressive
  level wanted, and the reprice is clipped at Phase 6. Declined, together with the multi-order
  over-cut (several orders each cut by the whole overshoot, see "The position check, and the
  within-limit clip"): a strategy that targets more than its limits is the bigger problem, and the
  fix belongs there.
- **CME confirmations pending** (the user is asking CME):
  1. Resolved 2026-10-05, see "A refused Create: Done first, then the reject".
  2. The duplicate-fill drop's two assumptions: in-order fills per order, and cumulative `CumQty`
     on every fill event (see "Duplicate fills are dropped by cumulative quantity").
  3. An amend acknowledged only inside a fill does not occur: CME (as we understand it) and the
     simulator send `OrderState(Acked)` then the fill. `RiskLayer` retires amends only on `Acked`;
     a violation over-reserves until `Done` rather than leaking (see "Acceptance before trade").
