# Patch log

Newest first. Each entry says what changed, why, and what it broke or unblocked.

---

## 2027-01-02 — A tick file's end is found from its end

- `TickHistory.Navigate` to the footer no longer reads every day's header: it looks in the file's last 64 KB (up to 32 MB) and trusts what it finds only when the creation time is the footer's time, which every close sets last (Spec.md "Finding a tick file's end"). Any other file is walked as before.
- `RestoreEnd` sets the creation time before it writes the old footer and cuts, so a take-back killed half-way is never mistaken for a closed file.
- For the first step of Databento's daily update, every file's end on a hard disk: ZC 219.7 s to 9.5, CL 546.2 to 32.3.
- Copies of tick files should keep their creation time; without it the file still works and is walked.
- C++: nothing to port (C68).
- Tested in scratch, and by the Databento session: 3,859 ends the same as the walk's; 247 files of three products built again byte-identical; 15 real files with days added, taken back and closed the same as before the change; a take-back killed after each step.

## 2027-01-02 — The simulator fills each contract by its own match rule

- A contract CME does not match first in, first out (grains, SOFR, fed funds, ZT, many calendars) fills in a backtest by its catalog's `MatchRule`: top order, FIFO percent, pro rata, leveling, FIFO (Spec.md "Pro rata matching"). Before, every contract filled FIFO. No switch (the user's).
- The run prints the rule of every contract that is not plain FIFO.
- New in Simulator: `MatchRules`, `MatchAllocator`, `TopOrder`, `MatchRuleState`, `MatchRuleQueueManager`; `MarketByOrderBook.EnumerateOrders` in Data. From the simulator handoff of 2026-12-31, cut down to this one change: its ghosts that follow an order, its new pick-off, the rival maker and the renamed switches are not in.
- Breaks: backtests of those contracts give other fills. A contract the simulator cannot fill by its rule stops the run before the first message, as does such a contract with price files only.
- A backtest that fails while it starts ends with exit code 1, for whatever reason. It ended with 0 and no fills.
- C++: nothing to port (C67).
- Tested in scratch on recorded data: 27,185 real orders replayed as ours, lots at the wrong order from 3.8-14.2% down to 0.1-0.4% on ZC, ZS, ZW, ZT and SR3; MNK, MNI, MES, GC and 6E as before, every book and fill; six contracts with a rule the same as the handoff's code with its other parts off, every book; 8,448 combinations of rule, settings, type and file kind decided as the handoff does; a refused contract and a file broken at the start end with exit code 1; NativeAOT builds.

## 2027-01-01 — Desks and phones update from HFT_releases

- `AppBuild.ReleasesUrl` points to the new public repo `HFT_releases`, which holds builds only, so the source repo `HFT_csharp` can be made private (the user's). `Publish.ps1 -Release` makes the release in both, because builds up to 29977349 still ask `HFT_csharp`; a repo that already has it is passed over, so a run that failed halfway can be repeated.
- `HFT_csharp` stays public until the relay, every desk and every phone runs a build with this change. One left behind needs the new zip or APK by hand.
- C++: nothing to port.

## 2027-01-01 — Broken tick data is refused, not replayed

- A tick file may not go back in time, hold an order message that does not fit the book, or leave the book crossed while the market is open (the user's: fix the data at its cause, check it with the simulator's own book, and fail loudly). The writer refuses to write the first; the reader and the simulator refuse all three, naming the contract or file, the time and what to do.
- `Data.RecordedMarket` holds the last two rules. The simulator plays every recorded order message through it, and the new `TickHistoryCheck.ThrowIfBroken` plays a written file through it; the Databento converter runs that on each day it writes.
- A backtest that meets a broken file replays everything before it, then stops: alert, console, exit code 1. Before, a fault on a file's reading thread killed the process, and one on the clock thread showed only in the alert file.
- `TickHistory.GetEnd` and `RestoreEnd` take a written day back, byte for byte, so a day that fails the check no longer means rebuilding the product.
- Found on the way: `TickQueue.TryPeek` read "empty" before "end of file", so an event written just before the end could be missed. The two are now read the other way round.
- Each `TickHistoryReader` has its own decompressor (found by the Databento session). They shared the one of their `TickHistory`, so a reader opened after another was closed half-way, or beside another, failed with "Data corruption detected" on a sound file. Backtests were not affected: they open each file once.
- Breaks: a backtest over a file made before the converter had its new rules stops at the first bad night (about a third of the contracts, nearly all on 2026-07-30). PRODUCTION is not rebuilt until the rebuilt files are in place.
- C++: nothing to port (C66).
- Tested in scratch: the writer refuses for each kind of file (20 checks); 4,473 file queues broken at random points, 891,049 messages, none lost, none hung; 269 written files taken back byte for byte and the day written again the same; 243 files from both libraries identical; the check on 927 random contracts, 902 sound, 23 with a late order at midnight, 2 crossed by dead orders (2025-11-28), no false alarm; Nikkei stops at 2026-07-30 00:00 on today's files and runs through on rebuilt ones (487 fills); fills unchanged on ordinary days (Nikkei 454, soybeans 10,070); no slower.

## 2026-12-30 — One implied button on the ladder, and one to collapse the empty prices

- The two buttons are one, a white chain link on its colour, that steps through three (the user's): implied volume only while the exchange matches it (blue, the default), hidden (gray outline), always (orange). `LadderImpliedMode`, saved in the layout.
- Every ladder has a second button that steps through every price (the default), ×5, ×10 and fully collapsed: an empty price shows only at that multiple of the tick size, or not at all (`LadderCollapse`). The button shows the step as a price (BTC 25 and 50); a widget's title is cut short when its buttons leave no room. It replaces hiding a spread's empty prices between whole ticks, there since 2026-12-29; `Spread.GetTicksPerWholeTick` is deleted.
- The coloured buttons (the title bars', and the green, orange and red ones) keep their colour under the mouse, a shade darker, where the theme painted them gray (`ButtonStyles.axaml`).
- The scroll is held on the market's middle after the new rows are laid out: before, adding many rows at once cut it short.
- C++: nothing to port (C65, GUI only).
- Tested: checks of the real widget off-screen on the ETH Mar/Apr 2027 calendar and BTC Mar 2027: each mode with matching on, off and off for the spread alone, the four price settings, the middle staying in place, the buttons under a mouse, and layouts saved and older.

## 2026-12-30 — A strategy workspace imports risk limits, and has no Requests tab

- Risk Limits in a strategy workspace: right-click anywhere on Limits, Import Risk Limits, Files… or Folder… (the user's). It is the server workspace's Import Requests on the same files by the same rules, but each file edits the strategy's own limits at once. `ImportRequests` is now `ImportRiskLimits`.
- The Requests tab shows in a server workspace only: requests are made for the firm's limits.
- C++: nothing to port (C64, GUI only): the edits are the `ControlRiskLimit` the edit window already sends.
- Tested: 29 checks of the real widget off-screen against a server in both workspaces: files, folder, a cancelled dialog, an empty file and an unknown symbol skipped, the grid, the file on disk, the other strategy and the firm untouched, and the server workspace's requests as before.

## 2026-12-30 — The risk limit window says whether it edits or requests

- Request RiskLimit opened a window titled Edit Risk Limit (the user found it); it sent a request all the same. `RiskLimitsWidget.EditRiskLimit`, which knows which was clicked, now sets the title.
- C++: nothing to port (C63, GUI only).

## 2026-12-30 — A new ladder is 548 high, so two stack in a maximized workspace

- `LadderWidget.DefaultHeight` 575 to 548 (the user's). A maximized workspace on a 1920x1200 monitor at 100% has 1129 inside, 32 of it the menu, so 1097 for widgets; two ladders at 575 needed 1150 and the lower ran off the bottom. A saved layout keeps its own sizes.
- C++: nothing to port (C62, GUI only).

## 2026-12-30 — A backtest strategy can limit its fills per session

- `Strategy.SetRiskLimit` takes `maxFillsPerSession` as well (the user's), the lots filled in a session, buys and sells together. Left out, there is no fills limit, as before; live it still does nothing.
- C++: nothing to port (C61, strategy library only).
- Tested: a scratch backtest of `TemplateStrategy1` (ZC Mar27, 2026-11-02 to 11-04): 1,686 to 2,081 lots a session with no limit, exactly 50 with a limit of 50, and it traded again after each close.

## 2026-12-30 — The ladder has a button for real implied volume and one for illustrative

- Two link icons in the ladder's title bar (the user's): blue shows the implied volume the exchange is matching now, on by default, as the ladder did before; orange shows the volume it is not matching now, which
  nobody can trade, off by default. Saved with the layout. The check of `IsImpliedMatching` moved from `Spread` to the ladder.
- C++: nothing to port (C60, GUI only).
- Tested: 13 checks of the real widget off-screen: each button with matching on, off and on for one calendar only, an outright and a spread, a layout saved and opened, and one saved before the buttons.

## 2026-12-30 — Profit marked at the implied quote; an outright's ladder shows its implied volume

- **Implied quote** (the user's): `Instrument.TryGetImpliedQuote(out ImpliedQuote)`, the tightest bid and offer there is for an instrument through its own book or any chain of the calendars and outrights
  linked to it, in prices, with the lots; whether or not the exchange matches implied prices. `Instrument.Spreads` holds the spreads an instrument is a leg of: each adds itself when it is first subscribed.
- **Profit.** `Position.ImpliedProfit` marks at it, and the profit series, the Positions widget and the ladder's header now show it. A strategy that trades spreads holds months whose own books are nearly
  empty: marked at their own mids, the metals spreads' curve ran from +560,000 to -800,000 dollars in four days in which their spreads made between +100 and -877. `Position.Profit` is unchanged: strategies'
  loss stops read it, one on its hot path.
- **Ladder.** An outright's ladder shows, on the dim rows a spread's already had, what each calendar it is in makes with that calendar's other month (`Spread.AddImpliedMarketByPrice`), while the exchange
  matches implied prices.
- **NaN for a blink.** A GUI's quote read that met a write of the same row gave up until the next refresh and the profit showed `NaN` (0.4 to 0.5% of reads of a busy book in a backtest); it now tries again.
- **A backtest's leg prices.** A simulated spread fill books its second leg at the middle of that month's implied quote, not of its own book, which gave 0.00 for an empty one: each month's profit, and the
  split between realized and floating, are now right in a backtest; the totals were and are. CME's own rule (the last trade) was looked at and declined (the user).
- The two-leg +1/-1 rule is `LeggedHeader.IsOneToOne()`, used by `Client.GetInstrument` and `Spread`.
- C++: only the retry in `Context.TryGetQuote`, already ported on its branch `position-ids` (C59). No layout, wire or server change.
- Tested: 48,896 implied quotes the same as the best of every path tried one by one; 32,818 the same in a GUI as in a strategy; a microsecond for 10 months and 19 calendars, no allocation. The metals
  calendars' backtest of 2 to 5 November, marked both ways each minute: numbers in Spec.md "Implied quote". The outright's ladder against CME's own implied trades: gold 839 of 861, silver 801 of 811.
  No order moves: the backtest's 55,871 order messages to 5 November 12:00 UTC are the same with the library before the change and after it.

## 2026-12-30 — Strategies build against PRODUCTION; Staging is gone

- The user replaced the Staging snapshot by `PRODUCTION\PRODUCTION\bin\<Configuration>\net10.0`: the library as `Build` last built it, and `PRODUCTION.dll`, the code the strategies share. A library change
  reaches them after `Build`, then `PRODUCTION`, are built. `Strategy.targets`' two properties are now `ProductionBin` and `ProductionNativeDlls`; comments and Spec.md follow.
- Bitcoin, QueueConveyor, Template and the Crypto research projects still name the Staging folder themselves and do not build until they are pointed at PRODUCTION.
- C++: nothing to port (C58). Build files only.
- Tested: `Build` and `PRODUCTION` build, Debug and Release; the strategy codebases resolve the library from PRODUCTION.

## 2026-12-30 — Menu icons are drawings; an IsFrontMonth column in Instrument Headers

- **Menu icons.** The phone showed none of the menus' emoji (found by the user): they were text in a named emoji font, and Android gives its emoji font no name to ask for it by. Each is now a drawing in
  `Widget/EmojiIcons.axaml` (Microsoft's Fluent Emoji, flat style, MIT licence), found by its emoji in `WidgetMenus.NewEmojiIcon`; no caller changed. On the desk they look as before, a little larger.
- **IsFrontMonth.** The Instrument Headers grid says, after Contract, whether a future is its product's front month now; blank for any other type (the user).
- C++: nothing to port (C57). No layout, wire or server change.
- Tested: all 13 drawings in a natively compiled menu, off-screen; the Workspace and the phone app build. Not yet looked at on a phone.

## 2026-12-30 — A strategy that trades only spreads has its profit series

- `ProfitSeries.Add`: a spread's legs are added with it, each position once, and the spread gets a profit and a position series of its own, which feed no root, group or book. Before, a spread was
  skipped and its legs were recorded only if the strategy got their positions itself, so Equity's Spreads (found by the user) had an empty `Profit` series and no other. The entry of 2026-12-28 that
  says the profit series were always right was wrong for such a strategy.
- A live strategy with spreads gains two series per spread at its next build; its totals do not change if it already gets its legs (`SpreadLadder`).
- C++: nothing to port (C56). No layout, wire or server change.
- Tested: Equity's Spreads, 1 to 6 October, legs also got by themselves after the spread: at each of 4,075 minutes the roots, a group and the book equal their legs; the same trades as before.

## 2026-12-29 — Core group 1 is Crypto; a strategy can turn a future down before it gets a row

- `CMECoreGroup.Reserved` (1) is now `Crypto`: the user gave cores 4 to 6 to CME's crypto futures (segment 74, channel 326) on Production, and a strategy names its group by this enum. Same value; nothing used
  the old name. A NewRelease server, which used cores 4 to 7, can no longer run beside Production.
- `Strategy.GetFuture` and `GetFutureChain` take an optional `isWanted` (`FutureSelector`), asked of each candidate before any is onboarded. Why (the user, 2026-12-16): the live MNQ strategy had a position on the
  expired December. MNQ, Second, Nikkei, the calendars and gold each ask for a contract still trading. Written 2026-12-16 and in every Staging since; committed now because Equity and Metals do not build without it.
- C++: nothing for either (C# strategy library).
- Tested: the FutureSelector on 1,999 fills of the second-month strategy, 658 of micro gold and the whole Equity program, 29 Nov to 1 Dec, the same on the library of 28 Dec and of today. The rename: it builds.

## 2026-12-29 — A spread's ladder shows its implied volume

- **The ladder** (the user's): while the exchange matches implied prices in a spread, the volume its two legs' books make is shown price by price, on rows of its own
  behind the regular ones (`Spread.NewImpliedMarketByPrice`). A tick finer than the legs' has a row only when something is on it.
- **The view** of every ladder is held on the middle of the market, so rows coming and going above it no longer move the prices.
- **Two mistakes in the band** (`Spread.GetBestTicks`), found on the way: a price the legs make between two of the spread's ticks was taken at the nearest tick and is
  now taken at the worse one, as CME trades it; and calendars quoted in another unit than their legs (ZQ, SR1, SR3, TBF3, TI3) got an implied price 100 times too small.
- C++: P114, `GetBestTicks` amended. The rest is GUI (C55).
- Tested: 24,000 random books of eight spreads against a brute force in decimals (equal ticks, finer ticks, another unit, a butterfly), no difference; whole ticks of the calendars of
  all 293 products; the 73 checks of the limits; the widget off-screen on recorded corn, palladium and euro books. The band costs the same as before.

## 2026-12-29 — A spread's band is measured from the tighter of its own book and its legs'

- `Instrument.IsWithinTickBand`: the best bid and offer are now, on each side, the better of the spread's own and what its legs imply while implied matching is on there
  (`GetBestTicks`, the user's); before the first trade a buy is measured from the offer and a sell from the bid. Before, a calendar with a thin book of its own and no trade
  dropped every order: Mar/May corn on New Release, own bid -22.50, band 2.50, so no buy over -20.00 while it trades at -10.50. Found by ILink3 before it was ever run.
- `Server.StopAlgosSharingLeg` is public: CmeServer calls it for a trade no position shows.
- C++: P114's client part and P113, amended. No layout, wire or server change.
- Tested: 73 checks (implied on and off, either book the tighter, a leg with no offer, an old trade, the night's order). The clip costs about 6 ns more than before the limits on an outright, 20 on a calendar.
  Also Production's two open Nikkei positions, on copies of their files in the old form: loaded by the server and the strategy, counted by the limits, traded to flat.

## 2026-12-29 — A spread has its own algo status; prices the exchange would refuse are not sent; the limits on the desk

- **Statuses.** An outright and a spread each have their own switches again: a refused order, a Stop, a Reduce Only or a Resume moves its own position's and no
  other's. This undoes P101. Why (the user's): a mixed strategy runs separate algos on its outrights and spreads, and a failed order of one must not halt the others.
  A fill that cannot be right still stops every position of the strategy that shares a contract with it. Accepted: March stopped by hand leaves Mar/May trading.
- **Reduce only on a spread** reads its legs, as before: each must move toward flat and not through it.
- **Prices.** An order outside the exchange's daily limits, or past its price band, is not sent: `TryTarget` drops it and the algo goes on; strict
  `Target` is refused loudly (`OutsideTickLimits`, 61), which stops the algo, the same for both limits. A manual order outside the daily limits gets the same reason. Why: CME refused the test quoter's buy of Mar/May corn at -4.75, highest allowed -8.25, and that stopped it.
  The band is new: generic tick `TickBandWidth` (104) into `InstrumentState.TickBandWidth`. CME's reference is not sent, so the client estimates it.
- **Names:** `PriceLimit` (17) and `PriceLimitUpdate` are now `TickLimit` and `TickLimitUpdate`: they hold ticks, and price means a double (the user's). CME's tick-size tables say so in their names: `TickRuleType`, `TickRule`, `TickBand`, `TickBands` are
  `TickSizeRuleType`, `TickSizeRule`, `TickSizeBand`, `TickSizeBands`, the shared array `TickSizeBands`, and the files `<server>/TickSizeRules/<rule>.ticksizerule` (none existed). Catalog files keep the key `"TickRuleType"`.
- **Layout:** `InstrumentState` 72 -> 80 bytes, each type's own state @200 -> @208. Every process and desk package must be rebuilt together.
- `Widget/InstrumentHeadersWidget`: LowerPriceLimit, UpperPriceLimit and PriceBandWidth columns (in prices), and the rows of instruments in use now stay current (their trading status was as at allocation).
- C++: P113, P114, P115.
- Tested: a server, two strategies and both workspaces' clients on ZC March, May, July and their spreads (64 checks: each switch alone, refusals, late and unknown fills, reduce only from ten pairs of legs, limits on both sides, the band by trade, bid and offer, `TryTarget` dropping the order and going on, `Target` refused and stopped, for both limits). Every test of P100 to P112, those that expected a spread to follow its legs changed. A recorded day in the simulator: the server's fills identical, 4,263 on the YM spread and 48,912 on YM and MYM, but for the order numbers, which count from the start time. The best-effort clip with a band set costs 4 to 15 ns more than before (9 at the median, on a busy PC: 27 against 36; 20.0 against 23.6 on a quiet one before the no-trade rule), no allocation. The two limit columns on a local Mirror and Workspace, a limit moving while shown; the PriceBandWidth column was added after and not yet seen on a desk.

## 2026-12-29 — A close is handled on the core thread; a refused increase gives its lots back

- **A market's close:** the market-data thread reset the fills count and ended the message-efficiency day itself, in rows its CoreGroup's thread writes. Two writers at once could
  leave the risk row marked as being written for good, and every reader waiting. Now it injects a `ControlSessionClosed` (`ControlType` 205) and the CoreGroup thread does both.
  The server's count is reset at that thread's next pass, before it reads any client's order, no longer before a client sees the status.
- **A refused increase:** `RiskLayer.OnOrderRejected` is told whether the lots were reserved (`isReserved`), instead of inferring it from who refused. An amend the
  adapter refuses while its session is down gives back what the server had reserved. Before, 2 working and an amend to 9 refused counted 9 until the order ended.
- Both found in ILink3's review and by HFT_cpp.
- C++: P111, P112. In the NewRelease build, as P110.
- Tested: closes sent while the core thread books fills, 200 batches, three times: no reader stuck (before: three batches left one stuck, where the test ends), the count 0 after the last close. An amend to 9, one to 1 and 40 more refused with 2 working, on an outright and a spread: 2 on every leg (before: 9). Every test of P100 to P110, and the same recorded day.

## 2026-12-29 — A fill that cannot be right stops the algo on its position

- Why: a fill after its order ended, or of an order the server does not know, means something is wrong that nobody has found yet. The user's rule: alert, and stop the position.
- **Late fill:** still booked (P102). Then the algo is stopped on that position, its algo orders there are cancelled, and the new `Server.Alert` event is raised with the text.
- **Refused fill** (an unknown order, or not of its event's order): throws as before, now after the algo is stopped on the position the order names. The exception is an
  `InvalidOperationException`; it was an `ArgumentOutOfRangeException`.
- Nothing else stops: other contracts, other strategies, manual orders. A missed fill sent again after a restart and an earlier week's fill stop nothing; the
  earlier-week check now comes first, so that such a fill never stops the position that has its number now.
- `Server.Alert` has no subscriber in C#, where the text is printed; CmeServer sends it to its alerts.
- C++: P110. In the NewRelease build (the user, 2026-12-29: the run waits for it).
- Tested: two strategies on March corn, one also on May, the spread and wheat, with a manual order (18 checks); 20,000 random orders, cancels, fills and late fills (1,724 late) against a model; every test of P100 to P109. An ordinary fill costs what it did: 253 ns against 267, a spread fill 535 against 551 (means of six rounds each), no allocation. A recorded day in the simulator: on the YM spread the same 4,263 fills; on YM and MYM about 48,600, none late, but main itself gives 48,568 to 48,912 from run to run: the strategy's own files lose blocks of lines when Logging falls behind in a fast backtest (known, see Spec.md); the server's files are identical.

## 2026-12-28 — An error reading a server's file names the file

- Why: a damaged file ends the server's start, and the error said only what was wrong in it, not which of up to seventy files it was (asked for by ILink3).
- `Json.Deserialize<T>(json, path)`: on a failure it throws `InvalidDataException`, `Json.Deserialize: {path}, must hold JSON of {type}; correct the file or restore it: {why}`, with the
  original inside. The 14 reads of a server's start use it: core groups, rate limits, exchange rates, tick rules, fees, message efficiency, risk limits, positions, fills
  and the week's clients, instruments and positions.
- Tested: a position, a risk limit and a rate limit file cut short.
- C++: P109. Not in the NewRelease build, which stays on `ec38e71`: it changes a message only.

## 2026-12-28 — Missed fills of an earlier week are refused; the order ticket takes a price of 0

- **A missed fill** (one the last server missed, sent again) that traded before this week began throws and is not booked: order and position ids start over each week, so it
  would have moved whatever position has the id now. The message names it; correct the position by hand. `OrderIdAllocator.GetWeekBegin` is the one rule for when a week begins.
- **The order ticket** starts a new order at the book's centre also when that is 0, a normal price for a spread; before, it kept the last instrument's price
  (`SendOrderViewModel.TryGetCentreTicks`).
- **A held position whose contract is no longer listed** stops the live server's start (the user's). `LoadPositions` always threw for it; CmeServer passed over it.
- Tested: a fill of last week refused in the crashed runs of P100, everything else there unchanged; six books in the ticket; every test of P100 to P107.
- C++: P108.

## 2026-12-28 — A held spread no longer stops a new week's start

- Why: at a week's first start `LoadPositions` allocated a held spread's instrument without its legs', so the start failed (`Index was outside the bounds of the array`)
  whenever the spread's file came before its legs', or the legs were not held. Found by HFT_cpp; as old as `LoadPositions`.
- `Server.OnAllocateInstrument`: the walk over a spread's legs moves from the public method into the private one every caller uses. No line is added.
- Tested: a calendar held alone, and with its legs, at a week's first start; every test of P100 to P106.
- C++: P107.

## 2026-12-28 — A position with no core thread stops the server's start

- Why: the user's rule, "the server should fail loudly and not start". A position whose segment the run does not serve has no thread to own its rows. `282111e`
  ended such a start with a null reference, and only when the week's file gave the position order rows (found by HFT_cpp).
- `Server.AllocatePositionRows` checks first (`ThrowIfNotServed`): the CoreGroup has a thread, and a spread's legs are in the spread's. At startup the exception, naming
  the contract, ends the start; later only the ask is refused.
- It counts flat positions of the week's file too: a segment cannot be taken out in mid-week.
- Tested: both files, a refused strategy, a refused spread, every test of P100 to P105, and the mock's spread backtest (the same 1,764 fills).
- C++: P106. CmeServer must end with the message.

## 2026-12-28 — A position's rows have one writer, and the server reads its two queues with one method

- Why: the listen thread (a strategy restarting) and the admin thread (a position's order rows, a new spread's status) wrote rows the core thread also writes, and a
  shared row's "lock" does not keep a second writer out. Found by HFT_cpp, confirmed in C#: a row can be left mid-write for good, and whoever reads it hangs. Rare.
- They now hand the change to the core thread through its injection queue (the user's design), with the messages a user's clicks send. New: `ControlPositionRows`.
- `ReadExecution` reads the injection queue and the clients' channels with one helper and one handler (`ReadMessages`, `OnExecutionMessage`). `InProcessSocket` carries
  any message, not order targets only.
- A strategy that asks for a position the server had loaded waits until its order rows are written.
- Tested three times with the core thread running (Spec.md "A position has one writer"), and the tests of P100 to P104 again. No measurable
  cost: an empty pass 17 ns, was 18; a pass that reads one message 101 ns, was 105. The mock's spread backtest gives the same 1,764 fills and profit.
- No layout, wire or lockstep change. C++: P105. The live server is C++, so production is protected once it is ported and deployed.

## 2026-12-28 — Late fills, spread rounding, GetSpread, and the order of spreads

- **A fill after its order ended** no longer releases the order's reservation a second time, and is booked once. `Server.OnFill` marks it (`Fill.IsLate`, @53, a
  reserved byte before); neither `RiskLayer` releases anything for it. Before: a cancelled buy of 4, then its fill: position 4, reserved -4; sent again: 8 and -8.
- **Rounding.** `FloorToTicks`, `CeilingToTicks`, `FloorPrice` and `CeilingPrice` take a price within 0.000001 of a tick as that tick. A difference of two prices
  came out one tick off 25 to 30% of the time at ticks such as 0.1 and 0.01.
- **`Strategy.GetSpread`** needs both legs on the asked root and returns the nearest that fits. Live it returned a longer calendar, or one with a leg on another root.
- **The order of spreads.** Publishing a product's spreads in any order but nearest first throws (the user's rule). The library does not sort: whoever publishes
  does (Spec.md "The order of spreads"). A backtest that loads LNG's spreads throws; every other product is in order.
- Tested against the code before, 27 late-fill cases and 20,000 random events, 11 order and `GetSpread` cases, the five crashed runs of P100. No measurable cost,
  no allocation: a fill through server and strategy 277 ns, was 270; a spread fill 574 ns, was 580 (medians of a few runs; they vary by more than that).
- No layout or lockstep change; fill lines on file gain `IsLate`. C++: P102, P103, P104. The CME server already publishes in that order (HFT_cpp checked both catalogs).

## 2026-12-28 — A spread's algo status is the strictest of its legs'; spread rows leave the Risk Limits window

- Why: stopping March left the Mar/May spread trading March. A spread now has no switch of its own (the user's design): stopped if a leg is stopped,
  else reduce only if a leg is, else live. Stop, Reduce Only or Resume on a spread sets its legs, for a strategy and for the server's master alike.
- `Server.OnControlAlgoStatus` keeps the spread's row in step, so the order checks are untouched: no cost on the hot path.
- A refused spread order now stops the strategy on both legs, not on that spread alone.
- The Risk Limits window has no spread rows: nothing checked an order against them. Position orders did clip their target to them, and now
  clip to the legs' (`Context.GetMaxPositionQuantity`).
- Tested with a server, two strategies and the real windows, 48 checks; the mock's spread backtest gives the same 1,764 fills (Spec.md "Algo stop").
- C++: P101. The live server is C++, so production has the new statuses only once it is ported and deployed. No layout or wire change.

## 2026-12-28 — A server asks about each client process once a pass, however its clients are spread

- Why: `f1b2446` remembered only the last process asked about, so processes that connect at the same time, their links alternating, were asked about
  at every link: no saving (the user's question).
- `ServerSocket.PollPids` keeps the pass's answers by process id. 1,200 links of 3 alternating processes: Logging idles at 0.14 cores, was 0.52.
- Tested on Linux: one of 3 processes killed closes its 400 links and none of the others; the same with 12 processes.
- C++: nothing to port (C54).

## 2026-12-28 — 8,192 saved series per server, not 1,024

- Why: every saved series is a link to Logging, which took 1,024; quoting every listed spread needs about 1,200 (Ags).
- `LoggingServer.Capacity` 8,192. A live series' ring is 64 KB, not a 2 MB huge page (the box has 4,096); a backtest's stays 2 MB.
- `ServerSocket.PollPids` checks each process once in a run of its clients: Logging idles at 0.18 cores with 1,200 series, was 0.54.
- Tested on Linux with 1,200, 4,000 and 7,900 series: all points on file (Spec.md "Saved series").
- C++: nothing to port. No lockstep: Logging reads a link's ring length from its connect request.

## 2026-12-28 — A fill the last server missed is booked when CME sends it again

- Why: after a server crash the order rows are empty, so a resent fill threw `unknown clientOrderId` and the position stayed wrong (found by
  HFT_cpp; outrights and spreads alike).
- `Server.OnMissedFill`: a fill of an order made before this server started is booked to the positions its ids name, in each book whose files lack it.
  `LoadAllocatedPositions` reads what the files hold, so nothing is booked twice. Other unknown orders still throw, with a message that names the fill.
- `OrderIdAllocator.RaiseGeneration`, called as a client connects, and the client's `isReserved`: an earlier process's order releases nothing here.
- One lock guards the sets of booked fills, as several CoreGroup threads can book missed fills at once (found by HFT_cpp in 138c0bf).
- Tested over five crashed runs (Spec.md "A fill the last server missed"). No layout or wire change; nothing on the normal fill path.
- C++: P100. The live server is C++, so production has this only once it is ported and deployed, and CME keeps its sequence number after `OnFill`.

## 2026-12-28 — Strategy source on private GitHub repos, pushed by every deploy

- Why: no PRODUCTION folder was in git; their history was backup folders and the box's build copies.
- Eight private repos, one per folder: Dairy, Equity, Forex, Grains, Livestock, Metals, Mock, Template. Source only.
- `PublishAndDeploy.ps1`: for a strategy solution with a `.git`, commits the folder before the build and, once the box has it, tags
  `build-<number>` and pushes, after asking GitHub that the repo is private. HFT's own deploy is unchanged.
- Tested with the build and the box faked (Spec.md "Strategy source on GitHub"); no real deploy has run with it yet.
- Not covered: Grains and Livestock reference `PRODUCTION_SpreadLadder`, which has no repo.

## 2026-12-28 — A spread's row is charged its legs' fees

- Why: the header of a spread took its root's fees file as if a spread were one contract, so its row showed half a calendar's fees
  (LE 0.66 a spread, must be 1.32), and none where the root has no file (NOB).
- `ServerContext.OnInstrumentHeader` stamps a spread with its legs' fees added up, each times the leg's contracts
  (`ServerContext.NewSpreadFees`), so its row's fees and profit after fees equal its legs' together. Outrights are unchanged.
- A spread's legs must be published before it, live as in simulation (the user's decision). The CME server publishes most spreads before one of
  their legs today, so it must change its order before, or together with, the C++ port of this: otherwise it throws at startup.
- New throws, both at publishing: a leg not published yet, and a leg charged in basis points.
- Tested on a scratch copy against the code before: 11 checks pass, the ones on spreads fail on the old code (Spec.md "Fees").
- Saved spread rows keep the fees they booked. No layout change; the fill path is unchanged.
- C++: P99. Until it is ported, live spread rows still show one contract's fees.

## 2026-12-28 — The Positions widget no longer counts a spread's profit twice

- Why: a spread fill moves the spread's row and its legs' rows, and `PnL:`, `Rlz:` and `Flt:` added up all of them. In one ETH
  backtest (8 spreads) the realized total read 332.20; the legs, which are the money, made 152.30.
- `PositionsWidget.Refresh` shows a spread's row but leaves it out of the three sums. The profit series were always right: they skip spreads.
- `ProfitSeries.Add`: its comment said a spread's own profit is always zero; it is not, and now says why it is skipped.
- C++: nothing to port. No layout change; GUI only.

## 2026-12-25 — Three ways an order id or a subscribe could hurt another strategy, closed

- Why: found by the C++ port of P96 and P97; reproduced here before fixing. All three came with, or got worse through, position
  ids and shared rings; no strategy is known to do any of them.
- **An algo's new order always goes out on its own position** (`Position.TryAllocateOrderId`). Before: S2 sending from an id of
  S1's position was refused, and the refusal stopped S1.
- **`InstrumentFeed.Subscribe` throws inside a market-data callback.** Before: it read the shared ring on, over the message the
  callback was called for; in the test the strategy crashed. A roll belongs in a timer.
- **A create writes only in its own position's order rows, and never over a live order** (`Server.OnOrderTarget`,
  `RiskLayer.ValidatePosition`, `OrderRejected.OrderRowNotOwned`). Before: a refused create took over another strategy's live row, whose
  fill then threw and was not booked. Refused this way, the sender gets the reject alone. This reverses the earlier decision to
  rely on clients behaving: with rows in one shared table, one client's wrong slot is another strategy's order.
- Tested: a scratch harness (`fixtest`) sends each wrong id and subscribe on purpose: the bugs show on the old code, every check
  passes on the new. The live-mode harness (three phases) passes; a day's ZC backtest, outright and spread, is byte-identical
  (144,890 and 1,492 events).
- Hot path: an 8-byte copy per create on the client, a few compares per create on the server, two flag writes per pass of the feed.
  Six alternating runs: no step slower, 0 B.
- Not changed: an id that names no position at all still throws in the server (`ThrowIfInstrumentIdOutOfRange`), as before.
- C++: P96 and P97 have the additions; no layout changes.

## 2026-12-25 — Positions have ids of their own; any number of instruments; one market-data ring per product group

- Why: the user, 2026-12-17: a server could use 64 instruments (a `Bitset64`); grain spreads alone are 3,374, stocks and options
  to come. The ten points were agreed one at a time from 2026-12-21 to 2026-12-24, then "implement all ten points".
- Order id: `localArrayIndex 6 | positionId 18 | clientId 6 | isManual 1 | isServerPosition 1 | generation 32`; the generation
  starts at the week's milliseconds × 4 + 1. Strategy and instrument come from the position's row.
- Positions in two pools (`ServerPositionId`, `StrategyPositionId`); `PositionHeader` in two cache lines, the first naming the
  position, its order rows and a spread's leg positions, the second moved by fills. Order rows: 64 per client id for manual
  orders, 1 to 64 per position (8 unless asked) for algo orders. `ServerHeader` holds capacities and counts instead of a set.
- Strategy 0 has no rows of its own and no detached socket: its book is the server's position less every strategy's. Risk-limit
  requests are for the firm's limits only. Controls name a position by a template order id.
- A returning strategy starts stopped, with its behaviours and position order cleared. The week's positions are kept in
  `<server>/Positions/<Sunday>.allocateposition` (`LoadAllocatedPositions`, `SavePosition`; the CME server calls them).
- One 16 MB ring per product group and exchange channel instead of 2 MB per instrument; `ProductGroupId` is a `short`,
  `MarketDataChannelId` is new in the instrument row; message efficiency has 1,024 rows.
- Logging puts `"Symbol"` and `"Strategy"` first in every line. The Fills and Audit widgets take the symbol from the line: a
  saved fill could show another symbol after a server restart. `OwnOrderAudit` forgets an order when it ends.
- `IdSet` (Tools) replaces `Bitset64` for instrument ids in the feed, the client, the simulator and `ContractEventFilter`. The
  simulator keeps one order-state table for the exchange, not one per instrument, and makes an instrument's queues at first use.
  The Mirror reads only rows in use.
- Found while testing: a position loaded at startup must not fix its number of order rows, or one held over the weekend would
  stay at 8. It has none until its strategy first asks.
- Tested: a day's ZC backtest, outright, spread and both, byte-identical client events before and after (144,890, 1,492 and
  144,701); a live-mode harness (two strategies, a server and a strategy workspace, a restart with the week's file, a new week without
  it), a remote desk over the Mirror, and every order, position, risk and audit widget drawn headless on both workspaces, all checks
  passed. Not run: a real Workspace window, the phone (it builds), the CME box, Linux AOT (a native Windows build round-trips the records).
- Hot path (one thread, real client and server, desktop, before → after): a client's create 182 → 156 ns, amend 158 → 142; the client
  reading an ack 98 → 111 and 77 → 89; a whole outright order 1,478 → 1,497, a whole spread order 2,025 → 2,062, within the runs' spread; 0 B.
- **Breaks strategies:** `Algo.Target`/`TryTarget` throw past the position's order rows, so a strategy that works more than 8 orders in a
  position must call `GetPosition(instrument, n)`. `Client.HasFreeOrderSlot` is `Position.HasFreeOrderSlot`; `OrderId.InstrumentId` is
  `Context.GetInstrumentId(orderId)`; a hand-made id for a slot is `Position.GetOrderId(slot)`; `Context.PositionIds` is
  `PositionInstrumentIds`. Those that work more than 8 today: Equity's MNQ (10 levels a side), Nikkei (12) and Second, Metals, Ladder,
  Mock, SpreadLadder and Forex; MNQ's, Metals' and Ladder's `PositionExtensions.cs` also build slot ids by hand. None is changed yet.
- **Lockstep** (P96, P97, P98, L22): the CME server, every strategy, Logging, every GUI and the Mirror together, on a weekend with nothing
  resting. Audit and fill lines from before are not named in the widgets.
- Docs: Spec.md "Strategy 0", "Positions, orders and their ids" (new) and the sections it changes.

## 2026-12-22 — Desks and phones take the build of the end they connect to, from GitHub releases; every box deploy is a release

- Why: the user, to stop copying `HFT.apk` and the desk exes by hand. A desk or phone that is the same build as the end it
  connects to (the box for a desk and the relay, the relay for a phone), or newer, runs as it is, so test builds still
  connect. One that is older takes exactly that end's build. The phone's config stays inside the APK ("phone users should
  never have to put in a config"); a desk's configs stay hand-copied, and its release carries only `Mirror.exe` and
  `Workspace.exe`. The CME box's own Mirror stays manual. A first version the same day took the newest release at start, read
  `BuildNumber.txt` through `Update.ps1`, and had the phone import its config through an Import button; all dropped.
- Build number: `HftBuildNumber` (default 0, `Directory.Build.props`), Unix minutes, as assembly metadata in `Tools`
  (`AppBuild.Number`) and the phone's version code. `AppBuild` (new, Tools): `Number`, `ReleasesUrl`,
  `GetRequiredNumber(otherBuildNumber)`, `DownloadReleaseFileAsync`.
- Wire: `MirrorServerHeader.BuildNumber` (long, appended after `LayoutHash`; the header grows from 313 to 321 bytes), sent
  by `LocalMirror.Publish`. Both Remote read sites use the new `MirrorServerHeader.FromPacket`, which reads an old Local
  end's shorter header as build 0, so there is no lockstep. C# only: the Mirror has no C++ port.
- `MirrorRunner`: `ReadMirrorServerHeader(connector, timeout, out header)` split out of `ReadServerHeader`; `RunRemote` gains
  `onOlderBuild` and logs an older build before the layout check; one mismatch advice string, `s_layoutMismatchAdvice`, for
  its message and `RemoteMirror`'s. `MirrorUpdater` (new): `Mirror.exe --update` reads the other end's number (10 s limit)
  and, when older, downloads that build's `Workspace.exe` then `Mirror.exe` and swaps them in by renaming the running ones
  to `.old`. `Program`: the `--update` argument; the console's first line shows the build.
- `Start.bat`: runs `Mirror.exe --update` before starting the Mirror, unless this folder's Mirror runs.
- Phone: `PhoneUpdater.StartUpdate(build)` (new) downloads that build's `HFT.apk` to the cache and opens Android's install
  prompt (`REQUEST_INSTALL_PACKAGES`; a `FileProvider` over the cache folder, `Resources/xml/update_paths.xml`);
  `PhoneView` passes it to `RunRemote`. `Phone.csproj`: version code from the build number.
- `Publish/RiskDesk/Publish.ps1`: `-BuildNumber` (default: its own Unix minutes) stamped on both exes and the APK;
  `-Release` runs `gh release create build-<number>` with the APK and the two exes, tagged at GitHub's `main`, the notes
  naming the local commit. `Publish/CME/PublishAndDeploy.ps1`: the same number for the box's build; once the box has it,
  runs `Publish.ps1 -BuildNumber <number> -Release` (step 4/4). A failed release leaves the deploy and prints the command to
  publish it again. A strategy solution has no `Publish\RiskDesk`, so its deploy releases nothing.
- Tested: a scratch harness (a fake Local end, a local HTTP server as GitHub) for older, newer, equal, an old box's short
  header, build 0, a missing release (404) and no answer (10 s); the NativeAOT `Mirror.exe` shows the stamped number; the
  trimmed Android Release keeps it in `Tools.dll` and has version code 29934567, the permission and the config. Desktop and
  phone build with 0 errors and no new warnings. Not run on a phone, a desk or the box; no release published yet (the
  GitHub CLI is not installed).
- Breaks: nothing at once. Rollout: the first build with this needs the new zip on each desk and the new APK on each phone
  by hand once (the old ones have no updater); after that they follow. The box needs this build's Local Mirror before it
  sends a number.
- Docs: Spec.md "Self-update" (new), "The phone" (Config built in, Build) and "Risk desk package" (Start.bat).

## 2026-12-21 — AlgoState in two cache lines: the order slots in the first, the behaviours and their timestamp in the second

- Why: the user, on 18 reasons in 64-bit sets: not 192 bytes for behaviours that may never happen; "use Bitset32"; put the
  position's `IsOrderActive` in the row, so the widget can see orders the server never answered; then "cut the array down
  to 14 and put timestamp at the start of the cacheline, because Timestamp and behaviours are read together".
  (A one-line version, 20 reasons × `Bitset16` of behaviours with private counts, was built the same day and dropped for
  this simpler one before any commit; see Spec.md "Algo behaviours".)
- `Execution/Order.cs`: `AlgoState` is 128 bytes: `IsOrderActive` @8 (`Bitset64`); `Timestamp` @64; `ReasonsByBehaviour`
  @72 (`Array14<Bitset32>`); `AlgoBehaviour` at most 14, `AlgoBehaviourReason` at most 32. `BehavioursString` prints as before.
- `Provider/Position.cs` owns the row: `_isOrderActive` is now the row's `IsOrderActive`, stored in place at Create and Done;
  `SetBehaviour`/`IsBehaviourActive` moved here from `Strategy/Algo.cs` (one-line calls now). The row is fetched only for a
  `ClientContext`'s positions.
- `Tools/Array.cs`: `Array14<T>` and its converter; `Bitset32` registered (was `Bitset64`). `Tools/Json.cs`: the four Bitset
  widths in `SystemJsonContext` (a set inside an inline array has no generated metadata otherwise; AlgoState's JSON threw
  without it). `Tools/Bitset.cs`: a narrow width's indexer tests through `uint` (64-bit path unchanged).
- Checked in scratch: 2,000 random SetBehaviour sequences give the same active behaviours and the same `BehavioursString`
  as the old row; JSON round-trips; the Bitset differential test still finds 0 differences. Debug and Release build with
  0 errors.
- Hot path (BenchmarkDotNet, real SharedArray row, 8 rules a pass, old -> new): no change 4.96 -> 4.42 ns, one flip 8.57 -> 9.57 ns,
  IsBehaviourActive x 8 3.03 -> 3.89 ns; a Create and its Done 0.98 ns for the two in-place stores; 0 B. The flip and
  IsActive gaps are the benchmark loop's alignment, not the row: the disassembly is the same loop (the new row tests a bit
  with shrx+and instead of bt+setb+movzx and copies 128 bytes instead of 192), only the old one got an alignment nop, and
  with DOTNET_JitAlignLoops=0 the new row is equal or faster in all three (8.1 -> 7.9, 12.2 -> 11.6, 5.6 -> 5.2 ns).
- Layout change, lockstep (P95, L21): every process mapping `<server>/AlgoStates`, the C++ server included, deploys
  together, with the old region removed. Audit lines written before show the old `ReasonsByBehaviour` shape (16 entries).

## 2026-12-21 — One build for every strategy: HFT\Strategy.targets, shipped through Staging

- Why: every strategy codebase carried a 50-line copy of the same `HFT.targets`; the user asked for one file in Staging that
  each strategy imports.
- `HFT\Strategy.targets` (new) is the common copy, with `StagingBin` = its own folder and `Bitset.props` imported.
  `Build.csproj` copies it into `Build\bin`; `Staging\HFT.targets` (outside git, backup `HFT.targets.backup-2026-12-21`)
  copies it and `Bitset.props` into Staging's bin. Staging rebuilt Debug and Release: it now ships the generic `Tools.dll`,
  and the working tree's uncommitted `Strategy/Strategy.cs` (Ladder's optional `FutureSelector` on `GetFuture`/`GetFutureChain`).
- The 13 PRODUCTION folders' `HFT.targets` are now a 3-line import (backups beside each); PRODUCTION_Second's thread-pool
  timeout line dropped (unneeded since the GC monitor moved to the Clock thread); its Spec.md updated.
- Built Debug and Release: 10 folders clean (Dairy, Equity, Forex, Grains, Ladder, Livestock, Metals, Mock, SpreadLadder,
  Second). PRODUCTION, PRODUCTION - Claude and PRODUCTION_Template fail only on library API they were never ported to
  (`Target`, gone 2026-12-07; `CoreGroupScenario`, now `CMECoreGroupScenario`; the `ClientName` override): their code is
  unchanged since before 2026-12-13, and no error concerns the build file or `Bitset64`. Bitcoin (old copy kept) fails only
  on the same `ClientName` override; its `Bitset64` users are not in its solution.

## 2026-12-21 — Bitset<T>: one generic struct; Bitset64/32/16/8 are global aliases

- Why: the user asked to move the codebase to a generic `Bitset<T>` and define the four widths, so a narrower set (first
  candidate `AlgoState.ReasonsByBehaviour` as `Array16<Bitset32>`) needs no copy of the file.
- `Tools/Bitset.cs` rewritten as `Bitset<T> where T : unmanaged, IBinaryInteger<T>, IUnsignedNumber<T>`; atomics and
  `pdep` branch on `typeof(T)`. `HFT.targets` declares `global using Bitset64 = Tools.Bitset<ulong>` and the 32/16/8
  forms for every project but Generator. `Tools/Json.cs`: `BitsetJsonConverter<T>` registered for all four widths.
- No call site changed (they keep the name `Bitset64`); layout unchanged (8 bytes); Debug and Release build clean.
  Differential test old vs new: 0 differences in 3,000,000 random cases. Benchmark in Spec.md "Bitset".
- Breaks: the strategy codebases' own `HFT.targets` need the same four `<Using>` lines before they build against a new Staging.
- Same day, follow-up: the four lines moved into `Tools/Bitset.props`, which `HFT.targets` imports and `Tools.csproj` copies
  beside `Tools.dll`, so the aliases travel with the snapshot. Each strategy's `HFT.targets` needs one line,
  `<Import Project="$(StagingBin)\Bitset.props" />`, and Staging's `HFT.targets` must copy `Bitset.props` from `Build\bin`
  (it copies only `*.dll` and `Logging.*` today).

## 2026-12-21 — Logging: warnings that its symbol tables must never outlive a trading-server run

- Why: the user asked whether a Logging process left running for weeks still names instruments correctly after production
  restarts twice. It does, only because every audit tap and its id-to-symbol table is torn down when the trading server's
  link goes; checked on the box (Logging up since 12-16, production stopped 12-18 and started 12-20, no `UnknownSymbol` after).
  The user: write a strong warning, as any change that remembers the tables across a restart breaks everything.
- `Logging/LoggingServer.cs` — comments only: on `AuditWriter._symbols`, at its `TryAdd`, at the `ServerSocket` construction
  (never set `Persistance`) and at `OnChildSubscribed`'s reuse of an existing tap.
- `Spec.md` — new "Logging forgets symbols at every server restart": why it is right today, the box check, and the four
  changes that must not be made without making the tables follow the restart.
- No behaviour change. C++: nothing to port (Logging is C# only).

## 2026-12-17 — Ladder: an unknown queue position (-1) shows "?" and sorts last, not "1"

- Why: the user saw queue position "equal the display quantity" below CME's 10th level. ILink3 traced it: the CME server
  sends `QuantityAhead = -1` (unknown) there, and the ladder took `Math.Abs`, so a 1-lot order showed "1 ahead". The C++ side
  fixed the order-built channels locally (full depth from the orders); -1 stays the honest answer on 340/342/360 and before an
  order-built book switches on.
- `Widget/LadderWidget.axaml.cs` — `OrderQuantity.AheadText` shows "?" for a negative `Ahead`; `CompareByAhead` compares as
  `uint`, so -1 sorts last as `Algo.GetPackedActiveKey` does; the `Math.Abs` (initial commit, no reason) is gone.
- Orders widget unchanged: its StateQuantityAhead column shows the raw -1, which is accurate and sorts numerically.
- `Spec.md` — the queue-position bullet documents `QuantityAhead = -1`.
- C++: nothing to port (display only, no wire or layout change).

## 2026-12-17 — Send Order: a ladder click sets Ticks From; the reference and the algo's order prices are marked; centre lock removed

- Why: the user: "when the user clicks on a price it sets Ticks From equal to the price - reference … I want the reference
  price … highlighted on the ladder", then on the renders: "if the mid is a valid price you should draw a border around it and
  if its not a valid price do a line between the prices … in the centre", and "highlight all the prices that would have an
  order, but instead of prices in the centre do the bid or ask qty"; of the ➖ toggle: "completely remove this button".
- `Execution/Order.cs`: `PositionOrderTarget.TryGetReferenceTicks(sign, in book, out referenceTicks)` is the pegged ladder's
  old Step 2, moved unchanged (AggressiveInlining), and `GetRemainingQuantity(position, maxPosition)` the clipped target less
  the position, used by `NewPeggedTargets` and `IsReached`. Hot path, no allocation. Measured (BenchmarkDotNet, scratch copy
  of the old body against `NewTargets`, 4 levels), 0 B both: the one tight run Best 42.14 → 41.78 ns, Mid 52.16 → 52.95 ns;
  three more under other load on the machine (standard deviation up to 12 ns) had After at or below Before in 5 of 6. No
  measurable change.
- `Widget/SendOrderWidget.axaml.cs`: on the Position tab a ladder click sets `TicksFrom = max(0, sign × (reference − price))`;
  each refresh pass runs the algo's `NewTargets` on the typed target stamped now (so no creep) and builds `LadderMarks`: the
  reference (a Mid at bid + ask half ticks, the true mid) and the run of order prices. `s_maxAlgoOrderCount = 64` mirrors
  `Algo.s_maxOrders`, private to Strategy, which Widget does not reference.
- `Widget/FastLadderControl.cs`: `LadderMarks` record struct; `UpdateRows(rows, ladderMarks = default)`; a 3 px border inside
  the reference's price cell, or a 3 px line across the price column between two prices, in the side's colour
  (`Palette.LadderBidReferencePen` / `LadderAskReferencePen`); order prices fill the bid or ask cell 40% lighter
  (`LadderBidOrderLightBlue` / `LadderAskOrderLightPurple`; the user: "a lighter shade of the current bid ask qty colours").
  Tried and replaced the same afternoon on the user's look: a black full-width Mid line (it hid the middle price), a black
  border and amber shade on the nearest order only, then orange order cells.
- Removed the ➖ centre lock (`IsAutoCenter`, its ToggleButton and four styles); unlocked was the default, so the wheel scrolls
  and a middle click centres as before.
- Every DataGrid header: no 32 px sort-arrow slot when unsorted (`DataGridSortIconMinWidth` 0 in `DataGridStyles.axaml`) and
  a 12 px right padding, equal to the theme's left (the user: "theres like this dead space on the right hand end of each
  column, remove that dead space", then "make the dead space equal on the left and the right … FOR ALL DATAGRIDS"). All 12
  grid widgets include that file and none overrides the header; auto columns shrink to their names; rendered on both Risk
  Limits tabs.
- Positions title bar: ▼ lost its `FontSize="20"`, so all three are 16 (the user: "the reduce down arrow is bigger"). Their ink
  measured at size 100 in the desk's font: ▶ 71 × 80, ▼ 78 × 69 (the same triangle turned), ■ 70 × 70.
- `Publish/RiskDesk/Publish.ps1`: every `dotnet publish` runs `-m:1 -nodeReuse:false` (the phone step had neither). Why: kept
  build nodes held Widget's and Provider's `obj\Release` dll and pdb open after a publish ended (Avalonia's XAML compiler
  runs in them), so the next build failed: our publishes with MSB4018 "Widget.dll … being used by another process", and the
  user's Visual Studio build of HFT.slnx with "Cannot open … Provider.pdb / Widget.pdb for writing … user-mapped section
  open". `dotnet build-server shutdown` cleared the nine kept nodes; all four files then opened for writing.
- Send Order's Create and Position instrument list reads "Symbol | Pos: quantity" (the user: "like when amending order when
  selecting an instrument for create or Position target | Pos: and show the position qty"). `InstrumentPositionWrapper`
  mirrors `AmendOrderWrapper`; both now derive from `ComboBoxLine`, which holds the line that notifies only on a change
  (moved out of `AmendOrderWrapper`). `SubscribedInstruments` / `SelectedCreateOrderInstrument` became `InstrumentPositions` /
  `SelectedInstrumentPosition`; each refresh pass updates the positions outside the Amend tab. Desk builds; not rendered (an
  `Instrument` comes from the catalog, which the harness has not got). The selected instrument is bold in the box (the user:
  "make the selected instrument bold", then of the open list "where its red doesnt need bold"): `ComboBox.Instrument` bold,
  its items normal; checked headless on an open list: box Bold, every line Normal.
- C++: P93 (should mirror: the two extracted `PositionOrderTarget` methods, structure only); the rest is C#-only GUI.

## 2026-12-17 — Mirror link compressed; Risk Limit Requests becomes the Risk Limits widget's Requests tab

- Why (link): the first snapshot to a phone or a remote desk took about 4.5 minutes over the WAN (about 85–190 KB/s,
  230 ms round trip). Most of it is the 51 MB instrument table, mostly empty rows, which gzip -1 shrinks 22x (52,428,800
  to 2,375,824 bytes, 0.14 s, measured on the box). The user: "hell yeah".
- `Mirror/TcpLink.cs`: each direction goes through a zlib stream (`CompressionLevel.Fastest`): the writer's
  `BufferedStream` sits on a `ZLibStream`, so every flush is a zlib sync flush and a packet still goes out at once; the
  reader reads through a `ZLibStream` in decompress mode. Scratch harness (old TcpLink from HEAD beside the new one, loopback
  through a byte-counting proxy, two runs): a 16-byte ping-pong 70.1 vs 70.5 µs and 72.8 vs 76.5 µs median (same within
  noise); 200,000 256-byte rows arrived byte for byte, 52,000,000 bytes on the wire before, 4.1 MB after (12.7x on the
  synthetic rows). An old and a new Mirror cannot talk: the box Mirror, every desk's Remote Mirror and the phone update together.
- Why (widget): the user, "merge risk limits and risk limit requests as one widget with 2 tabs ... if there is 1 or more
  requests and we are in risk limits tab give the requests tab a !".
- `Widget/RiskLimitsWidget.*`: Limits and Requests tabs; one refresh pass reads each instrument's limit once for both
  grids; the request answer buttons moved in; the grids share one style; the saved state keeps the Limits columns under
  `Columns` (so an older layout keeps them) and adds `RequestColumns`. `RiskLimitRequestsWidget.*` deleted, and its entry
  in `Widgets.s_widgetKinds` and `NewWidget`; a saved layout naming it opens without it. The Requests tab shows only the
  limits asked for, under the Limits tab's column names (the user: "its too confusing having the active and request, just
  leave the request"); `WidgetRiskLimitRequest` no longer holds the current limit. Answers are a white ✓ on a green button
  and ✗ on red (`Button.Green` / `Button.Red`). Tried on the way: ✅ ❌ on grey ("its currently boring grey"), then ✅ ❌ on
  clear buttons, reverted the same day ("rever back to how you had it with a tick and cross and the whole button coloured red
  and green"). A row's two buttons split the Answer cell between them, so it has no dead space.
- Import Requests (the user: "i can select .risklimit files or i can select a whole folder and it matches the instrument
  by symbol ... if a symbol doesnt match its just ignored"): right-click on Limits, Files… or Folder…; a request per file
  whose name is a row's symbol, with its last line's limits and the row's InstrumentId. `ControlRiskLimit.FromRiskLimit`
  (Provider/Allocate.cs) replaces the edit dialog's hand-built copy; `SendRiskLimit` is the edit's old step 2, shared by both.
  The pickers open in the principal's directory (a strategy workspace's strategy folder; the user asked for it).
- `Widget/ButtonStyles.axaml` (new): the coloured buttons the widgets share, white bold on green, orange or red, plus a
  TitleBar size. Positions' title bar is a white ▶ on green, ▼ on orange, ■ on red, Unicode as text (U+FE0E);
  Orders' Cancel All a red ✗ (were blue emoji squares, the user: "look a bit retarded still"). Drawn 15-pixel shapes were
  tried and declined: "the unicode characters looks better". A title bar's panel includes the file itself: the frame draws
  it, outside the widget's own styles.
- Positions: Stop, Reduce Only and Resume for several rows at once (the user: "select with ctrl or shify multiple positions
  and then play reduce or stop them"). Right-click a row that is one of several selected: "N positions", then Stop / Reduce
  Only / Resume N Algos. Every algo-status menu item (one row, the selection, All) shows the title bar's symbol in its
  colour, from `AlgoStatusIcons` (the user: "use the same icons"), whose strings the title bar also reads. One
  `PerformChangeAlgoStatus(list, status)` serves All and the selection; `WidgetMenus.NewMenuItem` takes an icon object.
- Menu icons in colour (the user: "I dont want any non-colour unicodes anywhere"): a string icon is drawn in
  `WidgetMenus.s_emojiFontFamily` ("Segoe UI Emoji, Noto Color Emoji"), since the desk's Inter has no emoji and its fallback
  drew them black; ✏ and ✉ take U+FE0F, ⇄ (no emoji form) became ↔️, Import Requests' 📥 uses the same helper, and the
  Workspace Mode menu's ✔ prefix became a ✅ icon. Kept as text: the Orders title bar's white ✗ on red, the frame's ✕
  and the transfer dialog's → arrows.

## 2026-12-17 — Send Order fits a phone; one widget-name list; drop-downs no longer resize a widget; Markouts "All"

- Why: the user's phone screenshot of Send Order (cramped Position steppers, truncated buttons), "Remove widget from the end
  of each Widget name", "sendorder Widget doesn't show up", and on the desk a Duration drop-down that showed ↕ and could not
  be clicked; "for instrument id like to be also able to select All".
- `Widget/SendOrderWidget.axaml`: tab headers padded 6 so the three fit beside the lock button; Amend's Cancel sat at
  column 1 spanning the gap column, now column 2; the shared button setters are one `Button.Action` style. The Position tab
  was made one setting per row for the phone, then put back the same day to its 2 x 2 grid, Reference beside the status,
  and three buttons in a row (the user: "we discussed this before and we made it a grid of 4"). Each setting is now a
  label + input cell, its rows share the free height evenly ("evenly fill the empty space"), and a `ContainerQuery` on the
  form puts each label above its input below 340 pixels so the same grid fits a phone ("make sure the phone still displays
  it like this too but nicely"); the button words may wrap there.
- `Widget/Widgets.cs`: `WidgetKind(Name, TypeKey, IsOnPhone)` and `Widgets.s_widgetKinds`, the desk menu's 16 entries in order.
  `Workspace.axaml` loses its 16 MenuItems and the Workspace builds the menu from the list; the phone's picker shows the
  same names (it showed the type keys, "OrdersWidget"), adds Send Order, and still opens on Orders.
- `Widget/WidgetContainer.axaml.cs`: a ComboBox's drop-down is a popup whose pointer events bubble to the frame of the widget
  that owns it. Measured against the frame, a drop-down opened above it sat at negative Y, read as the top resize edge: ↕, and
  the press started a resize instead of picking the item. `IsFromFrame` ignores events whose source is not in the frame's own
  visual tree, for the hover cursor and the press (which could also have started a drag through the title-bar test). Every
  widget's drop-downs had it.
- `Widget/MarkoutsWidget.axaml.cs`: the Instrument box offers "All" first (and a new widget starts on it); `AddToGroups` keeps
  every instrument under it. USD is exact for any mix; Ticks mixes tick sizes across products (Spec.md "The GUI" under markouts).

## 2026-12-16 — Sessions file their whole week; CalendarDownloader stops cleanly on Ctrl+C or SIGTERM

- Why (sessions): the user, "make the session download save the whole week not just what's in the future". The box's own
  Z, filled first on Wednesday, had no Monday or Tuesday, because a download never filed an event that had happened.
- `Calendar/Session.cs`: `TradingSessionList.Download` sets `ObservedStart` to `NewWeekStart`, 00:00 UTC on the Sunday
  before the file's first Monday trade date, so every listed group and segment event from then on is filed although it has
  happened. Not from Monday's first session: some groups open Monday's trade date on Friday or Saturday while last week's
  groups, which the file does not list, still trade, so a segment's state there is partial (the 11-29 problem); the first
  try filed 114 such Friday and Saturday files. `Calendar/CalendarSource.cs`: the `ObservedStart` comment names sessions.
- Verified (scratch harness, the real sources): an empty folder now gets 20,861 Production and 21,926 New Release versions
  (10,410 and 10,796 before), from Sunday 12-13 17:00, none on Friday or Saturday; a restart files 0. On a copy of the
  Threadripper's Z: it adds 62 Production versions, all segment events of 12-13 to 12-16 the history lacks, and 11,130
  New Release (its folder only had this morning's future events); every group event already matched.
- Found, not changed: the Threadripper's segment history for this week (published 12-13 09:30) was built before the test
  group filter, so it carries test groups' blips (segment 44's daily Closed 22:00 / Open 22:01 from `$EUBD INTERNAL TEST
  EUROPEAN CASH BOND`, 36's Sunday 13:00 open). Past events are never cancelled, so these stay beside the real ones added.
- Why (stop): the user, "On Ctrl-C or SIGTERM, it should finish or stop whatever it's doing cleanly, and then exit". The
  process never touched `Application`, so a signal killed it outright, an append included.
- `CalendarDownloader/Program.cs`: an exit action "Stop CalendarDownloader" sets a stop event and waits for the loop; the
  loop starts no source once it is set (`DownloadChangeCount`), waits on it instead of sleeping an hour, then disposes
  Telegram and lets the exit action return. Telegram is disposed there, no longer by `using`.
- Verified in WSL on private tmpfs (Spec.md "CalendarDownloader", Stop). Spec.md "Versions" and "CalendarDownloader" updated.
- `Publish/RiskDesk/Templates/NewRelease/MirrorConfig.json`: dials the box's Tailscale address 100.119.146.54:47793 (was
  the TNS 10.172.13.228, which the Threadripper cannot reach), as the THREADRIPPER template does; packages rebuilt.

## 2026-12-16 — CalendarDownloader passes once an hour

- Why: the user, "once a minute is excessive". Every source, failure retries included, now waits for the next hourly
  pass; the weather buckets went from every 5 minutes to hourly.
- Cost, accepted by the user when asked: a weather run's landing is filed up to an hour after it lands, so strategies hear
  of it that late, live and in backtests alike (the landing time itself is the bucket's, exact; looked for for a day).
- `CalendarDownloader/Program.cs`: `Thread.Sleep` an hour; weather interval 1 hour; another machine's heartbeat counts as
  alive for 2 hours (was 10 minutes), since it is now written hourly. `CalendarDownloaderHeartbeat` comment.
- Spec.md "CalendarDownloader" updated. Built; not run (the pass is the same code, only its period changed).

## 2026-12-16 — Session events one folder per CME environment; `CalendarPublisher Production|NewRelease` (C53, P92)

- Why: the user, reversing the one-folder decision of the morning. New Release's TradingSessionList.dat (`SBEFix/NRCert`)
  differs from Production's: this week's two give 276 and 262 segment events, differing on segments 42, 44, 46 and 74
  (46: Production 06:45-17:15 UTC, New Release 00:00-22:30). A New Release server reading Production's hours would take
  segment 46's gateway down at 17:15 while New Release trades on.
- `Calendar/Session.cs`: `CmeEnvironment` (`Production` 0, `NewRelease` 1); `TradingSessionList.GetDirectoryPath(env)`
  = `Z:\SessionEvent\CME\<env>`, `GetUrl(env)`, `Download(env, now)` (replace `DirectoryPath`, `Url`, `Download(now)`).
- `CalendarDownloader/Program.cs`: one session source per environment, both hourly.
- `Calendar/CalendarPublisher.cs`, `Calendar/Program.cs`: the publisher takes the environment (`CalendarPublisher
  Production|NewRelease`), attaches to `CME_<env>` and reads its folder; a backtest's (ServerSimulator) reads Production's.
- `Calendar/CalendarSource.cs`: a failed download's alert names the folder, so the two session sources are told apart.
- `Provider/Context.cs`: `ThrowIfCalendarNotRunning` names the environment's publisher (P92).
- Z: `Z:\SessionEvent\CME` backed up to `Z:\SessionEvent\CME.backup-2026-12-16`; its MarketSegment and ProductGroup
  copied into `...\CME\Production`, then removed once ILink3 confirmed the CME reader (CME 68ade25) reads
  `<root>/CME/<Production|NewRelease>`; `...\CME\NewRelease` filed from this week's NRCert file (no older one exists).
- Verified in a scratch harness running the real `CalendarSource` and `TradingSessionList` against a scratch root: both
  environments filed (Production 10,410 versions, New Release 10,796), a restart filed 0, segment 46 closes 17:15 in one
  and 22:30 in the other; `CalendarPublisher` with a wrong argument (`Bogus`, `1`, none) prints the usage. Not run: a
  live publisher attached to a NewRelease server.
- Open: the box's `/mnt/Z` is an empty local folder, not this share, so no calendar file reaches the CME servers yet.

## 2026-12-16 — Json's resolver walks its contexts without a lock: the Logging hang (A30, C52)

- Why: Logging hung once on the box after CmeServer's `.audit` connect request; Ctrl+C and SIGTERM ran the exit chain
  and stopped in `Dispose LoggingServer`, waiting for ever on the Logger thread (ILink3's output). A lock-order deadlock:
  the Logger thread held `Json`'s resolver lock while a generated context's `typeof` chain touched a Data type, so it
  waited for Data's module initializer; the listen thread, first to touch Data, ran that initializer, whose
  `Json.RegisterContext` waited for the resolver lock (see Spec.md "Json resolver").
- `Json.MutableResolver`: the contexts are an append-only array swapped by `Register` under its own lock; `FindTypeInfo`
  walks it with no lock and rereads it after its last element, so a context registered mid-walk is still visited.
- `LowLatency`: Windows `SetThreadAffinityMask` declared with `SetLastError = true`, so a refused pin prints its real
  error instead of 0 (found by the test below; Linux already did).
- Tested (scratch): the race made certain deadlocks the old `Json.cs` 3/3 on Windows and 3/3 on Linux and passes 5/5
  and 3/3 now; the real Logging took 100 racing `.server` + `.audit` rounds without a hang. Also run for the first time
  today: MicroPrice gives 6000.125 on a book whose int products overflowed (-4737.29 before P88); the MarketByPrice
  constructor builds a Delta and still refuses a Trade; `CopyToSnapshot` shortens a 1,064-byte buffer to its 64-byte
  snapshot; `Sanitize` keeps `CME Production/1` as `CME_Production_1` and refuses `Café` with the documented message;
  pins outside the process mask return false and an allowed one true; on Linux, SIGTERM and SIGHUP run the exit
  actions and exit 143 and 129 (real `Application.cs`).

## 2026-12-16 — HFT_cpp's C# list from the audit triage (A20)

- `Application`: the exit-action queue is private (`s_actions`); nothing outside used it.
- `AtomicEnum.cs`: four em dashes that had been saved as mojibake are em dashes again.
- `Logger` is sealed; its queue (`_logQueue`) and `WriteLoop` are private.
- `Telegram`: with no Logger (or after Dispose clears it) a delivery failure goes to the console, as the comment always
  said; before, it was dropped.
- `RiskLayer.ValidateInstrument`: an unused `ServerHeader` read is gone (hot path; one load fewer, not measured).
- Declined: skipping the SIGTERM registration when SIGTERM was inherited ignored. .NET installs its own SIGTERM handler
  before Main (measured: under `trap "" TERM HUP`, sigaction already reports SIGTERM not ignored while SIGHUP still is),
  so C# cannot see it; C++ registers SIGTERM unconditionally to match. No launcher we use ignores SIGTERM.
- Verified on the box (ILink3, NewReleaseCheck on 3797903): only the loop thread is on the strategy core at FIFO 99, even
  threads made later come up on 0-3; Ctrl+C runs the chain and exits 130; a stopped server ends the strategy 0.64 s later
  with its alert.

## 2026-12-16 — A realtime strategy's loop gets its own thread; the main thread stays on housekeeping cores (P91)

- Why: ILink3's NewReleaseCheck on the box ignored Ctrl+C and outlived its server. .NET gives each new thread the main
  thread's affinity (measured in WSL), and `Scenario.Start` had pinned main to the strategy core at FIFO 99. A thread
  made 8 s in came up on that core, never ran (utime 0), and its creator, the Clock thread, waited for it for ever, so
  every timer stopped.
- `Scenario.Start` pins main to `HouseKeepingCores` first; `RunLoop` runs the socket loop on its own thread pinned to
  the strategy core; main joins it, then disposes the AlertManager and runs the exit chain as before.
- `LowLatency`: the pins, `ApplyAffinityMask` and `SetThreadPriorityCritical` return false when the OS refuses (printed as
  before, no exception thrown and caught); `RunLoop` alerts once on false. Agreed with HFT_cpp (A2).
- Not yet run live: ILink3 reruns NewReleaseCheck on the box. Spec.md "The strategy loop's thread"; handoff P91.

## 2026-12-16 — Names are ASCII; SIGTERM runs the exit chain (P90)

- `Tools.Sanitize` throws on a non-ASCII character. It keys shared regions and their locks, and C++ replaced per UTF-8
  byte where C# replaced per char, so `Café` mapped `Caf_` here and `Caf__` there (audit TLS-1). No server or strategy
  folder on S: has a non-ASCII name.
- `Application` registers SIGTERM on Linux (exit actions, then exit 143). Measured on .NET 10.0.1 in WSL: unregistered,
  SIGTERM exits 143 and ProcessExit never fires, so `kill` and systemd stop skipped every exit action; the comment that
  said ProcessExit handles SIGTERM was wrong. Ctrl+C (Cancel = false) exits 130 after the chain.

## 2026-12-16 — A refused allocation replies, so the client throws instead of waiting forever (P89)

- Why: `GetInstrument`/`GetPosition` block on the server's admin reply; a server that threw while allocating alerted but
  never replied, and the strategy hung at startup (ILink3 hit it against the C++ server).
- `Server.ReadAdmin` catches a failed allocation, replies with the request but `InstrumentId` -1 (`NewRefused()` on
  `AllocateInstrument` and `AllocatePosition`) and rethrows. The success reply of `OnAllocateInstrument` is now its last
  step, after the `AllocateInstrument` event, so one request never gets two replies. The client throws "refused by
  server" on -1. Layout unchanged; cold path.
- Scratch sim (`refusecopy`, server forced to throw): instrument and position refusals each stop the strategy with the
  message; unforced, five instruments allocate and the run exits 0. Spec.md "Refused allocation"; handoff P89.
- Also: `Server.OnFill`'s comment states the fill span as it is (fills[0] the order's own instrument, then the legs);
  Spec.md "Fill span" is the adapter contract (audit S11, agreed by ILink3 and HFT_cpp; the simulator already matches).

## 2026-12-16 — Tools: C# adopts what C++ added for CME (alignment items 3, 4, 5, 7)

- `Latency.Record(callId, Duration)` hands OnFlush one record for a duration measured elsewhere; `Latency.GetTimestamp`
  is public (Stopwatch ticks). No allocation: the record is a local, flushed as a one-element span.
- `Latency.FlushAndClear` passes at most `MaxRecords`: more than 1,024 probes under one root threw before (the span ran
  past the array); C++ clamps too.
- `LowLatency.GetCoresSharingLastLevelCache(core)`: the cores sharing the deepest cache, from /sys; empty without it.
  Startup only.
- `Telegram.Dispose` clears `Logger` after the join, so a thread still running reports to the console, not a disposed
  logger.
- Scratch check (`latencycheck`): Record of 5,000 ns flushes one record of 5,000 ns; 1,101 probes flush 1,024 records;
  the cache list is empty on Windows. Agreed with HFT_cpp and ILink3; C++ already matches.

## 2026-12-16 — Three Data fixes from the C++ reconciliation

- `MarketByPrice64.CopyToSnapshot` takes `ref Span<byte> dst`, so shortening it to the snapshot reaches the caller (the
  line was dead, its comment false); C++ already did this and CME relies on it. Callers: Server, InstrumentFeed,
  ServerSimulator (twice), TickHistory, MarketByPrice64Test; TickHistory and the simulator now use the shortened span
  instead of re-slicing. Hot path (Server, InstrumentFeed): one more `ref`, no allocation, no measurable change expected;
  not benchmarked.
- `MarketByPrice` constructor: it tested `MarketByPricePartialUpdate` twice and refused `MarketByPriceDelta`.
- `Quote.MicroPrice` multiplies in 64-bit: 24,000 ticks x 100,000 contracts overflowed int and gave a negative price.
- Scratch check (`datafix`): MicroPrice 5999.875 on that book; a Delta builds; an empty book's snapshot shortens the
  buffer from 1,064 to 40 bytes. Every project builds. Found by HFT_cpp's audit (batch 4, items 1-3); handoff P88.

## 2026-12-16 — InProcessSocket: a full ring makes the writer wait

- Why: the user chose waiting over overwriting the oldest unread cancel, so no cancel depends on the close-out's retry.
- `Socket/InProcessSocket.cs`: the reader bumps `ReadCount` per value read; `Write` sleeps 1 ms while
  `WrittenCount - ReadCount == capacity`; `TryRead` reads the next entry whenever the counts differ. The ring is sized
  `capacity + 2` entries: the ring's last entry holds only the wrap marker, and each write clears the next entry's header.
  `Provider/Server.cs`: comments only (the listen thread is the only writer; no "hub").
- Found while testing: sized at `capacity`, a full ring hung (the writer cleared the oldest unread header).
- Race test (scratch `ringrace`): 3 unpaced writers, a reader pausing 50 ms every 200,000, 6,000,000 values: 0 torn, 0 out
  of order, all read; a 16-value ring, 60,000 values: the same. Benchmark (0 B allocated): empty check 0.37 ns (old queue
  0.18 ns, same run), one write and read 13.7 ns.
- Handoff: P87 amended (wait, capacity + 2) before HFT_cpp commits its port.

## 2026-12-16 — CalendarPublisher; the server, not Connect, checks for it; instrument id 16383 reserved

- Why: ILink3's CmeServer now refuses to start without a `CalendarPublisher`, which C# did not have yet (P86, the user's
  design), and C++ reserves instrument id 16383 where C# did not.
- `Calendar/Calendar.csproj`: the program is `CalendarPublisher.exe` (was `Calendar.exe`). `Calendar/Program.cs`: it may
  start before the server: it peeks `<server>/ServerHeader` each second and attaches once it names a live process; a stale
  header keeps it waiting (it used to stop).
- `Provider/Context.cs`: `Connect` no longer checks the calendar; `ThrowIfCalendarNotRunning` is public.
  `Provider/Server.cs`: `IsCalendarRequired` (static, default true) and the check before `Connect`, realtime only.
- `Execution/OrderIdAllocator.cs`: `NoInstrumentId = 16383`, `MaxInstrumentId = 16382` (C51). Hot path: same compare.
- Verified: a scratch harness with the real CalendarPublisher.exe ran six start orders, each as designed (Spec.md
  "Production calendar processes"). Not run on Linux or against a full server.
- Handoff: P86 marked built; C50 was wrong ("C# only") and is now P87, MUST PORT: C++ uses `InProcessSocket` too.

## 2026-12-16 — Server's cancel injection queue is the sockets' seqlocked ring

- Why: the `ByteQueue` the listen thread filled with a gone client's cancels is single-threaded. Its writer advanced the
  count before copying the cancel in, so the CoreGroup thread could send a half-written cancel, and a queue that grew
  freed its memory under the reader. Found by HFT_cpp's reconciliation (B20).
- `Socket/InProcessSocket.cs` (new): `InProcessSocket<T>`, a `WriteOnlySocket` and a `ReadOnlySocket` over one zeroed,
  64-byte aligned block of private memory. `Write` (any thread, spinlock) publishes then bumps a written count;
  `TryRead` (one reader, no lock) looks at the ring only when the count moved. Lock and counts on their own cache lines.
- `Provider/Server.cs`: one `InProcessSocket<OrderTarget>` per execution CoreGroup, `OrdersCapacity` entries (512 KB at
  64 clients), disposed after the server socket. `_sendToExchangeLocks` and the `ByteQueue` fields are gone.
- Race test (scratch `ringrace`, 5,000,000 targets, every byte checked): old queue 4,173 torn; `InProcessSocket` with two
  writers and one reader 0 torn, 0 out of order, all 5,000,000 read.
- Benchmark (BenchmarkDotNet 0.15.8, .NET 10, scratch `ringbench`, 0 B allocated in all): empty check per CoreGroup loop
  (hot path) 0.32 ns queue, 2.67 ns ring alone, 0.53 ns `InProcessSocket`; one target written and read 6.4 ns queue,
  17.2 ns `InProcessSocket` (cold: only a gone client's cancels; includes the spinlock and the empty read ending the drain).
- Not unit-tested in a running server: a client close-out with working orders should be run in a sim.

## 2026-12-16 — Fixed-size strings hold their bytes in an inline array

- Why: a struct's parameterless constructor never zeroed a `fixed byte` buffer, so `new() { ... }` in a reused stack slot
  kept the last value's strings (13 of 50 structs, e.g. `InstrumentDefinition.ProductGroupRoot` "ES" for root EW1).
  Found by HFT_cpp's reconciliation (its item D).
- `Tools/String.cs`: `String4`..`String512` hold an `ArrayN<byte>`; `fixed (byte* p = &_value[0])`. `Tools/Array.cs`: new
  `Array128`, `Array256`, `Array512` (no JSON converter: only these strings use them, and they have their own).
- Sweep after: 0 of 50 structs leave a field stale. Sizes, layouts and the Mirror's layout hash unchanged.
- Benchmark (BenchmarkDotNet 0.15.8, .NET 10, scratch `stringbench`, String8; before -> after, 0 B allocated in all):
  construct from a string 5.29 -> 5.00 ns, `==` 0.59 -> 0.35 ns, `new() { Root, PointValue }` of a 3-string struct
  5.21 -> 6.26 ns (the two unset strings are now zeroed: the fix itself). None of the 13 structs is built on the hot path.

## 2026-12-16 — Sessions skip test groups listed on real segments

- Why: CME lists some test groups on real segments ($E "TEST MINI S&P FUTURES" on 64, #C and #I on 88), open through the
  daily maintenance, so segment 64 opened at 22:01 UTC instead of 22:45. Found by ILink3 testing its reader on our files.
- `Calendar/Session.cs`: a group whose product complex (tag 1227) names TEST or AUTOCERT is skipped, as segment NONE was.
- History rebuilt in scratch (`sessionhistory/out5`): 179,082 events in 64,814 files; the 66 test groups' folders gone; 91
  segment files differ, all on 2026-12-13..19 (CME's file), none built from Databento. `Z:\SessionEvent\CME` is not
  replaced yet: it still holds the test groups until it is.

## 2026-12-16 — CalendarSource: a failing source is tried again at every pass

- Why: a failed source waited its full interval (NASS: a day) before the next try, and its alert flag was never cleared, so
  a later outage never alerted. Both contradicted Spec.md "Failures".
- `Calendar/CalendarSource.cs`: due at every one-minute pass while failing; the flag is cleared once a download is filed.
  The alert texts say "tried again at each pass until it works".

## 2026-12-16 — Context.GetInstrumentHeaderByInstrumentId: one name for the id-to-header lookup

- Why: five sites wrote the two lookups (an instrument's header id, then its header row) by hand.
- `Provider/Context.cs`: `GetInstrumentHeaderByInstrumentId(instrumentId)`; used by `Context.AllocatePosition(int)`,
  `Server.OnAllocatePosition`, `Server.OnGenericTick` (hot), `CalendarPublisher.ScheduleSessionVersions` and
  `ContractEventSource.DeriveChanges`. Behaviour unchanged. Left by hand: `AlertManager.GetSymbol` and `Context.CreateInstrument`
  (their `.Read()` throws on an unwritten slot), `Context.AllocatePosition(int, int)` (its range check comes first).
- Benchmark (BenchmarkDotNet 0.15.8, .NET 10, scratch `headerbench`): before 2.688 ns, after 2.545 ns, 0 B allocated both.

## 2026-12-16 — Full weather, report and session history on Z:; live weather downloader; every type published

- Why (the user, overnight): "full history for WeatherEvent and AgricultureEvent AND SessionEvent ... go through the full
  generic tick history and create Session events for each product group", a live downloader for each filing the same
  files, and one File -> SharedArray process for every type, sessions and contracts for the allocated instruments.
- `Calendar/Weather.cs`: `WeatherEventSource` replaced by `WeatherRuns`: a timetable version 8 days ahead, then the S3
  landing of each run's first and last file (anonymous listing of the exact key, looked for up to a day late); timetable
  updated to the 2026 medians.
- `CalendarDownloader/Program.cs`: weather added (every 5 minutes); the loop calls every source each minute, each due by
  its own interval (economic 1 h, report 1 d, session 1 h, weather 5 min); a line is printed only when something was filed.
- `Calendar/CalendarSource.cs`: the failing flag is cleared only after a successful filing (a download that worked but a
  write that failed alerted twice); `CalendarDownload.ObservedStart` lets a source file a change that has already happened.
- `Calendar/CalendarPublisher.cs`: live Calendar.exe and the backtest read every type from Z:; sessions for the allocated
  instruments' product groups (`Definition.ProductGroupRoot`) and the segments their events name; contracts stay derived.
  Live reads the lines filed since, every hour; a backtest reads once at start, then only groups allocated since.
- Fifth ring `<server>/SessionEvents` (4,096 slots, `CalendarRings`), `CalendarFeed.SessionEvents` with `SessionEventFilter`
  (statuses, group root, segment), and the Calendar widget's session rows.
- `Calendar/Agriculture.cs`: NASS's 2024/2025/2027 title "Winter Wheat/Canola Seedings" maps to WinterWheatSeedings.
- Data (new folders, nothing overwritten; builders and sources in each `Source` subfolder):
  - `Z:\ReportEvent`: 656 versions in 428 files (600 releases standing, 28 cancelled), 2024 to 2027, from NASS's archived
    annual calendars plus the live one; 0 missing against an independent list of 444 releases.
  - `Z:\WeatherEvent`: 44,353 versions of 18,505 runs, 2023-12-31 to 2026-12-23, from 38,691 S3 listings replayed through
    live's polling.
  - `Z:\SessionEvent\CME`: 180,169 events of 206 groups in 65,200 files, from 4.3 M recorded TradingStatus ticks plus
    CME's file of 2026-12-13; against CME's 11-22 and 11-29 files 3,054 and 3,486 changes matched, trade dates 0 wrong,
    every other difference a limit of the four recorded states (Spec.md "Sessions", History).
- Verified: solution build; each Z: folder md5-identical to its scratch build and read back whole; the downloader on copies
  of the histories filed only real changes (1 economic, 3 weather) and nothing on the next pass; a one-day backtest
  (2026-12-02, Equity group) received economic, report, weather and session events (groups YM, RY, NQ and ME, and segment
  68; right trade dates), no exceptions.
- Open: no sessions 2026-12-07 to 12-13 09:30 (ticks end, CME's file not yet out); options-only groups only from 12-13;
  the downloader still needs its Telegram config, a machine and a launcher. Handoff C47 (C# only; the Mirror's layout
  changes, box and desks deploy together).

## 2026-12-16 — CalendarDownloader.exe: one 24/7 downloader files every calendar source on Z:

- Why (the user, "now build the downloader"): downloading is one job, apart from publishing; every server reads the files.
- New project `CalendarDownloader` (`Program.cs`): each whole hour every due source (Forex Factory hourly, NASS daily,
  TradingSessionList.dat hourly) files its changes; alerts to the console and `S:\CalendarDownloader\Telegram\Alert.telegramconfig`;
  a minute heartbeat (`Calendar/CalendarDownloaderHeartbeat.cs`) refuses a second downloader while the first is alive.
- `Calendar/CalendarPublisher.cs`: no sources; live reads only the lines filed since its last read each hour.
- `Calendar/CalendarEventFiles.cs`: `ReadVersions` takes the line counts of an earlier read; a last line without its newline is
  never read (it was read when it parsed), so a line being appended is not published early and then again.
- `Calendar/CalendarSource.cs`: a failed write to Z: alerts, resets the filed versions and leaves the source due, so the next
  pass files what was lost; it was counted as downloaded before.
- `Calendar/Session.cs`: `TradingSessionList.DirectoryPath` follows the calendar root; a file whose last change is more than
  3 days old throws (CME stopped publishing).
- Verified in scratch (Spec.md "CalendarDownloader"): first pass, restart with no repeats, second instance refused,
  incremental read with a torn line.
- Needs before it runs: the Telegram config file, a machine to run it on, and a launcher. Handoff C46 (C# only).

## 2026-12-16 — Live and backtests read the same calendar files; holidays at Forex Factory's 8 am local

- Why (the user): "live and backtest will read the same bloody files ... identical location and format", so live's
  downloads become backtest history; and "a holiday should start at like 8 am local time".
- `Calendar/CalendarEventFiles.cs`: `DirectoryPath` (default `Z:\`) and `GetDirectoryPath(type)` = `Z:\<type>Event`
  (`Z:\EconomicEvent`, `Z:\ReportEvent`), replacing `<server>/CalendarEvents/<type>`; `ReadJsonDayFiles` deleted.
- `Calendar/CalendarPublisher.cs`: live and backtest read and file the same folders; `EconomicEventDirectoryPath` and the
  `_serverContext` field deleted.
- `Calendar/Economic.cs`: the holiday special case deleted (`s_timeZonesByCurrency`, `NewHolidayUtcTime`); a holiday keeps
  Forex Factory's time, 07:00 to 09:00 in its own market on the real date.
- Data: `Z:\EconomicEvent` rewritten as one JSON line per event through live's own `Append`: 14,992 events (362 holidays)
  in 959 files, 2023-12-31 to 2026-12-18. The arrays it replaced are in `Z:\EconomicEvent.backup-2026-12-16b` (md5-checked).
- Verified: solution build; against the arrays only the 362 holidays moved (same local date) and 77 events of 16 to 18
  December were added, the other 14,553 identical; Z: is byte-identical to the scratch rebuild; `ReadVersions` and
  `ReadLatest` read 14,992 events from Z:.
- Open: run one Calendar.exe until the single downloader or a lock exists (two would file each other's changes again).
- Handoff C45 (C# only).

## 2026-12-16 — Holidays dated in their currency's zone; Z:\EconomicEvent rebuilt from the Forex Factory scrape

- Why: Forex Factory puts a holiday at about 08:00 in its own market; reading its date in New York filed Asia-Pacific
  holidays a day early (99 in three years: Coming of Age Day, Mon 2026-01-12, landed on Sunday).
- `Calendar/Economic.cs`: `s_timeZonesByCurrency` (the nine currencies' market zones) and `NewHolidayUtcTime`: the date in
  the currency's zone, filed at 00:00 New York as before. A holiday in a currency without a zone throws.
- Data (the user, "do the holiday fix and rebuild"): `Z:\EconomicEvent` rebuilt from the 155-week scrape: 14,915 events
  (362 holidays) in 944 files, 2023-12-31 to 2026-12-15; times are Forex Factory's own and `Previous` the raw value, as
  live's export gives them. The old 941 files are in `Z:\EconomicEvent.backup-2026-12-16` (md5-checked); `Source` untouched.
- Verified: build; the rebuild read back identical; every difference from the old build classified in Spec.md "Economic
  history" (nothing unexplained); the backtest reader reads 14,915 events from Z:, holidays on their real dates.

## 2026-12-16 — Calendar events are 64 or 128 bytes; Name leaves the header

- Why (the user): the header's 64-byte `Name` was mostly a copy of each type's own fields, and every type should be 64 bytes,
  or 128 when it does not fit (a ring slot is 64 + the event rounded up to 64, so 65 to 128 bytes all cost 192).
- `Calendar/CalendarEvent.cs`: `CalendarEventHeader` is 24 bytes (`Name` removed); each type's fields start @24.
- `EconomicEvent` 128 B with `Title` (String64 @44), its identity now time, title and currency. `ReportEvent`,
  `WeatherEvent`, `SessionEvent` 64 B. `ContractEvent` 64 B with `Root` @32 and `Contract` @40 for display. Every
  type is padded by `StructLayout(Size = N)`; the trailing reserved bytes are gone.
- `Calendar/CalendarRings.cs`: one `NewCalendarRing<TEvent>` opens each ring (same names) and throws unless the type is
  64 or 128 bytes. `Calendar/Weather.cs`: the run table's names are deleted.
- `Widget/CalendarWidget.axaml.cs`: the Name column comes from each type's columns: the economic title, the contract's
  root and period, else empty.
- Docs: Spec.md "Calendar" (header, the size rule, the table, widget columns), C++ handoff C44 (nothing to port).
- Verified: the solution builds.
- Breaks: every ring's layout, so the Mirror ends, workspaces and Calendar.exe deploy together. `Z:\EconomicEvent` holds the
  title in the old header place, so it is rebuilt (an old line's title would be ignored and its identity lost).

## 2026-12-15 — Session events from CME's TradingSessionList.dat; spans per folder; a download never changes the past

- Why (the user): exchange hours become calendar events, a product group's for strategies and a market segment's for the
  CME server's iLink session, both from TradingSessionList.dat only, filed on Z: as data.
- `Calendar/Session.cs` (new): `SessionEvent` (112 B, `CalendarEventType.Session = 8`) and `TradingSessionList` (FTP
  download, parse, segment Open/Closed rule, `DirectoryPath` default `Z:\SessionEvent\CME`). `CmeTradingSchedules.cs`
  (the Reference Data API downloader) is deleted.
- `Calendar/CalendarEvent.cs`: `ICalendarEvent.GetSubdirectory()`, the folder under the type's (empty for the other four
  types; `ProductGroup/<root>` or `MarketSegment/<id>` for sessions). A method, not a property, so it is not serialised.
- `Calendar/CalendarEventFiles.cs`: the caller passes the type's folder; files are `<folder>/<subdirectory>/<day>.<type>event`
  (was `.calendarevent`; none existed); reads take every subfolder; `ReadLatest` reads from a first day.
- `Calendar/CalendarSource.cs`: `CalendarDownload` carries a `CalendarSpan` per folder (`SpansBySubdirectory`) instead of
  one span, because CME groups list different trade dates; the latest versions are read from, and kept from, the earliest
  span start. A download never adds, amends or cancels an event that has happened (the user, 2026-12-15), so live
  downloads no longer stamp "always known" (0).
- `Calendar/Economic.cs`, `Agriculture.cs`: build the new span shape, same behaviour. `CalendarPublisher.cs` passes type
  folders.
- Docs: Spec.md "Calendar" (spans, the past rule, files, "Session events"), C++ handoff C43 (nothing to port).
- Verified: the solution builds; a scratch harness on the 11-22, 11-29 and 12-13 files matched ES to the recorded
  Databento status (15 changes), appended nothing for the same file again or after a restart, and the next week cancelled
  only 5 trailing-edge segment events, each a day before its time.
- Breaks / open: nothing runs the session source yet (CalendarDownloader and the CME server's reader to come). A downloader
  started mid-week no longer files that week's past economic or NASS events. Live economic files on Z: would clash with
  the `Z:\EconomicEvent` history arrays (same extension), so they need their own folder.

## 2026-12-15 — Holidays are Forex Factory economic events; HolidayEvent removed

- Why (the user): a holiday is for the trader, to see why a market is thin; algos will act only on exchange hours, which
  become session events. Forex Factory already picks each currency's market holidays, so it is the source.
- `Calendar/Economic.cs`: `ImpactType.Holiday = 3`. `ForexFactory.FromJson` keeps "Holiday" rows instead of skipping them,
  filed at 00:00 New York on their date (their clock time is a placeholder); a daylight-saving shift, which the export
  also marks Holiday, is skipped. `EconomicEventFilter` passes a holiday only when `ImpactTypes` names Holiday.
- `Calendar/Holiday.cs` renamed `Calendar/CmeTradingSchedules.cs`: `HolidayEvent`, `HolidayEventFilter`, the holiday-break
  rule and the Nager.Date names are deleted; `DownloadSchedules` is kept, public, for the session events to come.
- `Calendar/CalendarEvent.cs`: `CalendarEventType.Holiday` (2) removed, its number reserved.
- `Calendar/CalendarRings.cs`, `CalendarFeed.cs`, `CalendarPublisher.cs`: the `HolidayEvents` ring, feed, writer, source
  and the server's product-group list are removed. Calendar.exe no longer downloads CME's trading schedules.
- `Widget/CalendarWidget.axaml.cs`: no Holiday type; a holiday shows as an Economic row, impact Holiday, its currency as
  the subject.
- Docs: Spec.md "Calendar" (new "Holidays are economic events"), Simulator/spec.txt, C++ handoff C42 (nothing to port).
- Verified: the solution builds; a scratch run of the saved 2026-12-08 export gave "Italian Bank Holiday", EUR, at
  2026-12-08 05:00 UTC, dropped by the default filter and passed by a Holiday filter; a daylight-saving row was skipped.
- Breaks: the ring list is in the Mirror layout, so Mirror ends, workspaces and Calendar.exe deploy together. A widget
  layout that hid the Holiday type opens with its defaults. `Z:\EconomicEvent` has no holidays until it is rebuilt from
  the Forex Factory scrape. Until session events exist, the calendar shows no exchange early closes or closed days.

## 2026-12-15 — A live server refuses to start without its Calendar

- `Provider/Allocate.cs`: `CalendarHeader { int CalendarProcessId }` (4 bytes), posted in the letterbox `<server>/CalendarHeader`.
- `Calendar/Program.cs`: Calendar starts first. It posts its process id (a second Calendar for the server is refused),
  then waits for the server's header and attaches. It still exits with the server.
- `Provider/Context.cs`: in realtime, `ServerContext.Connect` calls `ThrowIfCalendarNotRunning` before posting the server
  header. It reads the box, releases it, and throws unless the process is alive. Backtests are not checked.
- Why: the user's. A live server must not trade without the calendar.
- Breaks: the start order. Live is now Calendar, then the server, every time. C++ P85 ports the check to CmeServer.
- Verified on Windows: no Calendar refused; a dead pid refused; a second Calendar refused; the real Calendar first lets
  the server start; once it is killed, the next start is refused. Spec.md "Calendar".

## 2026-12-15 — Every backtest server starts from the CME_Template server

- `Strategy/Scenario.cs`: `TemplateServerName` (default `"CME_Template"`). In simulation, before `BuildSimulation`,
  `CopyTemplateServer` copies each file of `S:\Servers\Simulation\<TemplateServerName>` that the server lacks. A server's
  own file is kept. A missing template throws.
- `S:\Servers\Simulation\CME_Template` (data, not in the repo):
  - 495 fee files from `S:\CME\Fees`: member Globex rate, maker = taker; clearing 0.03 for micros, nanos and spot-quoted,
    0.15 for the rest. Mapping in `S:\CME\Fees\CME_Template fee mapping 2026-12-15.tsv`.
  - 21 exchange rates (G20 and every fiat `Currency`; ECB 2026-12-14).
  - 244 message-efficiency files from `S:\CME\MessageEfficiency`.
  - An empty RateLimits folder.
- `Data/Currency.cs`: INR 19 to TRY 26 appended (the rest of the G20). C++ P84 (PORT, no lockstep); C41.
- Why: a new backtest server traded with zero fees and refused yen contracts until someone copied files in by hand.
- Verified: a new server got every file and kept its own MES fees; ES, 6E, NIY and MES paid exactly contracts × their
  file's rates over one day. A missing template refused to start. Spec.md "Template server".

## 2026-12-15 — Profit series for a group of roots or contracts

- `Strategy/ProfitSeries.cs`: `AddGroup(groupName, params memberNames)` records "Profit <groupName>", a running total of
  the changes of the roots ("M6E") and contracts ("M6E Dec26") it names. A group of roots is continuous across expiries.
  No position series. The same group again is a no-op; other members under the same name, or a root with one of its
  own contracts, throws. Spec.md "Profit series", "Groups".
- Cold path: nothing allocates after the group is added; the pass scans the groups' member arrays.
- Breaks nothing: existing series are unchanged. Nothing for C++ (strategy library only).
- Verified: Release build of Build. A scratch backtest of ES and MES on 2026-12-10 checked a root group, a contract group,
  a one-member group and a typo: every group equalled the sum of its members at all 1,363 minutes; the typo wrote
  nothing; the same group again was a no-op; other members under one name, and a root with its own contract, were refused.

## 2026-12-15 — Backtests read economic events from Z:\EconomicEvent

- `Calendar/CalendarPublisher.cs`: new `EconomicEventDirectoryPath` (default `Z:\EconomicEvent`). At the clock's start
  a backtest schedules its economic events from there; live still reads `<server>/CalendarEvents/Economic`.
- `Calendar/CalendarEventFiles.cs`: `ReadJsonDayFiles<TEvent>` reads `<yyyy-MM-dd>.<type>event` files, each a JSON
  array. The day-file listing that `ReadVersions` had inline is now `GetDayFilePaths`, shared by both.
- Data: 941 files, 2024-01-02 to 2026-12-14, 14,484 Forex Factory events, converted from Codex's archive CSVs. The CSVs
  and the converter are in `Z:\EconomicEvent\Source`; the rules are in Spec.md "Calendar", "Economic history".
- Breaks: a backtest no longer reads economic events filed in its own server's folder (none existed). Nothing for C++
  (cpp_alignment_report_2026-10-12.md C40).
- Verified: Release build of Build. All 941 files read back identical to what was written. A scratch backtest of ES
  quoted around mid and pulled from a minute before to a minute after each high-impact USD event: on 2026-12-10 (CPI)
  and 2026-12-09 (FOMC, two windows) every event arrived from the folder, no orders rested in any window, and on
  2026-12-09 none of 10,493 fills fell inside one.

## 2026-12-15 — Backtests: one reading thread per tick file, the merge an array scan

- `Data/TickQueue.cs` `TickQueueManager`: one thread per file queue, which fills its ring and sleeps 1 ms while the ring
  is full. It replaces the pool of up to 16 workers sharing a semaphore and a locked list, which spun on full rings
  (about 4 cores per backtest). Spec.md "Backtest file reading and merge".
- `TickMerge`: the earliest front is found by scanning a small array of (queue, front key, enqueue order) instead of the
  locked heap `LockedPriorityQueue` (still used by `Clock`). Same order: `TickMergeKey`, and at an equal key the queue
  keyed first goes first, as the heap did.
- `Tools/Collections/LockedArrayList.cs` deleted (no other user).
- Hot path (clock thread): no allocation after load; the threads and the entry array are made while files open.
- Breaks nothing: same public API (`Add`, `Stop`, `TryPeek`, `Dequeue`), same event order; C# simulator only, nothing for
  C++ (cpp_alignment_report_2026-10-12.md C39).
- Verified: Release build of Build (all projects); the merged stream of the ES/NQ/MES/MNQ day 2026-12-10 is identical
  byte for byte, old heap against new scan (199,461,254 events, one SHA-256); the full one-day backtest went from 236.5 and
  258.5 s to 141.1 and 137.8 s, run back to back, 179,630,058 book changes in each; BenchmarkDotNet merge 92.1 -> 28.8 ns
  an event, no allocation.

## 2026-12-14 — Instrument rows split into what is fixed and what changes; tick bands once per rule

- `Data/Instrument.cs`: the user's layout. A row is one 256-byte `InstrumentHeader`: `InstrumentDefinition` @0 (64 bytes,
  now holding the row's `Header<InstrumentType>`, so byte 0 is the real type), the type's definition @64 (64 bytes each),
  `InstrumentState` @128 (72 bytes: ids, CoreGroup, status, price band, tick size, fees), the type's state @200.
  `InstrumentHeader256` and the old 128-byte common header are gone; access is `row.Definition.X` / `row.State.X` on every
  typed view. `ProductGroupRoot` is a `String8` (CME groups reach 8 characters). Spec.md "Instrument rows".
- Tick bands are no longer copied into every row: one 64-byte table per `TickRuleType` in the new `<server>/TickBands` shared
  array, loaded by `ServerContext` (write mode) from `<server>/TickRules/*.tickrule` (static JSON `TickRule`);
  `Context.GetTickBands`. The catalog's `TickBands` property is removed (ignored on read); `Instrument.GetStepTicks` had no
  caller and is deleted. `Server.OnTickSizeUpdate` refuses a grid change for any instrument with a rule. Spec.md "Tick bands".
- `Execution/RateLimit.cs`: `MessageEfficiency.ProductGroupRoot` is a `String8` @52; the fields after it move 4 bytes and the
  row is 96 bytes. `Calendar/Holiday.cs`: `HolidayEvent.ProductGroupRoot` is a `String8` @88 in its former reserved bytes
  (still 104 bytes), and the holiday parser accepts groups of up to 8 characters.
- `ServerContext.OnInstrumentHeader` stamps a copy of the row instead of writing through its `in` parameter.
- Mechanical: every `instrument.Header.X` run-time read is `instrument.Header.State.X` (Client, Position, RiskLayer, Server,
  Context, Mirror, ServerSimulator, Algo, widgets); `NewInstrumentHeader256` renamed `NewInstrumentHeader`.
- Hot path: no change in work. The same fields are read at a fixed offset (one more constant in the address); no allocation.
- Breaks: every process that maps `InstrumentHeaders`, `MessageEfficiency` or a holiday ring must be rebuilt together, the
  C++ server included (cpp_alignment_report_2026-10-12.md P83). Strategy code outside the library must rename as above.
- Verified: Debug builds of Build, Testing, Debug, Mirror, Workspace and Logging (0 errors); a scratch layout program, 76
  checks on sizes, in-memory offsets, raw row bytes and catalog JSON (old `"ZC"` groups and an old file with `TickBands`
  still load); the template group's scratch day 2026-12-10 runs identical to before (172 futures, TemplateStrategy0 521
  traded, position −3).

## 2026-12-14 — A backtest can load a product's futures without its spreads

- `Strategy/Scenario.cs`: `AddProductSearch` takes an optional `InstrumentType` and passes it to the catalog search; null
  loads the whole folder, as before. Asked for by the Forex/Grains/Livestock session: PRODUCTION_Grains' 13 roots loaded
  about 5,000 instruments, most of them spreads, over the server's 4,096, and the simulator died at startup.
- `Strategy/Strategy.cs`: `GetFuture` and `GetFutureChain` load the root's futures only. A strategy that picks its contract
  through them no longer has the root's spreads in a backtest unless it calls `GetSpread`, which still loads the whole folder.
- `Strategy/CMECoreGroupScenario.cs`: the default window ends 2026-12-12 (was 2026-11-28), where the staging books now end.
- Spec.md "Loading a product". C#-only: nothing for the C++ port.

## 2026-12-14 — Algo behaviour reasons: RollIn, RollOut

- `Execution/Order.cs`: `AlgoBehaviourReason` gains `RollIn` 16 (the contract being rolled into) and `RollOut` 17 (the
  contract being rolled out of), in a new group after risk. Appended, not renumbered into the calendar group, so rows
  written before keep their meaning and an old reader only leaves the two bits unnamed. Spec.md "Algo behaviours" and the
  C++ handoff (P75, 2026-12-13 cover) list them.

## 2026-12-14 — A core group's scenario is composed of its strategies' scenarios

- `Strategy/CMECoreGroupScenario.cs`: the constructor takes the scenarios it is composed of (`params`); new
  `BuildStrategies(CMECoreGroupScenario scenario)` builds a scenario's strategies into the process it is given (a composed
  one builds each part's), and `BuildStrategies()` is `BuildStrategies(this)`; new `PrepareSimulation(serverName)`, called
  first by `BuildSimulation`, readies the simulated server's folder for each part. The constructor's comment no longer
  promises command-line dates (declined).
- `Strategy/TemplateStrategy0Scenario.cs`, `TemplateStrategy1Scenario.cs` (new): each template strategy's own scenario.
  `TemplateCMECoreGroupScenario` is now only the two of them composed, plus its window.
- Why: the user, 2026-12-14: one master scenario composed of the strategies' scenarios. Checked in a scratch backtest (see
  Spec.md "A scenario composed of scenarios"). Overrides of `BuildStrategies()` still compile; they become parts once moved
  to `BuildStrategies(scenario)`. C# strategy library only.

## 2026-12-14 — A backtest strategy sets its own risk limit

- `Strategy/Strategy.cs`: `SetRiskLimit(instrument, maxOrderQuantity, maxPositionQuantity)` writes the strategy's own row
  in a simulation (after the position is got) and does nothing live. `TryTarget` clips to it.
- `Strategy/Scenario.cs`: `SetRiskLimit` deleted. It wrote the firm's row, so the strategy's clip never saw the limit
  and only the server's refusals did (which stop the algo).
- `Strategy/TemplateStrategy0.cs`, `TemplateStrategy1.cs`: each sets 1 lot an order and its maximum position on the month
  it quotes; `TemplateScenario` no longer sets the firm's limit.
- Why: the user, 2026-12-14: strategies set it in a backtest so they can use `TryTarget`. Checked in a scratch backtest
  (see Spec.md "A backtest strategy sets its own limits"). C# strategy library only; nothing for the C++ server.

## 2026-12-14 — Calendar widget scrolls sideways

- `Widget/CalendarWidget.axaml`: the grid shows both scrollbars always, as Positions, Orders, Fills and Alerts do, and the
  Name column is `Auto` instead of `*`. A star column squeezed every column into the visible width, so nothing could scroll
  and the last column (Updated) was cut off.
- Why: the user, 2026-12-14. GUI only; seen working in the mock realtime demo.

## 2026-12-14 — Algos widget: a row's menu opens a position order or the ladder

- `Widget/AlgoWidget.axaml.cs`: right-clicking a row gives its title, Position Order (the Send Order widget on its Position
  tab) and Open Ladder, as the Positions widget's row menu does. A header still toggles columns. `WidgetAlgo.Instrument` added.
- `Widget/Widget.cs`: `WidgetMenus.NewOpenLadderMenuItem` and `NewPositionOrderMenuItem` build those two items; the Positions,
  Algos and Instrument Headers widgets call them instead of each writing the item out. "Position Order…" lost its "…".
- Why: the user, 2026-12-14. GUI only; built, not clicked.

## 2026-12-14 — Reduce-only: an algo's new orders are clipped to the room again

- `Strategy/Algo.cs` (`NewOrder`): a new order carries the strategy's ClientId and StrategyId from the start (`Client.Create`
  still stamps them, with the same values). Before, the template carried the instrument only, so `TryClipToRiskLimit` read the
  reduce-only switch of strategy 0 (ids 0/0), found it off, and left the order at full size; `Client.Create` then stamped the
  real ids and the client refused it `PositionNotReduced`, discarded, so nothing reached the audit and the algo did not stop.
  Amends carried real ids and clipped correctly, but the switch cancels every working order, so after it the algo sent nothing.
- Found in a scratch PRODUCTION_Equity SecondStrategy run (2026-11-02, MNQ Mar27 short 1, ReduceOnly at 16:00): before, a
  2-lot buy every pass and 0 sent; after, a 1-lot buy works from 16:00:00.001 and is repriced with the market.
- Why: the user, 2026-12-14: "when i turn it on all order are cancelled", "trytarget is supposed to clip it to size".
- Hot path: two more field writes per new order; no allocation. C++: P82.

## 2026-12-14 — Send Order widget: the Position tab's inputs get steppers

- `Widget/SendOrderWidget.axaml`: Target, Per Level, Ticks From and Creep (s) are in two rows, each name on the left of its box,
  with ▲ over ▼ on the box's right (step 1, no floor: Send Target greys out on a value the algo cannot work); Reference sits
  under them with the status line beside it. The ▲ / box / ▼ look is one set of styles (`StepUp`, `StepDown`, `StepValue`)
  that Create's and Amend's price and quantity now use too, unchanged on screen; `SideStepper` turns it sideways.
- `Widget/SendOrderWidget.axaml.cs`: eight one-line arrow handlers beside `OnQtyUp`.
- `Provider/Context.cs` (`NewPositionOrderStatusText`): a working target reads "#N: buys K to position T" ("sells" when the
  position is above it), K the lots still to trade (was "#N: working, position P to T").
- Why: the user, 2026-12-14. GUI only; checked in an offline render, not yet in the live app.

## 2026-12-14 — A position order hands back to the strategy once reached

- `Strategy/Algo.cs` (`Target`, step 2): the position order ends the first time the position equals its target, and from
  that pass the strategy's own targets run, as after a cancel. Before, the algo sent an empty ladder at the target, cancelling
  every order, and held there until someone cancelled the target. A later fill does not restart it; a new target does.
- `Provider/Context.cs`: the status line reads "#N: done at T, the strategy trades" (was "at T, holding until cancelled").
- Why: the user, 2026-12-14: "after a position order ends control is given back to the strategy simple as that".
- The target is clipped to the strategy's own `MaxPositionQuantity` (`PositionOrderTarget.GetTargetPositionQuantity`, read each
  pass): MNQ's 10 against a limit of 3 trades to 3 and ends there. `IsReached` and `NewTargets` take the limit; the status line
  shows the clipped target. Before, such a target clipped every order to nothing and worked forever, freezing the strategy.
- C++: P81. Strategy builds; not run in a sim yet.

## 2026-12-14 — Positions widget: Open Equity Curve

- `Widget/PositionsWidget.axaml.cs`: "Open Equity Curve" (📈) under "Open Ladder" opens a chart (`ChartWidget.NewChart`) of
  the position's profit series, `<workspace Series>\Profit ES Dec26.point`. It is greyed when the file does not exist: a server
  workspace, or a position no strategy has got.
- The GUI cannot see the Strategy project, so the names and the file path moved down: `Position.ProfitSeriesName` /
  `PositionSeriesName` and the words `Profit` / `Position` (were `ProfitSeries`' private constants), and
  `Context.GetSeriesFilePath<T>(name)` (was the static `Strategy.GetSeriesFilePath`, which nothing outside HFT calls). The
  file names are unchanged.
- Verified: Strategy, Testing, Workspace and Mirror build; the path the menu builds matches the running Equity_SecondStrategy
  sim's `Series\Profit MNQ Mar27.point`. Not clicked in a running GUI yet.

## 2026-12-14 — Backtests read the Databento staging data: labelled trades and generic ticks

- `Strategy/Scenario.cs`: `DefaultTickHistoryDirectoryPath` is `D:\Cold0\TickHistoryStaging\Backtest-NoSchedule-20261213` and
  `DefaultInstrumentDetailsDirectoryPath` is `D:\Cold1\InstrumentDetailsStaging\Databento-NoSchedule` (were `Z:\...\Databento`).
  `Strategy/CMECoreGroupScenario.cs` and `Testing/Scenario.cs` lose their overrides, which repeated the old `Z:` value.
  `CMECoreGroupScenario`'s default window ends 2026-11-28 (was 2026-12-24), where the staging books end.
- Why: the Databento session (2026-12-14): `Z:` has neither trade labels nor `.GenericTick` files. Staging books run
  2024-09-01 to 2026-11-28, generic ticks to 2026-12-12. Both folders are read-only for HFT; report reader or catalog errors to
  the Databento session. Production solutions get the new defaults only with the next Staging rebuild.
- Verified in scratch: TemplateScenario, ZC Dec26/Mar27, 2026-11-02 to 11-04. Every generic tick reached the simulated
  exchange and the server: status 56 recorded (54 changes, 2 same-status restatements) plus 4 the session schedule made at
  2026-11-02 00:00 before the first recorded status (Open then PreOpen, per contract) = 58 at the server. Equal at both
  ends: OpeningPrice 4, IndicativeOpeningPrice 260, Settlement 10, ClearedVolume 6, OpenInterest 6, PriceLimit 12,
  ImpliedMatchingStatus 20, TradingSessionChange 4, TickSize 4. The strategy filled 3,378 lots on ZC Mar27.

## 2026-12-13 — The simulator reads the tick size from the instrument header

- `Simulator/ServerSimulator.cs`: `InstrumentSimulator` keeps the server's `Instrument` and exposes `TickSize` from its header;
  `GetQuote`, `RaiseExchangeQuote` and `PickOff` use it. `Simulator/DataSimulator.cs`: the own-order filter does too.
  `Data/Instrument.cs`: the header's `TickSize` comment no longer says a schedule moves it.
- Why: the user's fix. A `TickSizeUpdate` moves the header's grid, but the simulator read `InstrumentDetails.TickSize`, the
  catalog's listing value, so after an SR3 halving (0.005 to 0.0025) it would have priced its quotes on the old grid while
  the clients priced on the new one. The schedule had the same gap.
- Cost: a header read per quote built (two references, no allocation). Identical results while the grid does not change.
- No rescale needed: the tick files are on the grid in force, and at a change the file cancels and re-adds every carried
  order on the new grid (Databento session, checked on SR3's 2026-11-15 halving). Simulator, Strategy, Testing and Widget
  build; not run.

---

## 2026-12-13 — HFT's own generic tick types start at 100

- `Data/GenericTick.cs`: `ImpliedMatchingStatus` 200→100, `ShortSaleStatus` 201→101, `TradingSessionChange` 202→102,
  `TickSize` 203→103. 101 and 102 were Databento's venue-specific statistics in an earlier version; no file held them, so
  reusing them costs nothing (Spec.md "Generic ticks" amended).
- Why: the user's choice of numbers.
- Breaks nothing written: no `.GenericTick` file exists yet (0 on Z: and D:), the status files hold only type 0, and the C++
  server has not ported generic ticks (P73). The Databento converter and the C++ must use the new numbers (handoff P73,
  P80 and the 2026-12-13 cover report updated).

---

## 2026-12-13 — Algo behaviour reasons: SessionClose, WeekClose, SessionOpen, DailyStopLoss

- `Execution/Order.cs`: `AlgoBehaviourReason.EndOfSession` and `EndOfWeek` are renamed `SessionClose` and `WeekClose`; new
  `SessionOpen` and `DailyStopLoss`; and every reason is renumbered into groups, in this order: the strategy (Initializing 0),
  the market (1-5), the calendar (SessionOpen 6 … FlatBy 10), scheduled events (11-14), risk (DailyStopLoss 15).
- Why: the user's names and the user's "logical order". The widget's `BehavioursString` lists reasons by bit, so it now
  reads in that order. Nothing used a number: the one cast turns a bit index into its name.
- Breaks: a row's bits mean other reasons than before, so a reader and a writer on different builds name them wrongly
  (rows are reset at `AllocatePosition`, so nothing persisted is affected). A JSON record or log that wrote the old names no
  longer reads back. C++ reads the row only (handoff P75 updated with the new numbers): deploy together.

---

## 2026-12-13 — Catalog schedule removed: tick size is a generic tick, the front month comes from last trades

- `Data/InstrumentDetails.cs`: `Schedule`, `Replayed`, `ApplyScheduled` and the `InstrumentDetail` entry family (the base,
  `InstrumentDetail<T>` and the Double, String, MatchRule, Bool and TickBands leaves) are deleted. `MatchRule` is a fixed
  catalog field, a 20-byte struct that fits a generic tick's payload (`MatchType`, new `IsOnSheet`, `IsLevelingEnabled`,
  three byte percents, two reserved bytes, then three ints: two minimums and the top maximum); `ProRataPercent` is kept
  because two sheet rows have FIFO 20 and a blank pro-rata.
  `TickBands` is a fixed catalog array that `NewInstrumentHeader256` copies into the header.
- `Data/GenericTick.cs`: `GenericTickType.TickSize` (203) and `TickSizeUpdate` (`TickSize` @32, double, 64 bytes).
  `Provider/Server.cs`: `OnTickSizeUpdate` moves the grid only when the value differs, and throws on an instrument with tick
  bands; the tick is published every time, like the other generic ticks.
- `Simulator/ServerSimulator.cs`: `ApplySchedules` is replaced by `SetFrontMonths` (Databento's rule: per exchange and root,
  each future is front from the previous one's last trade until its own; flags at the run's start written at once, a Clock
  reminder per flip inside the run).
- Comments on `TickBands`, `InstrumentHeader` and `FutureHeader.IsFrontMonth` say where each value now comes from. The wrong
  claim that front months were derived "where daily volume crosses" went with `Replayed`.
- Why: the user's call, less code. A schedule carried three things. Tick size changes about 100 times a year, and only
  between sessions, so a daily-restated generic tick is enough because backtests always start at a day's start. The front
  month is a rule over dates already in the catalog. Nothing replays a match rule or tick-band change: the match rule is one
  sheet's snapshot that nothing reads, and tick bands are options-only, which are not replayed.
- Verified (scratch, 2026-12-13): an old staged catalog file (SR3 Nov-23) loads, with `Schedule` ignored; its match rule
  fills the struct (20 bytes) and round-trips; the rewrite has no `Schedule`. `SetFrontMonths`' rule matched the old
  `IsFrontMonth` entries on 322 of 322 futures (ZC, ES, SR3, CL, ZN). Data, Provider, Simulator, Strategy, Testing, Widget,
  Mirror, Workspace, Calendar and Logging build.
- Breaks:
  - Until the Databento converter writes `TickSize` generic ticks, a contract whose grid changed (STIR halvings) replays on
    its listing grid.
  - Old catalog records read `IsOnSheet` false, so the catalog wants a rewrite in the new shape (no `Schedule`, top-level
    `TickBands` for options).
  - The Databento codebase's front-month and schedule code (`DeriveFrontMonths`, `InstrumentDetailBool` and the like) no
    longer builds against this tree.
  - Live C++ must reserve type 203 (handoff P80). Not run in a backtest.

---

## 2026-12-12 — Trading status: one full list of exchange states, what each allows per venue in code; short-sale status an enum

- `Data/GenericTick.cs`: `TradingStatus` grows from six coarse states to every state CME, the stock exchanges and options
  venues send (Unknown 0, Open 1, Closed 2, PreOpen 3, Halted 4, AuctionNoCancel 5, Quoting 6, Paused 7, Suspended 8,
  PreCross 9, Cross 10, Rotation 11, NewPriceIndication 12, PreClose 13, PostClose 14, NotAvailableForTrading 15). 0-5 keep
  their numbers; 3 `Auction` is renamed `PreOpen`. `TradingStatusAction`, `TriState` and the record's `IsTrading`,
  `IsQuoting` and action fields are deleted; `TradingStatusUpdate` is the state @32 and the reason @38, @33-@37 reserved.
- New `TradingRules`: per venue, a 64-bit mask per question (send, modify, cancel), bit n = state n, in
  `TradingRules.s_tradingRulesByVenue` (256 rows). CME's row (`Own`) is exactly the old rule; the stock exchanges' rows are
  empty (allow nothing) until checked. New `TradingStatuses.IsAuction` and `IsClosed` for what does not depend on the venue.
- `RiskLayer.MaySend(tradingStatus, venue, orderTargetAction)` reads the venue's row; `ValidateInstrument` takes the order's
  venue; `Algo.Send` and the simulated exchange pass `OrderTarget.Venue`. The four `== TradingStatus.Closed` sites (server,
  risk layer, markouts, simulator) are `IsClosed()`; the simulator's crossed-book guess publishes PreOpen; the ladder colours
  every auction state amber and Paused and Suspended red.
- `ShortSaleStatus` enum (Unknown 0, Allowed 1, AboveBestBidOnly 2) replaces the bool `IsShortSaleAllowed` on
  `ShortSaleStatusUpdate` @32 and `StockHeader` @168.
- Generic ticks: 14 Volatility, 15 Delta, 20 IndicativeClosePrice and 24-26 the auction collars are not kept, with their
  records: none of the CME data or the five listing stock exchanges' two years carries a row. 11, 16 and 201 are kept. The
  consolidated EQUS.SUMMARY feed is not used (the user).
- Why: the user's design. A state the coarse list could not hold (a stock's quoting-only window, Nasdaq's limit-up/limit-down
  pause, a suspension) now has a place, and the gate asks "can I send" instead of "is it open". The rules are in code, not in
  the records, so a rule found wrong is fixed once and every recorded day replays with the fix, and the backtest converter and
  the live feed handler do not each write CME's rules.
- Breaks: a JSON record that wrote `"Auction"` by name no longer reads back. No file holds the deleted flags or action (the
  Databento session: only old `.TradingStatus` files exist, bytes 33-63 zero). The Databento codebase's `StatusHistory.cs`
  uses the deleted types, so its daily status converter does not build against this tree until its GenericTick rewrite
  (awaiting the user's go in that session). Live C++ must map CME's NewPriceIndication, PreCross,
  Cross, PostClose and NotAvailableForTrading to their own values (handoff P79). Data, Provider, Simulator, Strategy, Testing,
  Widget, Mirror, Workspace, Calendar and Logging build. Not run in a backtest; not benchmarked (`MaySend` is one array load
  and a shift where it was a switch).

---

## 2026-12-11 — Generic ticks: twelve exchange statistics not kept

- `Data/GenericTick.cs`: removed `TradingSessionLowPrice` 4, `TradingSessionHighPrice` 5, `LowestOffer` 7, `HighestBid` 8,
  `NetChange` 12, `Vwap` 13, `BlockVolume` 19, `MarketWideCircuitBreakerLevel1`-`3` 21-23, `VenueSpecificVolume` 101 and
  `VenueSpecificPrice` 102, with their records (512 → 391 lines). Their numbers are never reused.
- Why: the user's decision after the Databento session's census of every CME statistic, 2024-09-01 to 2026-12-07 (11.3
  billion rows). 4/5/7/8 are computable from our own book and trades and are 8.8 billion of those rows; 12, 13, 19 and 21-23
  are computable, covered by `TradingStatus`, or never sent; 101/102 have no defined meaning. `FixingPrice` and
  `TradingSessionChange` are kept at the user's call. The stock and option candidates (11, 14-16, 20, 24-26, 201) wait for
  tomorrow's downloads, kept only if those carry rows.
- `Spec.md` "Generic ticks" and the C++ handoff P73 list the kept types; the C++ server must not send the cut ones.
- Breaks nothing on disk: no `.GenericTick` file has been written yet. Simulator and Strategy build.

---

## 2026-12-11 — The catalog's match rule holds CME's allocation settings; Sessions, DerivedFields and IsDerived removed

- `Data/InstrumentDetails.cs`: `MatchType` is now `MatchRule` (`MatchType` plus `TopPercent`, `TopMinimumLots`,
  `TopMaximumLots`, `FifoPercent`, `ProRataPercent`, `ProRataMinimumLots`, `IsLevelingEnabled`: one per column of CME's
  Globex Product Reference Sheet, percents whole), scheduled as one `InstrumentDetailMatchRule` entry (`ValueType`
  "MatchRule"). Null when the sheet does not list the product, 0 or false for a blank cell. Asked for by the user through
  the Databento session, which fills every missing catalog field in one pass. The sheet's rows settled the shape: the top
  minimum and maximum are lots, the top percent is its own column (so no `IsTopOrderEnabled`), and there is no lead market
  maker column (so no `LmmPercent`).
- `ApplyScheduled` takes a `MatchRule` entry and changes no header field. Before, a scheduled `MatchType` had no case and
  would have thrown in the simulator's schedule walk.
- Removed: `Sessions` (read by nothing; trading hours come as `TradingStatusUpdate`), `DerivedFields` and
  `InstrumentDetail.IsDerived` (read by nothing; the user decided rule-filled values need no flag).
- Breaks: in a catalog file written before, the old top-level `"MatchType"`, `"Sessions"` and `"DerivedFields"` and an
  entry's `"IsDerived"` are ignored on read (the match rule then reads Unknown), but a schedule entry with `ValueType`
  "MatchType" no longer loads. The staged catalog is rewritten by the Databento session in the same pass. Verified in scratch: a record and a schedule entry round-trip
  through JSON, an unread setting stays absent, and `ApplyScheduled` accepts the entry. Simulator builds, 0 warnings.
- No C++ change: catalog only.

---

## 2026-12-11 — Implied trades: live publishes an overflowing trade at once; backtests keep the full list's label

- Docs only: `Spec.md` "Implied trades" step 6, `Simulator/spec.txt` "Prints by Kind", the C++ handoff (P71 step 6 and
  Overflow, P76 Publication marked superseded, new P78).
- The user's decision in the ILink3 session replaces the 2026-12-07 wait: live, a trade entry whose order list continues in a
  later packet goes out at once, its unlisted lots `Buy`/`Sell`, with no correction afterwards. The trade then moves the
  book before CME's book messages (0.42 to 1.2 ms later on a sweep) instead of waiting about 10 µs for the list.
- The user's decision here: backtests keep the full list's label. Copying live would make the simulator fill queues with
  implied lots that never rested in the book; the converter would also need packet boundaries. Live and backtest labels
  differ only on late entries (grains 340: 258 of 271 late entries in 40 hours had implied lots; 318: 3 of 6,095).
- Breaks nothing: no code changes; the C++ side is ILink3's.

---

## 2026-12-10 — The order-built book spans 131,072 ticks: NQ backtests no longer stop on a good file

- `Data/MarketByPriceFromOrders.cs`: `PriceLevelsByTicks.s_defaultWidth` is `1 << 17` (was `1 << 16`); its comment, which
  said every CME future fit, now cites NQ. NQ keeps resting asks from about 140,000 ticks (NQ 35,000.00) up. When NQ
  opened near 101,000 to 105,000, more than 64 of them lay past the array's edge and the book went not valid at the opening
  snapshot: on 5 of 29 Databento NQ sessions (2026-11-22, 23, 25, 26, 27; 91 to 111 far asks), where the simulator threw
  "the tick file is corrupt". At 131,072: 0 failed, at most 5 far asks and 9 far bids (MNQ never failed; 41 at most at
  65,536). Live CME hit the same on 2026-12-07 and already passes 1 << 17; P77 makes it the one default. The book a
  strategy reads is unchanged while valid; speed unchanged (NKD 18.1, EMD 18.2 ns an event at both widths); memory about
  1 MB per instrument instead of 0.5 MB. Spec.md "Market by price from orders" (Width), Simulator/spec.txt, P66, P77.

---

## 2026-12-09 — The solution builds again: strategies build their own clients everywhere

- `Strategy/Scenario.cs`: `Start` built the `AlertManager` from `Clients[0]` before `BuildStrategies`, but no scenario adds a
  client in its Build methods any more (the strategies' constructors do, through `NewClient`), so every scenario would have
  thrown at start. The `AlertManager` is now built right after `BuildStrategies`, still on `Clients[0]` (the first strategy's
  client), so its workspace's Alerts widget shows the alerts as before. The extra `Clients[0].OrderRejected` subscription is
  gone: `NewClient` already subscribes every client, so the first client's rejects alerted twice. The `Clients` and
  `NewClient` comments no longer mention a scenario's own client; nor does `Strategy`'s constructor summary.
- `Strategy/CMECoreGroupScenario.cs`: `SeedServerSettings("CME_Default")` deleted; the method never existed (not in git, not
  in any repo under C:\Home\csharp\HFT) and no `CME_Default` server folder exists.
- `Strategy/Program.cs`: starts `TemplateScenario`. Its `TestScenario` read Refinitiv ticks and the old `Z:\InstrumentDetails`
  catalog (no definition sections, so it no longer loads) and its client named a server that was not its own; it is in git.
- `Testing/Scenario.cs`, `Testing/Strategy.cs`: the removed `ClientName` override becomes a private `_clientDirectoryPath`
  handed to `TestingStrategy`, whose constructor passes it on; the two `Clients.Add` lines are gone.
- `Data/Instrument.cs` (`Header<T>`), `Calendar/CalendarEvent.cs` (`Bitset64<TEnum>`): `[RegisterJson]` removed. On an open
  generic it generated nothing (SYSLIB1030); the closed types still get metadata through the structs that hold them.
- The three "Reference to type 'Target' claims it is defined in 'Provider'" errors needed no fix: Testing compiled against the
  last `Strategy.dll` that built (2026-12-07 09:45 UTC), from before `Target` moved to Execution.
- The whole solution builds: 0 errors. Left as they were: `Testing/Make.cs` and `Testing/Test.cs` unused locals, the nullable
  warning at `Widget/ChartWidget.axaml.cs:571`, the obsolete `Bitmap.Save` at `Workspace/WorkspaceRunner.cs:292`.
- Breaks: a scenario outside HFT that still adds a client in a Build method no longer gets that client's rejects alerted
  (it already fails to build on `Strategy`'s constructor). Not run: no scenario was started (the Z: catalog is still in the old
  format and does not load).

---

## 2026-12-09 — Implied trades: implied lots exclude own-side legs; one order queue per event; the overflow wait decided

- `Spec.md` "Implied trades", docs only (the rule runs in the Databento converter and the C++ server):
  - Step 4: implied = the aggressor entry's size less its outright lots **and its own-side leg lots**. The size counts everyone
    on the aggressor's side at the price, so own-side orders filled through the spreads were counted twice. ZL 2026-11-24: a
    `Buy` of 5 listing three resting 1-lot bids is `ImpliedBuy` 2 + `LegSell` 3, not 5 + 3. Every entry prints exactly its
    size. Found by the Databento session (98 ZL days), confirmed on the wire by the ILink3 session (19 entries in 40 hours on
    340, none in 5.8 million on 318). ZL figures: implied 32,174 → 32,156; staging 32,111 → 32,093.
  - Step 1: an event's orders are one queue (entries join its end, orders are dealt from its front), so a list can continue
    in a message that carries new entries of its own (ZSF7 example). Template 48 has no aggressor-order field (checked in the
    box's MDP3 schema); Databento lists the aggressor's own fill, first, only when it rested before.
  - Step 5: the auction lot balance measured on the wire (2q both-sided, q one-sided, nothing between).
  - Step 6 and Open: the user decided the wait on 2026-12-07 ("lets wait so the labels are correct"), relayed by ILink3.
    Step 1's "first order is the aggressor's own" verified on ILink3's recordings: 6,150,966 aggressor entries on 340 and
    318, never a resting order on the opposite side. Only the live parser deals the queue; Databento's rows already pair
    each entry with its orders, so the converter needs nothing.
- `cpp_alignment_report_2026-10-12.md`: P71 steps 1, 4 and 6, its bug check (the lots listed after the aggressor's own order
  above the entry's quantity; an overflow order at another price is no longer refused) and its acceptance figure; new P76
  with the three corrections and the bug counters at 0 on ILink3's recordings. Reviewed against the wire by ILink3, whose
  three fixes are in (no live parser exists yet; Databento confirmed two ZSF7 levels, not nine; the example's price dropped,
  as it was not in MDP3 units). No C++ reads the order list yet, so nothing built is affected.

- `Strategy/Strategy.cs`: `GetFuture` and `GetFutureChain` take a `ContractPeriod contract` instead of `Timestamp maturity` and
  `PeriodType` (the period comes from the contract). The rule is the root's futures of that period whose contract is that one or
  later, nearest first; there is no last-trade check, so a contract that has stopped trading is still chosen. `GetFutureHeaderIds`
  sorts by contract (a `SortedDictionary`) instead of trusting row order, and calls `AddProductSearch` itself (it was in both
  callers). `GetNextMonth` is the first other row from the future's contract on, not `GetFuture` a nanosecond after its last trade.
  Why: matching a month across products by last trade date fails where their rules differ (CL for HO Jan-27 gave CL Feb-27).
- `Data/Symbology.cs`: `ContractPeriod.FromTimestamp`, the monthly period a moment falls in, UTC.
- Callers: `Testing/Scenario.cs` (one `thisMonth` for all 13; MET/MBT's own `Timestamp thisMonth` deleted),
  `Strategy/TemplateScenario.cs`, `Strategy/TemplateCoreGroupScenario.cs` pass `FromTimestamp(Clock.Now)`;
  `Strategy/TemplateStrategy0.cs` takes meal and oil at `soybean.Contract`; `Strategy/Program.cs` at `FromTimestamp(SimulationEnd)`
  (6E/6A/6J Jan-24, as before).
- Behaviour: a front-month caller passing this month gets this month's contract even after it stops trading (CL in December
  gets CL Dec-26, stopped 2026-11-20). Spec.md "Periods and names" updated. Breaks every caller outside HFT that passes a
  `Timestamp`. Strategy builds but for the two existing errors (CMECoreGroupScenario.cs:59, Program.cs:25); Testing compiled in a
  scratch copy with those and its own `ClientName` errors stubbed, no error on the changed lines. Not run. No C++ change.

---

## 2026-12-09 — TemplateStrategy0: reduce only and a creep toward flat before each month's flat-by

- `Strategy/TemplateStrategy0.cs`: each month subscribes the contract calendar's FlatBy for its soybeans, and a `Clock`
  reminder at three days before it sets `ReduceOnly` and `Creep` for `FlatBy` (at once if passed). An hourly `TickTocker`
  counts a tick each hour while Creep is on (Clock thread, handed across with `Volatile`), and the fair value moves that
  many ticks toward flat: down for a long, up for a short, none when flat. The creep is in the fair value, so the chart and
  the markouts carry it. An example: the count is not saved across a restart and never goes back down.

---

## 2026-12-09 — TemplateStrategy0 pulls around reports and weather runs by reminders, as TemplateStrategy1 does

- `Strategy/TemplateStrategy0.cs`: `AddSoybeanCrush` subscribes each month to the soy reports and the GFS and ECMWF HRES
  runs, as `TemplateStrategy1.AddSecondMonth` does its calendars. Each event adds two `Clock` reminders (`AddPullReminders`):
  `Pull` for `ReportEvent` or `WeatherEvent` on a minute before, off a minute after (at once if passed). Same windows and
  labels as before. Deleted: `UpcomingEvents<TEvent>`, the once-a-second timer, `IsReportNear` / `IsWeatherRunNear` and
  their flags (238 lines to 157). Like TemplateStrategy1's, an example: a cancelled or moved event, and two events of one reason
  within two minutes of each other, are not handled; the reminders run on the Clock thread live (Spec.md "Open (2026-10-16)").
- `Strategy/TemplateStrategy1.cs`: the summaries reflowed and a stray blank line removed (no code change).

---

## 2026-12-09 — TemplateStrategy1 is reduce only around corn reports

- `Strategy/TemplateStrategy1.cs`: subscribes the report calendar for `Commodity.Corn`. Each report adds two `Clock`
  reminders: `ReduceOnly` for `ReportEvent` on a minute before the release, off five minutes after (at once if passed). The
  ladder already rests only its exits under ReduceOnly. ReduceOnly, not a new PullEntries: Spec.md "Algo behaviours" says
  there is none, because that is ReduceOnly. It is an example: a cancelled or moved report, and two corn reports within six
  minutes of each other (the first one's off clears the second's window), are not handled.

---

## 2026-12-09 — The template strategies set their markouts' fair value, not the ladder algo

- `Strategy/TemplateLadderAlgo.cs`: no `Markouts`; `Requote` takes the fair value and half spread only.
- `Strategy/TemplateStrategy0.cs`, `TemplateStrategy1.cs`: each month holds its position's `Markouts` and sets
  `FairValuePrice` after pricing, at each book change, as Spec.md "The fair value is the strategy's" says. Same values as
  before. Why: the fair value is the strategy's calculation; the algo only works the orders.

---

## 2026-12-09 — TemplateStrategy1 widens its ladder while the second month is volatile

- `Strategy/TemplateLadderAlgo.cs`: `TicksBetweenLevels` (default 1), the strategy's: the levels are that many ticks apart.
- `Strategy/TemplateStrategy1.cs`: a `StdDev` of the second month's one-second mid move in ticks, half-life 60 samples
  ("<symbol> Volatility 1s Ticks", saved like the others, part of the model's readiness). At each book change, while it is
  above 6 ticks, it sets `Widen` for `VolatilitySpike` and `TicksBetweenLevels` 2; otherwise it clears the label and sets 1.

---

## 2026-12-09 — TemplateLadderAlgo pauses only through Pull; TemplateStrategy0 labels its event pulls

- `Strategy/TemplateLadderAlgo.cs`: `Requote` loses `isPaused` and the algo its `IsPaused`; it rests nothing while Pull is
  on (`IsBehaviourActive`), so every stop shows its reason in the AlgoWidget.
- `Strategy/TemplateStrategy0.cs`: the timer publishes `IsReportNear` and `IsWeatherRunNear` (was one `IsEventPaused`), and
  each month sets `Pull` for `ReportEvent` and for `WeatherEvent` from them at each book change, on the strategy thread.
- `Strategy/TemplateStrategy1.cs`: drops `isPaused: false`. Spec.md "Algo behaviours" says so.

---

## 2026-12-09 — TemplateStrategy1 is reduce only from three days before the front month's flat-by

- `Execution/Order.cs`: `AlgoBehaviourReason.FlatBy = 12`. C++ handoff (cpp_alignment_report_2026-10-12.md) lists it.
- `Strategy/TemplateStrategy1.cs`: subscribes the contract calendar's FlatBy for the front month and adds a `Clock`
  reminder at three days before that flat-by which sets `ReduceOnly` for `FlatBy` on its algo, which then rests only its
  exits; the reminder fires at once if that time has passed. It is an example: a moved or cancelled flat-by is not handled.
- Live, the reminder runs on the Clock thread, so the algo's AlgoState row has two writers (Spec.md "Open (2026-10-16)").

---

## 2026-12-09 — Template strategies label their pulls: Pull for InvalidQuote, Wait for Initializing

- `Execution/Order.cs`: `AlgoBehaviourReason.Initializing = 11`, the strategy's statistics not yet initialized. C++ handoff
  (cpp_alignment_report_2026-10-12.md) lists it.
- `Strategy/TemplateStrategy0.cs`, `TemplateStrategy1.cs`: where they priced nothing and returned silently, they now set
  `Pull` for `InvalidQuote` (any book they price from unquoted) and `Wait` for `Initializing` (a statistic not yet
  initialized) on their algo, and still return a NaN price.
- `Strategy/TemplateLadderAlgo.cs`: no longer writes `InvalidQuote` itself; it checks its own book without a label, so the
  reason has one writer (see Spec.md "Algo behaviours", "One writer per reason").
- Still unlabelled: TemplateStrategy0's pause around reports and weather runs (`Requote`'s `isPaused`); labelled in the
  entry above.
- `Strategy/TemplateScenario.cs`: backtests TemplateStrategy1 on corn's front month instead of TemplateStrategy0 on four
  soybean months (client `Template_TemplateStrategy1`); the risk limit is set on the second month, which
  `TemplateStrategy1.AddSecondMonth` now returns.

---

## 2026-12-09 — TemplateLadderAlgo: entries and exits; ReduceOnly rests only the exits

- `Strategy/Algo.cs`: `IsBehaviourActive(AlgoBehaviour)`, true while any reason holds the behaviour on; it reads the algo's own
  copy of its row (one compare, no allocation).
- `Strategy/TemplateLadderAlgo.cs`: each side's levels split into exits (the first levels of the side that takes the position
  toward flat, a level a lot of it) and entries (the rest, a turnover past flat included); while ReduceOnly is on, the
  entries are skipped. Same levels and prices as before when it is off. Nothing turns ReduceOnly on yet: a strategy does
  it with `SetBehaviour(AlgoBehaviour.ReduceOnly, reason, isActive)` on its algo.
- `Execution/Order.cs`, Spec.md "Algo behaviours": an algo may now act on a behaviour (comments and docs only).

---

## 2026-12-09 — `Strategy.GetNextMonth`; TemplateStrategy1 rewritten: the second month off its mid and the front month's lead

- `Strategy/Strategy.cs`: `GetNextMonth(future)`, the next listed contract of the future's root and period, as
  `GetFuture` a nanosecond after the future's last trade.
- `Strategy/TemplateStrategy1.cs`: rewritten from scratch. `AddSecondMonth(front, maximumPosition)` finds the second month
  with `GetNextMonth`. Once a second (a `TickTocker` asks, the next book change samples, so the statistics stay on the
  strategy thread): the front month's mid move less the second month's goes into a `Mean` (half-life 300 s), and a
  `Regression` (half-life 300 s) takes the second month's move over the second on that mean at its start, and a `StdDev`
  ("<second> Error", half-life 300 s) its error before each sample moves the betas. Fair value =
  second mid + beta × the mean's `GetPoint` with the moves so far; half spread = the error's standard deviation. Charts:
  Fair Value, Half Spread. A trading-status change skips the moves across it. The calendar spread, the volatility
  statistic and the pause before the front month's flat-by are gone.
- `Data/Factor.cs`: `Regression.GetPoint(inputs)`, the target the betas give for these inputs, without adding them.
  `TemplateStrategy0` uses it for its regression price in place of the betas written out by hand (same value).
- `Strategy/TemplateCoreGroupScenario.cs`: gives TemplateStrategy1 corn's front month (`GetFuture`) instead of a chain and
  a calendar spread.

---

## 2026-12-09 — Off the hot path, `List<T>` replaces `ArrayList<T>`

- `InstrumentDetailsSearch.Search` and `TickHistorySearch.Search` return `List<T>`. Each thread's matches join the results with
  `AddRange` under the lock. Their callers no longer dispose the result: `Data/Program.cs`, `Simulator/DataSimulator.cs`,
  `Strategy/Program.cs` and `Strategy/Scenario.cs`.
- `Data/Program.cs` `Verify`: the per-day counts are a `Dictionary`, whose keys sort as a `List`.
- `Widget/LadderWidget.axaml.cs`: my orders by price are a `Dictionary<int, List<OrderQuantity>>`. The old lists no longer
  need disposing each pass.
- Small refactor, both `Search` methods: `ex`, `a`/`b` and `local` renamed; a function summary added; the "hot loop"
  comment replaced (both are startup code); the Ticker filter's comment said Exchange.
- Kept on `ArrayList<T>` as hot path: `Algo`, the simulator's matching (`ServerSimulator`, `OrderManager`) and the replay
  pump (`TickQueue`). `MarketByOrderBook`'s snapshot copies still take `HashMap.CopyKeys`, an `ArrayList`: they run per
  snapshot in a book that the per-message path updates.
- Why: the user, 2026-12-09: off the hot path, a plain `List`.
- Tested: Data, Simulator, Widget and Workspace build. Strategy fails only on its two in-progress errors
  (`CMECoreGroupScenario.cs:59`, `Program.cs:25`).
- No behaviour change. Net about −7 lines.

---

## 2026-12-09 — Algos widget: each algo's behaviours, reasons, risk switch and position order

- `Widget/AlgoWidget.axaml(.cs)` (new): `AlgoWidget`, one row per position of the workspace's strategy, every 250 ms. Columns:
  ShortSymbol, AlgoStatus, Behaviours (`AlgoState.BehavioursString`), Timestamp (last change, ms), PositionOrder; Symbol and
  InstrumentId hidden. `WidgetAlgo` is one row. A row being written (`TryCopy` false) keeps its last value. Empty in a
  server workspace (strategy 0 has no algo). Every column sizes to its content; opens 1280 px wide.
- `Provider/Context.cs`: `NewPositionOrderStatusText(instrumentId)`, moved unchanged from `SendOrderWidget`, which now calls it.
  Why: the Algos widget shows the same line; one copy instead of two.
- Registered in `Widget/Widgets.cs`, the Workspace "Widgets" menu ("Algos", after Orders) and the phone's widget list.
- Why: the trader sees a side pull on the ladder and opens this to see which behaviour and reason the strategy's code set.
- Tested:
  - Workspace builds with no warnings from these files.
  - A headless render (scratch `AlgoShot`) of real `Future` rows over a scratch region, with `AlgoState` rows as
    `SetBehaviour` leaves them: every behaviour and reason shows, and nothing is clipped at the default width.
  - Not run against a live context: `Refresh` (the `PositionIds` walk and the row copies) is not exercised.
- Lines: `AlgoWidget.axaml(.cs)` +189 (new); `Context.cs` +25; `SendOrderWidget.axaml.cs` −27; `Widgets.cs` +1;
  `Workspace.axaml` +1; `PhoneView.axaml.cs` ±0; `Spec.md` +10.
- C++: nothing (GUI only).

---

## 2026-12-09 — Algo behaviours: a strategy labels what its algo does and why (`AlgoState`)

- `Execution/Order.cs`:
  - `AlgoBehaviour` (13 values, at most 16) and `AlgoBehaviourReason` (11, at most 64).
  - The `AlgoState` row (`OrderType.AlgoState = 21`, 192 bytes). For each behaviour it holds a `Bitset64` of the reasons
    holding it on, plus the time of the last change. `BehavioursString` gives `Pull(InvalidQuote) | WidenExits(VolatilitySpike)`.
- `Provider/Context.cs`:
  - `<server>/AlgoStates`, one row per position, created right after `PositionOrderStates`.
  - `GetAlgoState(strategyId, instrumentId)`.
  - `AllocatePosition` resets the row.
- `Strategy/Algo.cs`: `SetBehaviour(behaviour, reason, isActive)` replaces the draft's two shared bitsets, which did not
  compile (CS1612, a struct property changed through its copy) and lost which reason held which behaviour. It writes the row
  only when a reason changes.
- `Strategy/AlgoBehvaiour.cs` (the user's untracked draft) deleted. A copy is in the session scratchpad.
- `Strategy/TemplateLadderAlgo.cs`: `Pull(InvalidQuote)` now goes on to an empty `TryTarget`, which cancels the working orders.
  The draft's `return` left them working while the label said Pull.
- `Tools/Array.cs`: `InlineArrayConverterFactory.Register<Bitset64>()`, so the row serialises.
- **Fixed, comments only.** The offsets on `PositionOrderTarget` and `PositionOrderState`, and in the C++ handoff's P72, were
  written as if `Header<OrderType>` were 1 byte. It is 4 bytes (`Size = 4`), so every field after it sits 3 bytes later:
  `OrderHeader` @4, and the target's own fields @32..@47. The code is unchanged.
- Why: a trader watching the ladder sees a side pull but not why.
- Tested:
  - A scratch harness on the real types: 192 bytes, `Timestamp` @8, `ReasonsByBehaviour` @16, type 21.
  - A shared row driven through `SetBehaviour`'s body: written only on a change. Clearing one reason leaves the behaviour on
    for its others: `Pull(InvalidQuote, EndOfSession)`, then `Pull(EndOfSession)`.
  - The JSON serialises.
  - The solution builds. Strategy fails only on `CMECoreGroupScenario.cs:59` and `Program.cs:24` (in-progress files).
  - Not run in a sim. The AlgoWidget came in the next entry.
- Hot path (BenchmarkDotNet, scratch, 8 rules a pass, desktop):
  - 5.7 ns when nothing changes;
  - 7.5 ns for the draft;
  - about +8.5 ns for a rule that flips;
  - 0 bytes allocated.
- Lines:
  - `Order.cs` +86 −12;
  - `Context.cs` +7;
  - `Algo.cs` +8 over the draft (+21 over HEAD);
  - `Array.cs` +1;
  - `TemplateLadderAlgo.cs` −3;
  - `AlgoBehvaiour.cs` −50;
  - `Spec.md` +43.
- C++: P75 and L19; P72's offsets corrected.

---

## 2026-12-09 — Alerts widget: today's alerts from the principal's and the GUI's Alerts folders

- `Widget/AlertsWidget.axaml(.cs)` (new) holds:
  - `AlertsWidget`. It lists today's alerts (by UTC date), newest first, from `Alerts/<yyyy-MM-dd>.alert` in the
    principal's folder and in this GUI's own `<principal>_GUI<n>` folder. Every second it adds what each file gained, at
    most 64 MB a pass. Columns: Time (UTC), Type, Symbol, Action, Source, Reasons, Message. Rows have no fixed height, so
    an exception shows its whole stack trace.
  - `WidgetAlert`, one row. Each field is the text Logging wrote, so a renamed enum value still shows.
    `AddWidgetAlerts` reads the whole alerts in a span of a file. An alert still being written waits for the next pass.
    After a torn alert, it goes on from the next alert (see Spec.md "Alerts widget").
- Registered in `Widgets.NewWidget` and the Workspace's Widgets menu ("Alerts"). It is not on the phone, which hosts only
  the row-fed widgets.
- Why: no widget showed the alerts. They reached only their files and, for a server with a Telegram config, its Alert
  chat.
- Found on S: and left as it is:
  - 16 files, up to 2026-09-07, are an older plain-text format.
  - Alerts written before 2026-09-24 have no `Timestamp`.
  - 7 alerts in `SandP500/2026-09-22` name the action `Amend`.
  - Two files of 2026-10-01 each hold an alert torn by a Logging restart.
- Tested in a scratch harness on the widget's own `AddWidgetAlerts` and `ReadBytesFrom`:
  - All 76 JSON files on S: (11.8 GB, 11,542,900 alerts), read pass by pass. Each count equals an independent count of
    the lines that open an alert, and nothing but the last line end is left.
  - A file growing in appends of 1 to 4,096 bytes gives the rows it gives read whole.
  - An alert torn at each of its bytes (2,864 cases, CRLF and LF), then the next run's alerts appended straight after
    it, gives every alert but the torn one.
  - The widget has not been opened in a GUI.
- Cost: a 1.27 GB alert day reads in 5.4 s and its rows keep 2.4 GB (2,136 bytes an alert, mostly stack traces).
- Hot path: none. Cold path, GUI process.
- Lines: `AlertsWidget.axaml.cs` +162, `AlertsWidget.axaml` +36, `Widgets.cs` +1, `Workspace.axaml` +1, `Spec.md` +10.
  GUI only: no C++ change.

---

## 2026-12-08/09 — Generic ticks replace the Statistic record, one record per type; AssetClass; AuctionNoCancel; implied matching and short-sale status

Why: one `Statistic` layout for every statistic was too rigid and cut data to fit. Every exchange fact now has its own
64-byte record holding everything its source gives, the trading status joins them under one `TickType`, and the status
carries Databento's whole status record.
- `Data/GenericTick.cs` (new) holds:
  - `GenericTickType`: 0 TradingStatus, 1–26 Databento's `StatType` (its 17 and 18 are one `PriceLimit` 17 with a `Side`),
    101 and 102 its venue-specific 10001 and 10002, and HFT's own 200 ImpliedMatchingStatus, 201 ShortSaleStatus, 202
    TradingSessionChange.
  - `TradingStatus` (moved from `Tick.cs`) with the new `AuctionNoCancel` = 5; `TriState`; `TradingStatusAction` and
    `TradingStatusReason` (Databento's numbers); `StatisticFlags`.
  - The 64-byte container `Tick` with `As<TRecord>()`.
  - `StatisticHeader` (48 bytes: `TickHeader`, `TradingDate`, `StatisticFlags`, `IsDeleted`), which every statistic's record
    contains, then its own fields from @48: 27 records, `OpeningPriceUpdate` to `VenueSpecificPriceUpdate`, with
    `PriceLimitUpdate { Ticks, Side }`.
  - The status records, a `TickHeader` then their own fields: `TradingStatusUpdate` (TradingStatus, IsTrading, IsQuoting,
    action, reason, and `IsSameStatus`), `ImpliedMatchingStatusUpdate`, `ShortSaleStatusUpdate`, `TradingSessionChangeUpdate`.
  - `Statistic`, `Tick.SizeOf` (unused) and `Tick.AsTradingStatusUpdate` are deleted.
- `Data/Tick.cs`:
  - `TickType.TradingStatus` (20) is renamed `GenericTick`, and `Settlement` (7) is retired.
  - `Statistics` (21) and 101–128 are gone, and so are `IsTick` and `IsStatistic`.
  - `TickHeader`'s reserved byte @2 is `GenericTickType`, and `TickHeader.NewGenericTick` builds a generic tick's header with
    its three times and venue.
  - A status record written before reads as GenericTick/TradingStatus, its new fields Unknown and None, so no file is
    rewritten.
- `Data/Instrument.cs`:
  - `AssetClass` is new (CME tag 462 numbers): `FutureDefinition.AssetClass` @25 and `OptionDefinition.AssetClass` @27, in
    reserved bytes.
  - `InstrumentHeader.IsImpliedMatching` @67, in the reserved byte; `StockHeader.IsShortSaleAllowed` @168 (169 bytes).
  - `StatisticEvent`, `StatisticChanged` and `OnStatistic` became `GenericTickEvent`, `GenericTickChanged` and
    `OnGenericTick`. `Instrument.OnTradingStatusUpdate` is now private and called from it.
- `Data/TickHistory.cs`, `TickQueue.cs`, `OwnOrderFilter.cs` and `Simulator/DataSimulator.cs`: `IsTick()` became
  `== TickType.GenericTick`.
- `Provider/InstrumentFeed.cs` and the simulator's `ReleaseToServer`: one constant case each, no guard case.
- `Provider/Server.cs`: `OnStatistic` became `OnGenericTick`: one header lookup, then a switch. A status moves the status and
  a close ends the session (now just before the tick is published, was just after); a `PriceLimitUpdate` moves its side of
  the band (`OnPriceLimitUpdate`, new); implied matching and the short-sale status move their header field.
- `Provider/RiskLayer.cs` `MaySend`: `AuctionNoCancel` allows a create only. `Widget/LadderWidget.axaml.cs`: it shows amber.
- `Simulator/ServerSimulator.cs`:
  - `OnTick`: a recorded status drives the session, and every other generic tick goes to the clients.
  - `InstrumentSimulator` keeps the last status record whole (`TradingStatus` reads it), forwards a recorded one as recorded
    (its three times) when `IsSameStatus` says it is new, and clears the book only when the status becomes Closed.
- `Testing/Strategy.cs`: subscribes to `GenericTickChanged` and prints settlements.
- Behaviour changes:
  - A replayed status reaches the server at its recorded NIC time plus the latency; it used to skip the recorded
    exchange-to-NIC delay.
  - A replayed status whose action or reason changes under the same `TradingStatus` is now published.
  - On a close, the session's end (message-efficiency day, fills count) runs before the status is published.
- Breaks:
  - The Databento codebase: `StatusHistory.cs:54` names `TickType.TradingStatus`, which must become `GenericTick`.
  - Every backtest of a CME product folder: the file search throws on the old `.TradingStatus.Tick.zstd` names (75,449 on
    Z:). They come back as `.GenericTick` from the Databento migration, with no live rename. No backtests are run until then
    (the user, 2026-12-09).
  - The C++ server's Settlement (TickType 7) must become a `SettlementUpdate` in the same deploy as L18, with the header's
    @67 and the band (handoff P73). Its status messages read unchanged if bytes 33–63 are zero. AssetClass from tag 462 is
    P74 and is not lockstep.
- Docs: Spec.md "Generic ticks" (was "Exchange statistics"), "Asset class", the header layout and the `MaySend` table;
  Simulator/spec.txt; handoff P73, P74, L18.
- Lines: net +396 in code, counted per edit (git cannot separate this change from the earlier uncommitted statistics
  work in the same files): `GenericTick.cs` +512 (about 60 of them moved from `Tick.cs`), `Tick.cs` −141, `Instrument.cs`
  +19, `Server.cs` +12, `ServerSimulator.cs` −1, `InstrumentFeed.cs` −7, `RiskLayer.cs` +2. The increase is the user's
  decision of one record per type: 31 records of about 10 lines each, their shared part in `StatisticHeader`.
- Verified: Data, Provider, Simulator, Widget, Mirror, Workspace, Logging, Chart, Calendar and Debug build; Strategy and
  Testing fail only on unrelated unfinished Strategy edits. In a scratch harness every `GenericTickType` has its 64-byte
  record at the designed offsets, each reads back through `Tick.As` and prints as JSON, `IsSameStatus` and `MaySend` give the
  designed answers, and ES Dec-26's real status file, renamed, read as 2,565 GenericTick/TradingStatus records with bytes
  33–63 zero. Not run in a backtest.

---

## 2026-12-08 — Instrument lookups belong to the strategy: `Strategy.GetFuture`, `GetFutureChain`, `GetSpread`

- `Strategy/Strategy.cs`: the three lookups and `GetFutureHeaderIds` move here from `Scenario`. They are public, get the
  instrument on the strategy's own `Client`, and no longer take a `client` (nor fall back to `Clients[0]`).
  `AddProductSearch` stays on `Scenario`.
- Callers: `Testing/Scenario.cs` (12 calls), `Strategy/Program.cs` (3) and the templates call them on their strategy.
- Fixed with it: `Scenario.AddProductSearch` returns in realtime instead of throwing (live, the server already holds the
  catalog), so `GetFutureChain` and `GetSpread` work live; before, only `GetFuture` checked the mode. `GetSpread` no longer
  prints every header's instrument type.
- Breaks every repo outside HFT that calls `Scenario.GetFuture`, `GetFutureChain` or `GetSpread`: each call moves to its
  strategy and drops `client:`.

---

## 2026-12-08 — Exchange statistics: one Statistic record for every statistic; the daily price band on the header

Superseded the same day by "Generic ticks replace the Statistic record" (above): the `Statistic` record, the `TickType`
numbers 21 and 101–128 and `<contract>.Statistics.Tick.zstd` below never shipped. The price band stands as written.

- `Data/Tick.cs`:
  - `Settlement` became `Statistic` (64 B): `Price` @32 as before, `Quantity` @40, `TradingDate` @48, `StatisticFlags` @56,
    `IsDeleted` @57, and a constructor like `TradingStatusUpdate`'s for the Databento converter.
  - `TickType` gains `Statistics` (21, a file kind) and the statistics `OpeningPrice` 101 to `VenueSpecificPrice` 128
    (100 + Databento's `StatType`; Settlement stays 7).
  - `IsStatistic` is new, and `IsTick` is TradingStatus or a statistic.
  - `StatisticFlags` is new. The unused `Tick.AsSettlement` is deleted.
- `Data/Instrument.cs`:
  - `InstrumentHeader` gains `UpperTicksBound` @68 and `LowerTicksBound` @72, which start unbounded (`int.MaxValue` and
    `int.MinValue`).
  - `TradingStatusTimestamp`, `TickSize`, `InverseTickSize` and the three fees move down 4 bytes. The header stays 128 B.
  - `InstrumentHeader.RoundToTicks` is new.
  - `SettlementEvent`, `SettlementChanged` and `OnSettlement` became `StatisticEvent`, `StatisticChanged` and `OnStatistic`.
- `Data/TickHistory.cs`: `WriteTick` and `ReadTick` accept any `IsTick` record.
- `Provider/InstrumentFeed.cs`: one case for every statistic, after the constant cases.
- `Provider/Server.cs`: `OnStatistic` moves a side of the band on a price limit (a deleted limit unbounds it), then forwards.
- `Simulator/ServerSimulator.cs`: replays every statistic as the settlement was, into `Server.OnStatistic`.
- `Testing/Strategy.cs`: subscribes to `StatisticChanged` and still prints settlements only.
- Why: the user wants the settlement price and the other statistics downloaded. Databento downloads options and stocks next.
  Status and statistics go in one file per contract, and the user asked for the daily price band on the header. See Spec.md
  "Exchange statistics".
- Breaks:
  - The header layout. Every C# process, the C++ server and every desk deploy together, on fresh shared memory (handoff
    P73 and L18). The Mirror's layout hash does not catch it, since no size changed.
  - The Databento side has to write `Statistic` records into `.Statistics.Tick.zstd` and rename the existing
    `.TradingStatus.Tick.zstd` files.
- Hot path: `InstrumentFeed.OnInstrumentData` keeps its book and trade cases as a jump table. A statistic costs one range
  compare and allocates nothing. `Server.OnStatistic` is one header write and the ring write.
- Lines: +122 −52 in code. Most of the increase is the 28 new `TickType` values and `StatisticFlags`.
- Verified:
  - Data, Provider, Simulator, Mirror, Widget and Workspace build.
  - Strategy (so Testing and Logging too) stops on the user's unfinished edits: `Algo.cs` 24-25, `CMECoreGroupScenario.cs`
    59 and `Program.cs` 24.
  - Not run in a backtest.

## 2026-12-08 — Calendar v4: five typed rings published by Calendar.exe, read by strategies on the clock thread

- `Calendar/` (new project, in `HFT.slnx`):
  - `CalendarEvent.cs`: the 88-byte `CalendarEventHeader` (`IsCancelled`, `Timestamp`, `NicTimestamp`, `Name`),
    `ICalendarEvent<TEvent>`, `IsSameVersion`, `Bitset64<TEnum>`, `ICalendarEventFilter<TEvent>` and the handler delegate.
  - The event types and their sources:
    - `Economic.cs`: `EconomicEvent` (108 B, with `Previous` and `Forecast`) and `ForexFactory`.
    - `Agriculture.cs`: `ReportEvent` (104 B, 18 NASS reports with their commodities) and `Nass`.
    - `Holiday.cs`: `HolidayEvent` (104 B, per product group) and `CmeTradingSchedules`, with names from Nager.Date.
    - `Contract.cs`: `ContractEvent` (96 B, by `InstrumentId`) and `ContractEventSource`.
    - `Weather.cs`: `WeatherEvent` (112 B) and `WeatherEventSource`, a fixed timetable.
  - `CalendarEventFiles.cs`: per-type day files under `<server>/CalendarEvents/<type>/`, appended only. A torn last line is
    skipped, then cut.
  - `CalendarSource.cs`: downloads when due, stamps `NicTimestamp`, cancels what a download's span no longer lists, files
    the changes, and alerts once per streak of failures.
  - `CalendarRings.cs`: the five rings, opened by name.
  - `CalendarPublisher.cs`: `CalendarEventWriter<TEvent>` and the publisher, the same live and in a backtest. Each version
    goes out a week ahead or when first seen; downloads run only on a realtime clock.
  - `CalendarFeed.cs`: `CalendarEventReader<TEvent>` (in order, counts laps) and the per-type feeds with `Subscribe`.
  - `Program.cs`: `Calendar <ServerName>`.
- `Provider/Context.cs`: the `<server>/CalendarEvents` array and its writer and path helpers are removed. `NewSharedArray`
  is public, so the rings register for the Mirror.
- Deleted:
  - `Data/CalendarEvent.cs`, `Provider/CalendarEventFiles.cs` and `Logging/ForexFactoryCalendar.cs`;
  - the LoggingServer's calendar thread (`Start` is `Listen` again).
- `Simulator/ServerSimulator.cs`: in Simulation mode, after Init, it clears the rings and runs a `CalendarPublisher`. The
  midnight window rewrite is removed.
- `Strategy/Scenario.cs`: `CalendarFeed`, built before the strategies so they can subscribe in their constructors.
- `Mirror/Program.cs` (RunLocal) and `Mirror/MirrorRunner.cs` (RunRemote): both open the rings right after the server's
  context.
- `Widget/CalendarWidget`: it reads the five rings by scanning slots, and keeps each event's latest version. New Details
  and Updated (UTC) columns.
- Calendar references added in Simulator, Strategy, Widget, Mirror and Phone (`GlobalPropertiesToRemove`).
- Why: the 2026-12-07 version filed and windowed a single 128-byte row, wrote it from the LoggingServer (Logging is for
  logging only), had no USDA, CME holiday or weather source, and hid forecasts and when a version became known. The user
  asked for typed events with bitsets (a report covers several commodities), Speech covering press conferences, weather
  without commodities (the strategy decides by month), and the calendar across the Mirror. See Spec.md "Calendar".
- Holiday rule, changed from the agreed "a break shape seen fewer than 10 times; span = all schedules' intersection" after
  testing on the 187 real schedules:
  - Like breaks are counted within 6 weeks each side, and a break is unusual below a third of the weeks. A fixed count
    missed ES's Monday holidays (11 in 2.4 years) and flagged the crypto, Bloomberg and Black Sea wheat regular breaks after
    their hours changed.
  - Lengths within an hour are alike, so daylight-saving weekends are not flagged.
  - The span is taken only from schedules running now. Ended schedules had emptied it.
  - Nationwide names come before state ones: Presidents Day showed as Lincoln's Birthday.
- Breaks:
  - The Mirror layout hash changes (the array removed, five rings added). Both Mirror ends and the phone deploy together.
  - Array ids after `InstrumentHeaderIdByInstrumentId` go back to before 2026-12-07.
  - Live needs `Calendar <ServerName>` started after the server, and nothing on the box starts it yet (handoff C38, L17).
  - A widget layout saved with Corporate or Index falls back to its defaults.
- Hot path: none. Strategies read the rings once a minute on the clock thread, through a TickTocker. Nothing allocates
  after the subscriptions, and nothing runs on a strategy thread.
- Lines: −842 in existing files, +172 in existing files, +1,652 in `Calendar/`. The increase is three new sources
  (NASS, CME holidays, weather), five typed rings and a standalone process.
- Verified:
  - A scratch harness on the real NASS calendar, the 187 CME schedules and one live Forex Factory download passed 26 of 26
    checks (Spec.md "Calendar", Verified). ES and ZC list exactly CME's US holidays, 2025-12 to 2028-04.
  - Calendar, Provider, Simulator, Mirror, Widget and Workspace build.
  - Strategy does not build, because of a concurrent, unfinished edit:
    - the untracked `Strategy/CoreGroupScenario.cs` and `Testing/Scenario.cs` override the removed `Scenario.ClientName`;
    - `Strategy/Program.cs` lacks the new `clientDirectoryPath` argument of `Strategy`'s constructor.
  - So Logging, Testing and Build were not compiled. Logging's part of this change only deletes code, and no reference to
    anything removed is left.
  - Not run:
    - Calendar.exe against a live server.
    - The Mirror end to end.
    - The widget in a GUI.
    - The Phone build (NETSDK1147: the wasm-tools-net10 workload is missing under SDK 11.0.100).

## 2026-12-07 — Calendar: economic, holiday, corporate, index and contract events, filed per server and windowed for strategies

- `Data/CalendarEvent.cs` (new) — `CalendarEvent` (80 B) heading `EconomicEvent`, `HolidayEvent`, `CorporateEvent`,
  `IndexEvent` and `ContractEvent`, with their sub-type enums; `CalendarEvent128`, the 128-byte row with typed views,
  `ToLine`/`FromLine` and the identity (`IsSameEvent`); `ContractEvent.AddContractEvents` (a future's dates, plus FrontMonthRoll
  and TickSizeChange from a catalog schedule); `ICalendarEventFilter`; and `CalendarEvents`, the window with
  `TryGetNext<TFilter>` and `WriteWindow`.
- `Provider/Context.cs` — the `<server>/CalendarEvents` shared array (1,024 × 128 B), right after
  `InstrumentHeaderIdByInstrumentId`; `GetCalendarEventsFilePath` and `GetCalendarEventsDirectoryPath`;
  `ServerContext.NewCalendarEventsWriter()`.
- `Provider/CalendarEventFiles.cs` (new) — appends only new or changed records, one line each, to
  `<server>/CalendarEvents/<type>/<yyyy-MM-dd>.calendarevent`. On reading, the last line for an event wins.
- `Logging/ForexFactoryCalendar.cs` (new) — the weekly export, mapped to `EconomicEvent`s. `Logging/LoggingServer.cs`: live
  only, a calendar thread at startup and every whole hour.
- `Simulator/ServerSimulator.cs` — in a backtest, at the clock's start: files the allocated futures' dates, including the
  schedule's, and loads the run's days once. At each simulated midnight it rewrites the window as a copy only.
- `Data/Currency.cs` — `CNY = 18` and `All = 255`. `Data/Instrument.cs` — the flat-by decision moved onto
  `FutureDefinition.FlatByTimestamp`, and `Future`'s forwards to it (no change in behaviour).
- Widgets:
  - `Widget/CalendarWidget` (new), registered in `Widgets.NewWidget`, the Workspace's Widgets menu and the phone's picker.
  - `WidgetMenus.NewFilterMenuItem` moved out of `AuditTrailWidget`, which now calls it too.
- Why: the user wants a warning before news, holidays and contract dates, so that algos can pause. See Spec.md "Calendar".
- Breaks: the new array changes the Mirror layout hash, so both Mirror ends and the phone redeploy together. C#-only: the C++
  server neither creates nor writes it (cpp_alignment_report_2026-10-12.md §8). Array ids after
  `InstrumentHeaderIdByInstrumentId` shift by one.
- Hot path: none. The calendar is cold. The simulator's midnight rewrite copies rows and does not allocate. `TryGetNext`
  does not allocate.
- Verified:
  - The solution builds.
  - A scratch harness ran on a Simulation server: the live pass with the feed served locally, the backtest path through
    `Clock.Start`, and `TryGetNext` with struct filters (see Spec.md "Calendar", Verified).
  - Not built: the Phone project, which is not in `HFT.slnx`. The widget has not been opened in a GUI.

## 2026-12-07 — Position orders: a GUI tells a strategy's algo to trade its position to a size

- `Execution/Order.cs` — `OrderType.PositionOrderTarget = 19`, `PositionOrderState = 20`; `PositionOrderType { Pegged = 0 }`,
  `ReferencePriceType { Best = 0, Mid = 1 }`; the two 64-byte rows, both carrying an `OrderHeader` (template id, `Seq`) and an
  `OrderStateStatus`. `PositionOrderTarget` owns `IsValid`, `IsConfirmedBy`, `IsReached`, `NewPositionOrderState` and
  `NewTargets` (the pegged, creeping ladder). `Target` moved here from `Provider/Position.cs`, unchanged, so `Execution` can
  build a ladder.
- `Socket/SharedArray.cs` — `SharedArrayEntry<T>.TryCopy(out T)`: the existing non-waiting copy, public and typed.
- `Provider/Context.cs` — `<server>/PositionOrderTargets` (server writes) and `PositionOrderStates` (algo writes), right after
  `OrderTargets`, one row per position; `GetPositionOrderTarget/State(strategyId, instrumentId)`; both reset at `AllocatePosition`.
- `Provider/Server.cs` — `ReadExecution` case and `OnPositionOrderTarget`: drop when not `IsValid`, number (`Seq` + 1), stamp,
  write the row, write it on record. `Provider/Client.cs` (`ManualClient.OnPositionOrderTarget`; the strategy's read switch
  ignores the record), `Provider/RemoteClient.cs`, `Mirror/LocalMirror.cs` (a remote desk's pass-through),
  `Logging/LoggingServer.cs` (audit).
- `Strategy/Algo.cs` — `Target`/`TryTarget` check the row's sequence first. A working target replaces the strategy's targets
  with its ladder, sent best effort; the state row is written on a change of revision or status. The old body is `TargetCore`,
  unchanged.
- `Widget/SendOrderWidget` — the Create/Amend mode became `SendOrderMode` (Create, Amend, Position), and a switch made in code
  now notifies `SelectedTabIndex` too. New Position tab (strategy workspaces only): target, per level, ticks from, creep,
  reference, a status line, and Exit Position, Send Target and Cancel Target. `SetCreateOrder` became
  `SetInstrument(instrument, mode, …)`. `Widget/PositionsWidget` — "Position Order…".
- Deleted: the `Proxy` project (unused; the user's call), and its line in `HFT.slnx`.
- Why: the user wants to exit or resize a strategy's position through its own algo, with risk and the algo switches still
  in force, instead of manual orders the algo cannot see. See Spec.md "Position orders". C++: P72, which must deploy with this
  build. The new arrays change the Mirror layout hash, so both Mirror ends redeploy together.
- Breaks: five sibling-repo files used `Target` from `Provider` without `using Execution;`, and fail to build until it is added:
  PRODUCTION_Equity/SecondOutright/QuoteAlgo.cs, MarketMaking/Micros/Hedge.cs, MarketMaking/Micros/Quote.cs,
  Markout/Markout/Layer.cs, Bitcoin/Claude/MbtStudy/PortLadder.cs.
- Hot path: with no target, `Target` adds one sequence read and a compare; no allocation. Not benchmarked yet.
- Verified: the solution builds with no errors and no new warnings. Not yet run: no sim has sent a target, and the GUI has not
  been opened. The ladder preview on the order widget's ladder waits on the user's decision on a shared ladder-row builder.

## 2026-12-07 — Leg trades, and one rule for every print in live and backtests

- `Data/Tick.cs` — `AggressorSide.LegBuy = 6`, `LegSell = 7`: an aggressor in another book whose implied match took
  displayed asks (bids) here. `AggressorSides.TryGetTakenSide` is the one owner of which prints move a book (`Buy`/`LegBuy`
  the asks, `Sell`/`LegSell` the bids); `IsSeller` says which array a print rides; `GetSign` is unchanged (0 for legs).
  `Order.AggressorSide` and `Order.NewTrade` read and build a print's byte 0.
- `Data/MarketByPrice.cs` — `OnTrade` asks `TryGetTakenSide`, so a leg print takes its lots at once instead of waiting for
  the update.
- `Simulator/ServerSimulator.cs` — pass 1 handles one kind at a time in live's order (outright, implied, leg per side), each its
  own `Trade`; `OnPrint` is the one step for a print at one price, shared with replayed `Trade` files (which before dropped
  implied prints); traded-price bookkeeping counts only prints that took lots.
- `Data/OwnOrderFilter.cs` — a resting order's fills are shared with prints that took its side (`EventPrint.TakenSide`);
  aggressive orders match by `GetSign`.
- Why: backtests filled our simulated orders on implied lots and left leg lots in the book until the update. The rule (Spec.md
  "Implied trades", per trade entry, auction per entry, unknown orders kept and counted) is agreed by this session, the CME
  session and the Databento session; the converter and CME's BookBuilder apply it. Files written before it hold only
  `Buy` (bid array), `Sell` (ask array) and `None` (counted on YM/RTY/NQ/NKD/EMD for 2025-11-25), and every changed path
  treats those three exactly as before. A whole-sim before/after replay could not show it: the Testing strategy's fills
  differ between two runs of the same old code (from about 00:05 on that day). The converter's staging ZL file (values
  4-7) replays without error, and every maker fill is a print or a logged cross, none implied. C++: P71.
- Hot path: no allocation; `TryGetTakenSide` is two compares where `OnTrade` had one sign test. Not benchmarked.
- Open: the overflow wait (the user's), the recorded-day acceptance test, ZL's match algorithm K.

## 2026-12-07 — Market by price from orders: no wrap at the ends of the int range

- `Data/MarketByPriceFromOrders.cs` — `PriceLevelsByTicks.GetBaseTicks` centres the array in 64-bit and clamps it inside the
  int range (`Clear`, `TryAdd`); `TryAdd` and `GetQuantity` take the offset in 64-bit; `Fill` and `Refill` keep the window's
  far edge in 64-bit and clamp `Refill`'s start.
- Why: a price near `int.MinValue` or `int.MaxValue` wrapped the offset into the wrong slot and made the `Fill`/`Refill` walk
  endless, so `EndSnapshot` hung. Found by the C++ session (§29). Ordinary prices are unchanged (checked in scratch). See
  Spec.md "Market by price from orders". C++: P70.
- Hot path: no allocation; a 64-bit subtract and compare where a 32-bit one was. Not benchmarked.

## 2026-12-07 — The book counts the ticks it refuses

- `Data/MarketByPrice.cs` — `MarketByPrice64.RefusedTickCount` (`int`, after `NicTimestamp`; the struct grows 4 bytes);
  `TryStamp(in TickHeader)` refuses and counts an older tick or stamps the three times, shared by `TrySet` and
  `TrySetAsDeltas` (their copied stamping lines are gone). `TrySetAsDeltas` checks for a snapshot before the time.
- Why: a refused tick was silent, and a refused removal left a dead level that later showed as a crossed book. The ILink
  session traced every CME refusal to our own builder's stamps (fixed there); the count makes any future one visible.
  See Spec.md "Refused ticks". C++: P69, bundled with the next CME production restart.
- Hot path: no allocation; the normal path does the same compare and three stores as before, the increment runs only on a
  refusal. Not benchmarked yet.

## 2026-12-07 — Implied trades take no outright level

- `Data/Tick.cs` — `AggressorSide.ImpliedBuy = 4`, `ImpliedSell = 5`; `GetSign` gives ±1 for them (the aggressor's direction).
  `Data/MarketByPrice.cs` — comment only: `OnTrade` already moves the book only for `Buy` and `Sell`.
- `Simulator/ServerSimulator.cs` — `InstrumentSimulator.OnTrade(in Trade)` fills queues for `Buy` and `Sell` only, no longer
  through `GetSign`.
- Why: on CME production implied lots took outright levels off the grain books; CME's trade message does not say a trade is
  implied. The CME server now sends one matching event as an outright `Trade` and an implied one, same exchange timestamp.
  The forecasters merge the two halves as before (same time, same sign). See Spec.md "Implied trades". C++: P68.
- Open: backtests. The simulator's market-by-order path still fills on implied prints; the Fill-record design with the
  Databento session is noted in the Spec, not approved.

## 2026-12-07 — Reduce-only algo switch

- `Execution/Order.cs` — `AlgoStatus.ReduceOnly = 2` (values now explicit); `OrderRejectedReason.PositionNotReduced = 48`,
  discarded.
- `Provider/RiskLayer.cs` — `RiskRoom` (Position, Fills, Reduce) replaces the room function's `isFillsRoom` bool; the reduce
  room (toward flat, working lots counted) is checked first for an algo order under a reduce-only switch and clipped to by
  `TryClipToRiskLimit`. A client applies either switch to its strategy's position, the server only the master to the firm's.
- `Provider/Context.cs` — `IsAlgoLive` renamed `CanAlgoTrade` (not Paused; ReduceOnly trades); `IsAlgoReduceOnly`.
  `Position.IsAlgoLive` renamed `CanAlgoTrade`.
- `Provider/Server.cs` — a switch to ReduceOnly cancels the algo orders it governs, as a Pause does.
- `Widget/PositionsWidget` — ⬇ Reduce Only All Algos beside ▶ and ⏸; a row's menu offers every status it is not in.
- Why: a risk switch that lets an algo get out but never in. See Spec.md "Algo stop". C++: P67.
- Rename: the switch's off value `AlgoStatus.Paused` is `Stopped` (value 0 kept) and `AlgoIsPaused` is `AlgoIsStopped` (46
  kept), so "paused" is free for an algo's own gates. Position files and audit lines store the status by name: the new
  `AlgoStatusJsonConverter` reads the old "Paused" as Stopped, so older files and the unported C++ server still load. The
  Positions widget shows ⏹ Stop for ⏸ Pause. QueueConveyor's one use renamed on disk (it builds against Staging).
  Not updated: the risk-desk guides (`Publish/RiskDesk/Guide`), whose text and screenshots show ⏸ Pause.

## 2026-12-06 — Market by price from orders: Reset and a snapshot in parts

- `Data/MarketByPriceFromOrders.cs`:
  - `Reset` (public; it was the private `Invalidate`) empties the book and marks it not valid until the next snapshot. The
    live feed handler calls it on a packet gap, a channel reset, or a failed check against CME's 10-level book.
  - `BeginSnapshot`, `AddSnapshotOrders` and `EndSnapshot` load a snapshot sent in parts, as CME's order-book snapshot
    feed sends it. The one-message snapshot is now those three calls.
- Why: the live MDP3 path needs both; the CME server's feed handler drives them.
- Behaviour change: none for one-message snapshots (0 different books on NKD and EMD, 2025-11-24 and 25).
- C++: P66 updated. Tested: builds; the fuzz test passed; the snapshot in parts equals the one-message snapshot; the
  `Reset` and spoiled-snapshot checks passed. See Spec.md "Market by price from orders".

## 2026-12-06 — Market by price from orders

- `Data/MarketByPriceFromOrders.cs` (new):
  - `MarketByPriceFromOrders` turns MBO messages into a `MarketByPrice64`.
  - `PriceLevelsByTicks` holds each side's full depth.
  - `IPriceLevelChanged` and `NoPriceLevelChanged` let a caller hear every level written.
  - Refills the window from full depth when the best level empties.
  - Not valid, with the book emptied, on a feed it cannot apply.
- `Simulator/ServerSimulator.cs` — `InstrumentSimulator` uses it, through a struct receiver, for the recorded book and for
  full-depth quantities; it throws on a corrupt recorded feed.
- `Data/MarketByOrder.cs` — `MarketByPriceByOrder` and `SideByPriceByOrder` are deleted. `Data/MarketByOrderBookTest.cs`
  checks the new class instead.
- Why: the old path forwarded only changed levels, so after the best level emptied the levels the 64-tick window newly
  reached were missing (EMD 2025-11-24: best level wrong 71 times, best ten 65,779); and live needs a hot-path converter. See
  Spec.md "Market by price from orders".
- Behaviour change: simulated books (and what clients see) now hold those levels.
- C++: P66. Tested: builds; 0 wrong books on 2.9M real messages; the fuzz test passed; a one-day replay ran clean.

## 2026-12-05 — Tick rules 17 and 18; every CME match algorithm

- `Data/Instrument.cs` — `TickRuleType` gains `Rule17` (ES options) and `Rule18` (NQ options).
- `Data/InstrumentDetails.cs` — `MatchType` gains `ThresholdProRata` ('O', grain and rates options), `FifoTopLmm` ('S'),
  `ProRata` ('C') and `InstitutionalPrioritization` ('V'), appended, so every tag 1142 value on CME's "Supported Matching
  Algorithms" page has a member.
- Why: the Databento session found them in the raw definitions of 2026-11-24 (tick rules 1-4 and 13-18; match algorithms F,
  K, Q, O, T, S, A, C); an unknown rule would be an undefined enum value, and an unknown algorithm would read Unknown.
- Tested: builds.

## 2026-12-05 — Variable tick bands in every header row

- `Data/Instrument.cs`:
  - New `TickBand` (`FromTicks`, `StepTicks`, 8 B) and `TickBands` (8 bands, 64 B, `GetStepTicks`, `FromBands`).
  - `InstrumentHeader256.TickBands` @192 of every row.
  - `Instrument.GetStepTicks(priceTicks)`.
- `Data/InstrumentDetails.cs`: a `TickBands` schedule entry (`InstrumentDetailTickBands`). `ApplyScheduled` writes it, and
  refuses a `TickSize` entry on an instrument with bands.
- `Widget/InstrumentHeadersWidget`: a TickBands column, in prices.
- Why: CME's variable tick rules (tag 6350) set the tradable step by price, and they change over time; see Spec.md
  "Instruments: definitions, periods, names and venues", "Tick bands".
- Hot path: `GetStepTicks` 0.48 ns on a fixed grid, 1.6 ns on three bands, no allocation.
- C++: P65. Tested: builds; a scratch program, 23 checks, all passed.

## 2026-12-05 — The Testing strategy relies on ProfitSeries

- `Testing/Strategy.cs` — its own profit series (`Profit`, `Profit By <root>`, `Profit By <symbol>`, `<symbol> Profit`), the
  1-second TickTocker that drove them and the unused `_positions` list are deleted; the library's ProfitSeries records the
  same figures. The Latency series stays.
- Why: both wrote `Series\Profit.point`, so the Testing scenario threw `Duplicate filePath` at its first `GetPosition`.
- Tested: the solution builds.

## 2026-12-05 — Instruments: definitions, periods, names and venues

- `Data/Instrument.cs`:
  - `InstrumentDefinition`, shared by catalog and header, holds `Multiplier`, `PointValue` and `TickRuleType`.
  - The header's run-time part holds `TickSize`, `InverseTickSize` and `SetTickSize`.
  - New definitions: `FutureDefinition`, `OptionDefinition`, `StockDefinition` and `PerpetualDefinition`.
  - Headers per type; `ForexHeader` and `SpreadDefinition` are gone.
  - One generic `As<T>` behind the accessors.
  - Instrument classes `Option`, `Stock`, `Index` and `Perpetual` are new. `Future` gains `Contract`,
    `LastTradeTimestamp`, `FirstPositionTimestamp` and `FlatByTimestamp`. `Spread` takes any legs.
  - `SettlementType`, `ExerciseType` and `TickRuleType` are new enums.
- `Data/Symbology.cs`:
  - `ContractPeriod` (with `PeriodType`) replaces the maturity date in names.
  - New symbologies: `OptionSymbology`, `StockSymbology`, `IndexSymbology`, `ForexSymbology` and `PerpetualSymbology`.
  - New enum `OptionType`; `InstrumentType` gains `Index` 57 and `Perpetual` 58.
- `Data/InstrumentDetails.cs`:
  - One record holding the definition structs, plus the catalog-only fields.
  - One builder, `NewInstrumentHeader256`, and `ApplyScheduled`.
  - Schedule entries for `IsFrontMonth`; `IsDerived` per entry; `DerivedFields`.
- `Data/Venue.cs` (new): `TickHeader.Venue` @1 and `OrderTarget.Venue`. `Data/Currency.cs` gains USDT, USDC, BTC and ETH.
  `Data/TickHistory.cs` reads file names from the right.
- `Provider/Context.cs`:
  - Creates every instrument type.
  - The allocation check covers every traded type and refuses inverse perpetuals.
- `Simulator/ServerSimulator.cs`:
  - Builds headers with the one builder.
  - `ApplySchedules` replaces `SetFrontMonths`.
- `Strategy/Scenario.cs`:
  - `GetFuture` and `GetFutureChain` share one lookup with a `PeriodType` filter.
  - `months` means contract months.
- Widget: the Contract, LastTradeDate, FirstPositionDate, StrikePrice and OptionType columns replace MaturityDate,
  BaseCurrency and QuoteCurrency.
- Why: one owner per fact, names that never move, every instrument type; see Spec.md "Instruments: definitions, periods,
  names and venues".
- Breaks:
  - The catalog format: the old files do not load until they are rewritten from raw (Databento).
  - Header layout: C++ P64; deploy with the Mirror and the box.
  - Names, so tick and S: files are renamed with the map.
  - Front month comes only from catalog entries.
  - `MaturityDate` → `LastTradeTimestamp` in sibling solutions.
- Tested: builds; 149 checks; NKD/EMD conversion with 0 failures; a one-day replay with identical header fields;
  132,265-record conversion.

## 2026-12-05 — Fees per contract or in basis points

- `Data/Fees.cs` — new `FeeType` (`PerContract` 0, `BasisPoints` 1) and `Fee` (`Rate`, `FeeType`, 9 bytes packed,
  `GetCost(contractValue)`); `Fees` holds three `Fee`s.
- `Data/Instrument.cs` — the header's three fees are `Fee`s at @84, @93, @102; `GetExchangeFee` returns the `Fee` by reference.
- `Execution/Order.cs` — `PositionHeader.OnFill` charges each fee on one contract's dollar value at the fill price.
- Why: forex venues and clearers charge basis points of the traded value; see Spec.md "Fees per contract or in basis points".
- Fees files change format (each fee an object); none existed yet. C++: P63. Tested: solution builds; a scratch program,
  16 checks, all passed; BenchmarkDotNet, per contract 1.99 ns vs 2.09 ns before, basis points 2.28 ns, no allocation.

## 2026-12-05 — Who started a trade: AggressorSide

- `Data/Tick.cs` — `Trade.Direction` (sbyte) becomes `Trade.AggressorSide`, an enum in the same byte: `Sell` −1, `None` 0,
  `Buy` 1, `Auction` 2, `Hidden` 3; `AggressorSides.GetSign()`.
- `Data/MarketByPrice.cs` — `OnTrade` takes levels only for a `Buy` or a `Sell`.
- `Simulator/ServerSimulator.cs` — `PublishTrade` and `FromExchangeToNicToClient_Trade` take the enum.
- Outside the repo: `PRODUCTION_Equity` (2 files), `PRODUCTION_Metals` (2 files), `Features` (1 file) sign trades through
  `GetSign`; backups in the scratchpad. `PRODUCTION_Second` not touched: it is already on the pre-2026-12-02 trade.
- Why: stocks need "no aggressor because hidden", which must not move the book; see Spec.md "Who started a trade".
- Behaviour unchanged for existing data. C++: P62. Tested: builds (library, Equity, Metals); a scratch program, 7 checks,
  all passed.

## 2026-12-05 — The future header carries the contract's own month

- `Data/Instrument.cs` — `FutureHeader` gains `ContractYear` @145 (years since 2000), `ContractMonth` @146 and
  `ContractDay` @147 (0 for a monthly contract), after `IsFrontMonth`: 148 bytes, nothing moves. First built in
  `InstrumentHeader`'s three reserved bytes and moved the same day: only a future has a contract month.
- `Data/InstrumentDetails.cs` — `ContractYear` (the full year), `ContractMonth`, `ContractDay`, 0 until the Databento
  import writes them.
- `Simulator/ServerSimulator.cs` — copies them into a future's header, beside `MaturityDate`.
- Why: the user's; CME names a contract by its contract month (tag 200), which the last trade date does not give for
  energy or SOFR. See Spec.md "The future header carries the contract's own month". Nothing reads them yet.
- C++: P61. Tested: the full solution builds; a scratch program, 5 checks, all passed (Spec.md).

## 2026-12-05 — Profit series: the position too, by contract and by root

- `Strategy/ProfitSeries.cs` — beside each contract's and root's profit series, a position series (`Position ES Dec26`,
  `Position ES`); none for the whole book. A root's position is its contracts' quantities summed each pass, not a
  running total. The pass's two repeated steps are one helper each (`AppendIfChanged`, `AppendChange`); the nested
  types are `ContractSeries` and `RootSeries`.
- Why: the user's. See Spec.md "Profit series".
- Tested: the full solution builds; the scratch program's two runs, 16 checks, all passed, with two contracts of a
  root open at once.

## 2026-12-04 — Profit series: a strategy's profit by contract, by root and in total

- `Strategy/ProfitSeries.cs` (new) — one per client: a `Point` series for each contract (`Profit ES Dec26`), each root
  (`Profit ES`) and the book (`Profit`), a point each time a value changed at its frequency (`ProfitSeries.Frequency`,
  a minute unless the scenario sets another), each a running total fed by changes so a rolled-off contract keeps what
  it made in its root's and the book's series.
- `Strategy/Strategy.cs` — `GetPosition` adds a position to its client's `ProfitSeries` the first time it is got.
- `Strategy/Scenario.cs` — `GetProfitSeries(strategy)`, one per client.
- Why: the user's; see Spec.md "Profit series".
- Behaviour: every strategy now writes these series. On the first live day each root and the book step up by what
  their current contracts have already made. Nothing for the C++ server.
- Tested: the full solution builds; a scratch program, two runs (the second a restart with a rolled contract), 12
  checks, all passed (Spec.md). Not tested: a live process, a full backtest (none can run until the catalog has
  `PointValue`).

## 2026-12-04 — Fees: a file per product, stamped on its headers, taken out of profit at each fill

- `Data/Fees.cs` (new) — the `Fees` struct: `Exchange`, `Root`, `ClearingFee`, `ExchangeMakerFee`, `ExchangeTakerFee`;
  static JSON.
- `Provider/Context.cs` — `FeesDirectoryPath`, `GetFeesFilePath` (`<server>/Fees/<exchange> <root>.fees`), and
  `ServerContext.OnInstrumentHeader` stamps the three fees on each published header from `GetFees`, which reads a
  product's file once and keeps it in `_feesByExchangeAndRoot`.
- `Data/Instrument.cs` — `InstrumentHeader.ExchangeFee` becomes `ExchangeMakerFee` @84 and `ExchangeTakerFee` @92,
  `ClearingFee` moves to @100; `Instrument.GetExchangeFee(fillType)` picks the maker's or the taker's. All fees are in
  dollars (the user's), so no rate is applied to them.
- `Execution/Order.cs` — `PositionHeader` is 128 bytes with `ExchangeFees` @64 and `ClearingFees` @72 (seven reserved
  bytes after `AlgoStatus` keep the first cache line as it was). `OnFill` takes the instrument, adds each fill's fees to
  the two totals and takes them out of `RealizedProfit`; a `Transfer` fill pays nothing.
- `Provider/Server.cs`, `Widget/TransferPositionDialog.axaml.cs` — the three callers pass the instrument.
- `Widget/PositionsWidget` — ExchangeFees and ClearingFees columns.
- Why: the header's fee fields had no source and no profit figure knew a fee. See Spec.md "Fees".
- Behaviour: profit figures are now after fees wherever a fees file exists; with no file nothing changes. A strategy
  that subtracts its own fee estimate counts fees twice.
- Breaks: the position row grows from 57 to 128 bytes (192 a row in its shared array), so the old position regions
  must be deleted while the server is stopped, and C#, C++ and every Mirror end deploy together. C++: P59, P60.
- Tested: the full solution builds; a scratch program, 13 checks, all passed (Spec.md). Not tested: a live exchange
  fill through `Server.OnFill`, a backtest (none can run until the catalog has `PointValue`), the C++ side.

## 2026-12-04 — InstrumentHeader: Currency sits with the other one-byte fields

- `Data/Instrument.cs` — `Currency` moves from after `TradingStatusTimestamp` to right after `ProductGroupId` (@8),
  followed by three reserved bytes (`_reserved[3]`, the padding idiom `LeggedHeader` uses). Every field from `Exchange`
  on moves: `Exchange` @12, `Root` @20, `TickSize` @28, `PointValue` @36, `InverseTickSize` @44, `DisplayFactor` @52,
  `InstrumentHeaderId` @60, `InstrumentId` @64, `ExchangeInstrumentId` @68, `ProductGroupRoot` @72,
  `TradingStatusTimestamp` @76, then the fees (`ExchangeMakerFee` @84, `ExchangeTakerFee` @92, `ClearingFee` @100 once
  the entry above split the exchange fee). Still 128 bytes.
- Why: the user's layout, the one-byte fields together.
- Note: the 8-byte fields are now 4 bytes off an 8-byte boundary, where the four doubles and the timestamp were on one.
- Breaks: nothing new; the header's offsets already moved in P57, and C#, C++ and every Mirror end deploy together.
- Tested: the full solution builds; the offsets above measured on the built struct; a header's JSON round trip keeps
  `Currency` and `PointValue` and holds no reserved field.

## 2026-12-04 — Risk limit requests: ask for limits, answer the ask

- `Provider/Allocate.cs` — `ControlType.RiskLimitRequest = 203`, `RiskLimitRequestState` (None 0, Requested 1,
  Approved 2, Denied 3) and the `RiskLimitRequest` struct with `NewAnswer`; `ControlRiskLimit` gains `NewRiskLimit` and
  `NewRiskLimitRequest`.
- `Provider/Context.cs` — `<server>/RiskLimitRequests`, created right after `LocalRiskLimits`, the two
  `GetRiskLimitRequest` getters, and a blank row written at position allocation.
- `Provider/Server.cs` — `OnRiskLimitRequest` on the execution channel's switch; `OnControlRiskLimit` and an approval
  share the new `SetRiskLimit`.
- `Provider/Client.cs`, `Provider/RemoteClient.cs`, `Mirror/LocalMirror.cs`, `Logging/LoggingServer.cs` — sending it
  from a GUI or a remote desk, and its audit line.
- `Widget/RiskLimitsWidget.axaml.cs` — "Request RiskLimit" under "Edit RiskLimit"; `Widget/RiskLimitRequestsWidget`
  (new) with a row ✓/✗ and ✓ All/✗ All; registered in `Widgets.cs`, the desk's Widgets menu and the phone's list.
- Why: the user's process for changing limits (see Spec.md "Risk limit requests"). No permission checks: anyone may
  request or answer, and Edit stays everywhere.
- Breaks: the new shared array moves every later array id, so the Mirror's layout hash changes and C#, C++ and every
  Mirror end deploy together (already required by P54 to P57). C++: P58.
- Tested: the full solution builds; a scratch program on the real path with two workspace windows, 19 checks, all
  passed (Spec.md). Not tested: a remote desk, the phone, the C++ side.

## 2026-12-04 — Profit is valued by PointValue; Multiplier stays the contract size

- `Data/Instrument.cs` — `InstrumentHeader.PointValue` right after `TickSize` (@32; the nine fields after it move by 8,
  the struct stays 128; `DisplayFactor` kept), and `InstrumentHeader.TickValue` derived from it (`PointValue ×
  TickSize`, not serialized). `Instrument.PointValue` is the header's, read in the `Future` constructor;
  `UsdMultiplier` renamed `UsdPointValue`, and `GetValue` goes through it. `Multiplier` is unchanged: the contract size.
- `Execution/Order.cs`, `Provider/Server.cs`, `Widget/MarkoutsWidget.axaml.cs`, `Widget/TransferPositionDialog.axaml.cs`
  — the rename (`PositionHeader.OnFill` takes `usdPointValue`).
- `Provider/Context.cs` — `AllocateInstrument` refuses a future whose `PointValue` is not positive
  (`ThrowIfPointValueIsNotValid`).
- `Data/InstrumentDetails.cs`, `Simulator/ServerSimulator.cs` — the catalog's `PointValue`, copied into the header.
  `Simulator/Program.cs` — its test ES has `PointValue = 50`.
- `Widget/InstrumentHeadersWidget` — TickValue and PointValue columns beside TickSize.
- Why: profit was price move × contract size, 100× too big for every product quoted in cents (grains, ZL, livestock) or
  in percent of face (ZN, ZB, ZF). Why the point value and not the tick value: a tick value has to be rescaled whenever
  the tick size changes; first built that way the same day and replaced before commit. See Spec.md "Profit is valued by
  PointValue".
- Breaks: every backtest refuses every future until the Databento import writes `PointValue` and the catalog is
  regenerated (its plan is in Spec.md). `PRODUCTION_Forex` (`FxMaker/HedgeLeg.cs:138`, `MonthLeg.cs:88` and `:94`) reads
  `UsdMultiplier` and stops compiling once Staging is rebuilt; it becomes `UsdPointValue`. Recommended, same numbers for
  what they trade today: the fee-in-price divisions (`fee / Multiplier`) in MicroOutright, SecondMicroOutright,
  SecondOutrightBackup, Nikkei_Testing and SecondOutright's HalfSpreadModel, and Nikkei's DailyReport cash, should use
  `PointValue`. C++: P57. C#, C++ and every Mirror end deploy together (the header's field offsets move).
- Tested: the full solution builds; the scratch check recorded in Spec.md. Not tested: a backtest (none can run until
  the catalog has `PointValue`), the C++ side.

## 2026-12-04 — Two faults found by the full test pass, fixed

- `Provider/Server.cs` — `LoadPositions()` allocates a stopped strategy's instrument with its admin reply. Without the
  reply Logging never learned the client's symbols: after a restart the strategy's fills and positions were written
  to `UnknownSymbol_<id>.fill` and `.position`, and the next startup would have failed on that name.
- `Widget/InstrumentHeadersWidget.axaml.cs` — the new Allocated column was missing from the filter table, so it could
  not be filtered; and the view is refreshed when a row's Allocated changes, so a row enters or leaves a filter on it.
- The test pass (scratch; the repo's exact code plus test hooks):
  - Regression, two days of both Equity strategies against the library as it was on 2026-12-02: one client, each
    strategy on its own client, and the real layout. All reports identical; the only files that differ are the four
    position files, by the new `"ServerName"` member alone, and the two wall-clock series. 1,654 to 1,726 ns a pass,
    about 654 KB allocated in 529 million passes, as before.
  - Restart with real files: a run killed mid-trading left Nikkei short 5 MNI and 6 MNK and SecondOutright short 1 MES
    and 1 MNQ. A new server on the same folders loaded all four from the files before any client connected (6 to 9 s
    over about 500 strategy folders on S:), with the server's nets matching. Nikkei then started alone, attached to the
    client id made for it, kept its positions and traded on; its files carry on from the last quantity; SecondOutright's
    rows stayed loaded and its files untouched.
  - A spread: getting it gives the spread and its two legs as instruments; its position gives all three positions and
    the server's rows for them.
  - Transfers: refused while the algo is Live, allowed once paused between two books that hold the position, refused
    to or from a book that only reads the instrument; after moving 4 of 10 the books read 6 and 4 and the net is unchanged.
  - A second `LoadPositions()` changes nothing; a GUI-named folder, another server's line and a line with no server
    are ignored; an unlisted symbol is named in the error after the rest are loaded.
  - On screen (workspaces opened from a backtest, screenshots saved): the Allocated column reads Instrument or Position
    per row and filters; "allocate instrument" adds a row there only; "allocate position" adds it to Positions and Risk
    Limits; a strategy's workspace lists only its own positions.
  - What is in git builds, but for `Testing/Scenario.cs` (three lines, fixed locally and never committed).
- Not tested: a live server, the C++ side, a remote desk's Mirror path for the two allocate requests.

## 2026-12-04 — A stopped strategy's position is loaded at startup too; each position line names its server

- `Logging/LoggingServer.cs` — a client's `AuditWriter` is given the server's name and writes `"ServerName":"<server>"`
  into every line of that client's position files, right after `"Symbol"`. The bytes are built once per client.
- `Provider/Server.cs` — `LoadPositions()` has a second step: every strategy folder's position files whose last line
  is not flat and names this server. The strategy's name is given a client id with no process behind it
  (`AllocateDetachedClient`), then its instrument and position are allocated. `TryGetLoadableInstrumentHeaderId` is
  the test both steps share.
- Why: a strategy's position files sit in a folder every server shares, so nothing said which server a position
  belonged to, and a stopped strategy's position could not be loaded safely. The user chose this over reading the
  server's `Clients` folder.
- What it leaves: a line from before today names no server, so that position is loaded only after its strategy has
  run once more; each loaded stopped strategy holds a client id and its socket until the server stops.
- Tested in scratch, called by hand inside a backtest: of three stopped strategies with RTY in their files, the one
  whose line named this server got a client id and its 10 lots, the one naming another server and the one naming
  none were left alone; a position line Logging wrote in that run carries the server's name.
- Not tested: the strategy later starting and attaching to that client id, a workspace opened on a strategy with no
  process, a real startup, the live server.
- Size: +76 −24 in the two code files (Server.cs +67 −18, LoggingServer.cs +9 −6).

## 2026-12-04 — The server loads every position of its own that is not flat at startup

- `Provider/Server.cs` — new `LoadPositions()`: for every file in the server's own `Positions` folder whose last line is
  not flat, the instrument is allocated, the server's own rows are made and strategy 0 is given the position. A file
  whose symbol is not listed is skipped, the rest are loaded, then the call throws naming each such symbol.
- `Provider/Context.cs` — `ServerContext.GetInstrumentHeaderIdBySymbol(symbol)` (startup lookup, -1 when not listed)
  and `Context.GetPositionsDirectoryPath(directoryPath)`, which `GetPositionFilePath` now builds on.
- Why: a position is loaded only when a client asks for it, so one whose strategy is not started was on disk and
  nowhere else. The user's rule: a server position that is not flat is always loaded at startup.
- Nothing in C# calls it (as `LoadClients` and `LoadInstruments`): a backtest's server deletes its position files at
  startup. The live server's startup must call it: P56 of `cpp_alignment_report_2026-10-12.md`.
- It loads the server's net only. A stopped strategy's own row is still not loaded.
- Tested in scratch, called by hand inside a backtest with three files written into the server's folder: 7 lots in
  an instrument nobody held a position in, a flat one, and one for an unlisted symbol. The server went from 4 position
  rows to 5, the new one with quantity 7; the flat one was not loaded; the call threw naming the unlisted symbol.
- Not tested: a real startup (headers published, then the call, then clients), the live server.
- Size: +53 −2 in the two code files.

## 2026-12-04 — `Scenario.Client` is gone; `RiskLayer.OnPosition`; the server's position rows follow the position; the GUI allocates an instrument or a position; SecondOutright on its own client

- `Strategy/Scenario.cs` — the `Client` property is deleted; the scenario's own client is `Clients[0]`. A scenario's
  Build method adds it (`Clients.Add(new AlgoClient(ClientName, ServerName))`) and its clock handler calls
  `ReadSockets()`. Changed with it: `Strategy/CoreGroupScenario.cs`, `Strategy/Program.cs`, `Proxy/Scenario.cs`,
  `Testing/Scenario.cs`.
- `Provider/RiskLayer.cs` — new `OnPosition(position, isAlgoClient)`: seeds the working-risk row from the position and,
  for an algo client only, subscribes to the instrument's status. `Provider/Client.cs` — `OnPositionAllocated` calls
  it, and `GetPosition` and `OnPositionAllocated` now sit right under `GetInstrument` and `OnInstrumentAllocated`.
- Before this (2026-12-03, same day's work): `Context.CreateInstrument` hands out the server context's `Instrument`
  for every client context (the `HasSharedInstruments` flag is gone), and only an algo client hooks the status event.
- `Provider/Context.cs`, `Provider/Server.cs` — the server's own rows for an instrument (the firm's risk limit, the
  server's position, its working risk) are made by the new `ServerContext.AllocatePosition(instrumentId)` when the
  first client takes a position in it, not when the instrument is allocated. `ServerContext.PositionIds` is strategy
  0's set. An instrument that is only read has no server position row and no server files are read for it.
- `Provider/Allocate.cs` — `AllocatePosition` gains `InstrumentHeaderId` (a remote desk's GUI sends it by header id).
- The GUI's two actions: `IManualClient.OnAllocateInstrument` (the instrument only) and `OnAllocatePosition` (the
  instrument, then the position), in `ManualClient`, `RemoteClient` and `Mirror/LocalMirror.cs`.
  `Widget/InstrumentHeadersWidget` has "Allocate Instrument" and "Allocate Position" on a row and an "Allocated" column
  ("", "Instrument", "Position", for the workspace's principal); "Create Order" needs the position.
  `WorkspaceContext.AllocateToManualClient` is `AllocatePositionToManualClient`. `Widget/TransferPositionDialog` lists
  only instruments and books that hold a position (a book that only reads the instrument has no row, and reading it
  threw).
- Tested headless for the above: the server showed 12 instruments and 4 with a position row; a GUI client's
  "allocate instrument" on a new one took it to 9 instruments and still 2 positions, the server still 4 rows; its
  "allocate position" on the same one to 3 positions and the server to 5 rows.
- Sibling solutions, edited to match (none is a git repository):
  - `PRODUCTION` — the five `Scenario.cs` (MicroOutright, Nikkei_Testing, SecondMicroOutright, SecondOutright,
    SecondOutrightBackup), three lines each. The solution had 11 compile errors before this, from 2026-12-02's
    `TradeEvent` and `Trade` change; those are not touched.
  - `PRODUCTION_Forex` — `FxMakerBuilder.cs`, two lines (`scenario.Clients[0]`).
  - `PRODUCTION_Equity` — SecondOutright runs on its own client (`scenario.NewStrategyClient("Second")`:
    `Equity_Second_Production` live, `Equity_Second_CoreGroup` in simulation). Nikkei stays on the group's client,
    so its live name `Equity_Production`, its positions and its saved statistics do not move. SecondOutright is
    still commented out in `EquityScenario`.
- Why: one name for the scenario's client; the risk layer owns what happens when a position is taken; and the two
  Equity strategies no longer share a client's positions, statistics, workspace and 64 order slots.
- Tested in scratch: an exact copy of the repo builds with 0 errors; `PRODUCTION_Forex` and `PRODUCTION_Equity` build
  with 0 errors against it and `PRODUCTION` with its 11 earlier errors only; the quick run (the order on a data-only
  instrument refused with `PositionNotAllocated`; a GUI client reads 8 instruments and holds 2 positions) passes.
- Not tested: a workspace on screen, live, the Linux AOT build.

## 2026-12-03 — One feed per process; an instrument and a position are two requests

- `Provider/InstrumentFeed.cs` (new) — the process's market data: one ring reader and one book per instrument, the list
  of clients that subscribed each, the changed-book set. The market-data functions moved here from `Client.cs`
  unchanged but for: the book is the process's (`_instruments[instrumentId]`), the trigger times go to every
  subscribed client (`StampClients`), and the fills-count reset is gone from them.
- `Provider/Client.cs` — `ReadSocket` is `ReadExecution`, the feed's two phases, `RaisePositionsChanged`.
  `OpenInstrumentDataSocket` is `SubscribeInstrumentData(instrument)`. `GetInstrument` is the instrument only.
  `GetPosition` is the position: the first time it sends `AllocatePosition`, seeds the working-risk row, subscribes
  `RiskLayer.OnTradingStatusUpdate` to the instrument's status and starts reading the CoreGroup's execution channel.
  A GUI's manual client reads what its principal reads and holds positions where it does.
- `Provider/Context.cs` — `ContextManager.InstrumentFeed`; every client context hands out the server context's
  `Instrument` (`CreateInstrument`, no flag); the new shared array `PositionIdsByClientId`, created right after
  `InstrumentIdsByClientId` (every later array id moves by one), and `PositionIds` (a position id is its instrument's id); `ServerContext.AllocateInstrument(clientId, instrumentId)` is the two instrument sets only
  and the new `AllocatePosition(clientId, instrumentId)` holds what it used to load.
- `Provider/Allocate.cs` — `AllocateType.Position = 102` and the `AllocatePosition` message.
- `Provider/Server.cs` — the admin read handles `AllocatePosition` (`OnAllocatePosition`); `OnAllocateInstrument` no
  longer makes position rows or sets the CoreGroup poll bit; a reconnecting client's poll bits come from its positions.
- `Provider/RiskLayer.cs` — `OnTradingStatusUpdate` (the close starts the fills count again); the order check tests the position
  set alone and sets `PositionNotAllocated` (`InstrumentNotAllocated` is no longer set; `AllocatePosition` allocates the
  instrument first, so a position implies it). `Execution/Order.cs` — `OrderRejectedReason.PositionNotAllocated = 7`.
- `Strategy/` — `Scenario.Clients` (public; a strategy given no client takes `Clients[0]`), `Scenario.NewClient`, `Scenario.ReadSockets`, an optional client on `GetFuture`/`GetSpread`/
  `GetFutureChain`, `Strategy(scenario, client)`, `CoreGroupScenario.NewStrategyClient`.
- `Logging/LoggingServer.cs` writes the `AllocatePosition` line; the Positions and Risk Limits widgets and
  `Mirror/Program.cs` use the position set.
- Why: two strategies in one process could not have their own client without each reading shared instruments twice,
  and every instrument a strategy merely read had a position row, a risk-limit row and a widget line. The user's
  design (Spec.md "One feed per process", "An instrument is read; a position is asked for").
- Breaks: a client built from this code waits for ever at `GetPosition` against a server that does not know
  `AllocatePosition` (the live C++ server until P55 of `cpp_alignment_report_2026-10-12.md`). The new shared array
  changes the Mirror's layout hash: both Mirror ends and the server go out together. `PRODUCTION_Equity` is unchanged
  and still runs both strategies on one client.
- Tested in scratch (the repo's files are byte-identical to the tested ones; an exact copy of the working tree builds
  with 0 errors). Two-day Equity backtests, 2026-10-01 to 10-03, both strategies, order ids removed, each pair run
  side by side:
  - One client, this change against the code before it: 6 of 6 reports and 84 of 86 client files identical (the 2 are
    the wall-clock "Run Time" series); 1,532.5 against 1,549.8 ns a pass; 653,296 against 649,168 bytes allocated in
    528,928,270 passes. 12 instrument requests, 4 position requests.
  - Each strategy on its own client, both reading ES and NQ, this change against the feed without the position
    split: identical in the same way; 1,608.5 against 1,592.9 ns a pass; 653,760 against 655,080 bytes. 14 instrument
    requests, 4 position requests: Second reads 8 instruments and holds 2 positions, Nikkei reads 6 and holds 2.
    Both clients got 28,072,959 ES and 47,930,181 NQ callbacks on one shared `Instrument`.
  - An order from the Nikkei client on ES, which it only reads: refused by its own risk layer with
    `PositionNotAllocated`. A GUI client on the Second strategy: reads 8 instruments, holds 2 positions.
  - The fills-count reset through the status event (before the split): 24 Closed messages, each followed by one
    reset per subscribed client, the counts equal to the server's.
- Not tested: the GUI widgets on screen, a live server, the Linux AOT build, a spread's position, BenchmarkDotNet on
  the order check's extra row read.
- Size: +480 −213 in code (137 of the lines moved between files).

## 2026-12-03 — A strategy's book starts exactly at the server's

- `Provider/Server.cs` — `OnMarketByPrice` and `OnTrade` write the instrument's ring message inside the book row's lock
  (before: after the lock was released). `OnMarketByPrice` returns at once for a message that is not a book message
  (before: it fell through and did nothing).
- `Provider/Client.cs` — `OpenInstrumentDataSocket` empties the ring, copies the server's book, and reads the ring once
  more; if a message arrived it does all three again.
- Why: a change the server made between the client's last empty ring read and its copy of the book was in the copy and
  still unread on the ring, so the client applied it twice, and nothing put its book right before a restart. The
  book's older-than-the-book check dropped every such message but the newest and any sharing its exchange time
  (Spec.md "A strategy's book starts exactly at the server's").
- Where it could happen: live only, at a strategy's start and at each roll. Never in a backtest (one thread).
- Tested in scratch, against the real book, row lock and ring:
  - The arithmetic: bid 10, the server takes it to 15, a copy taken after that plus the unread +5 gives 20; after the
    level is deleted the client keeps 5 lots in one level the server does not have.
  - Two threads, a server at about 3 million updates a second (far above a real feed) and 20,000 seedings per case:
    old server and old client 18,696 wrong books; old server and new client 6,142; new server and old client 16,775;
    new server and new client 0.
  - BenchmarkDotNet, one book update with its ring write (5 launches of 12 iterations): write after the lock 22.35 ns
    (deviation 1.71), write inside the lock 19.52 ns (deviation 2.29); 0 bytes allocated either way. Not slower.
  - A two-day Equity backtest (2026-10-01 to 10-03, both strategies) on the library before and after, side by side:
    all 6 reports and 84 of 86 client files identical with order ids removed; the other 2 are the wall-clock
    "Run Time" series.
- Not tested: a live server. The live CME server is the C++ one, so the server's half is missing there until P54 of
  `cpp_alignment_report_2026-10-12.md` is ported; with the client's half alone the fault is rarer, not gone.
- Size: +13 −11 in the two code files.

## 2026-12-02 — Telegram: each server has its own alert chat, read from its Telegram folder

- `Tools/Telegram.cs` — `TelegramConfig` is `{ ApiToken, ChatId }`, one destination. `new Telegram(configFilePath)`
  reads it; the static load of `S:\Telegram.json`, `Telegram.AlertChatId` and `Telegram.NotificationChatId` are gone.
  An empty `ApiToken` or `ChatId` throws, naming the file.
- `Provider/Context.cs` — new `GetTelegramFilePath(directoryPath, channelName)`:
  `<directoryPath>/Telegram/<channelName>.telegramconfig`.
- `Logging/LoggingServer.cs` — `Alerts` is built from the server's `Telegram/Alert.telegramconfig`. Without the file a
  Realtime Logging throws at startup; a Simulation one runs with `Alerts` null (one log line at startup; alerts still
  go to their `.alert` files).
- `Tools/Telegram.example.json` is deleted; no template is kept in the repo.
- Why: every server, Realtime or Simulation, sent to one chat. Now each server names its own, and a simulation sends
  nothing unless given a file. The user's design; a strategy's own file and a Notification channel are for later
  (Spec.md "Telegram: one config file per destination").
- Breaks until the file exists: a Realtime server with no `Telegram/Alert.telegramconfig` has no Logging (it throws at
  startup). Created on the CME box 2026-12-02 for `CME_NewRelease` and `CME_Production`, both with the production
  alert chat; every other Realtime server, a test one on a desk PC included, needs its own before the new Logging runs.
- Tested in a scratch build of these files, the real Logging with a harness writing one alert as an alert manager
  does: Realtime with no file, a file that is not JSON and a file in the old shape each refuse to start; Simulation
  with an empty token refuses to start; Simulation with no file runs and writes the alert to file only; a fake bot's
  failed send is logged (401); one test message each to the non-production and the Production alert chat, 0 failed
  sends. Not tested: the Linux AOT build on the box, and a real `AlertManager` inside a strategy.
- Size: +29 −31 in the three code files.

## 2026-12-02 — A trade moves the book: one Trade with levels, applied by the server and by each client

- `Data/Tick.cs` — `Trade` is `[ TickHeader | Direction | LevelsCount | levels ]`: one matching event in one packet,
  one level per price (`SizeOf`, `SizeOfDelta`, `LevelsAsSpan`). The one-price 64-byte Trade, `Tick.AsTrade` and its
  `SizeOf` case are gone; `IsTick` no longer names Trade.
- `Data/MarketByPrice.cs` — new `MarketByPrice64.OnTrade(in trade, src, deltaSpan)`: the traded prices the book holds,
  less the traded lots, as one book message applied with `TrySetAsDeltas`.
- `Provider/Server.cs` — `OnTrade(in Trade, src)` applies the trade to the server's book under the row's lock and
  broadcasts only the trade. `Provider/Client.cs` — `OnTrade` raises `TradeChanged`, applies the same trade to the
  client's own book and marks it changed. `Data/Instrument.cs` — `TradeEvent` and `OnTrade` carry the message's bytes.
- `Data/TickHistory.cs`, `Data/TickQueue.cs` — `WriteTrade` / `ReadTrade`, `DeltaTrade` / `RestoreTrade` over the
  levels, a Trade branch in `MoveNext` and in the file queue's fill. `TickMergeKey`: the merge puts a trade first at one
  exchange time.
- `Simulator/ServerSimulator.cs`, `Simulator/OrderManager.cs`, `Simulator/DataSimulator.cs`, `Simulator/Program.cs` —
  one Trade per aggressor per recorded message (`AddTradeLevel`, `PublishTrade`), printed lots, `StateTraded`,
  `_isPickingOff` renamed `_isTradeOpen`, a Trade-file trade through `OnTrade(in Trade, src)`, `OrderManager.OnTrade`
  takes a header and a `Level`; the dead `OrderManager.ServerSimlator` is deleted. `TryPeekNext` uses the merge's key.
  The opened files are sorted by path.
- `Data/Program.cs` — the one-price Trade tools are deleted (the Trade branch of `Pipe`, the trade half of `Write`,
  `ReadTrades`, `Merge`).
- Why: a strategy saw a traded level change a median 11.6 µs after the trade (NQ 2025-11-25); it now sees it with the
  trade. The user's design (2026-12-02): the server publishes only the trade and each client applies it itself.
- Fixed on the way: a backtest opened its files in an order that changed from run to run (a hash map keyed by path), so
  the Trade-file route gave 159,236 or 159,486 lots from the same files; the files are now sorted and the look-ahead
  follows the merge.
- Changed for a reader: a `TradeChanged` handler gets `(in Trade, ReadOnlySpan<byte>)` and reads `trade.LevelsAsSpan(bytes)`.
  A Trade file in the one-price form cannot be read any more. A backtest's fills differ from before (order file, with
  the test strategy: 171,796 lots before, 164,190 now).
- **Tested** on the full NQ Dec25 day 2025-11-25 in scratch copies: every trade and traded price accounted for with and
  without orders, order-file and Trade-file routes, a pick-off stress, the strategy called right after each trade
  alone, all six file orders; 1,062,414 trades of three days written and read back byte for byte; the repo's own files
  built and run for the day on both routes (Spec.md "A trade moves the book").
- Not tested: live. Not benchmarked: the server's and client's trade handlers (no allocation).
- Lines: +379 −288 over 12 files (`Tick.cs` +31 −17, `MarketByPrice.cs` +29, `Instrument.cs` +3 −3, `Data/Program.cs`
  −153, `TickHistory.cs` +52 −21, `TickQueue.cs` +34 −5, `Server.cs` +13 −2, `Client.cs` +18 −4, `DataSimulator.cs`
  +13 −2, `OrderManager.cs` +19 −20, `Simulator/Program.cs` +4 −4, `ServerSimulator.cs` +163 −57). C++:
  `cpp_alignment_report_2026-10-12.md` P53.

## 2026-11-30 — Markouts widget: an R2 column says which markout predicts the trade's profit

- `Widget/MarkoutsWidget.axaml.cs` — new `MarkoutFill`: a fill with the realized profit of the round turns its contracts
  closed in. `AddFills` keeps each symbol's fills in exchange order and closes them first in, first out from the first
  fill on every batch (the history is read newest first, so fills do not arrive in order); a pair's profit is shared
  half to each of its two fills, which is profit per side. A line read twice is one fill.
- `WidgetMarkoutGroup` — keeps each counted fill with its markout (`MarkoutObservation`) and works out `RSquared` when
  the grid reads it: the squared correlation of markout and realized profit per side, in price, weighted by closed
  contracts; NaN under three fills or with no variation. `Add` takes the fill instead of its time and quantity.
- `Widget/MarkoutsWidget.axaml` — new column R2, three decimals, last.
- Why: there is a row per markout duration and nothing said which one tracks what the trades make. On the gold
  strategy's files (MGC Feb27, 1,019 fills) R2 runs from 0.007 at -20 µs to 0.057 at 15 minutes.
- Changed for a reader: none of the other columns. R2 is not to be read in a fast backtest, where the `.fill` file
  loses fills (an open residual since 2026-11-23); live the file is complete.
- **Tested**: a hand-worked example; the two classes on a snapshot of the gold strategy's files against an independent
  working (27 figures equal); the real widget off-screen on a held scratch NQ simulation, every grouping, a live fill,
  a late older fill and a fill read twice (Spec.md "R2: which markout predicts the trade's profit").
- Cost: a new fill walks its symbol again, 0.24 ms at 1,000 fills, 2.2 ms at 10,000, 12 ms at 100,000.
- Lines: `MarkoutsWidget.axaml.cs` +123 −11 (of code +93 −6), `MarkoutsWidget.axaml` +1. GUI only: no C++ change.

## 2026-11-30 — Markouts widget: USD is the average per contract; Ticks Total and USD Total columns

- `Widget/MarkoutsWidget.axaml.cs`, `WidgetMarkoutGroup` — `Usd` was the row's total and is now the quantity-weighted
  average per contract, as `Ticks` is: both are `GetQuantityWeightedAverage` of a sum. The sums are the new `TicksTotal`
  (it replaces the `_ticksTimesQuantity` field) and `UsdTotal`.
- `Widget/MarkoutsWidget.axaml` — USD shows three decimals like Ticks; new columns Ticks Total and USD Total (two
  decimals) after it, hidden by default and ticked in the grid's menu.
- `Widget/MarkoutHistogram.cs` — the readout shows USD to three decimals. Its USD bars read the same `Usd`, so they are
  per contract too.
- Why: the user wants USD read like Ticks. A row of 1,005 fills and 1,021 contracts showed -1.121 ticks beside
  -1,145.00 USD; it now shows -1.121 beside -1.121, with the two sums a tick of the menu away.
- Changed for a reader: a row with no counted fill shows NaN in USD (before: 0.00); the histogram no longer shows total
  dollars; in a workspace saved before this the two new columns sit at the right end once ticked.
- **Tested** off-screen on the real widget's grid: the figures, the columns hidden as it opens, each column sorting by
  its own figure, a layout saved before this loading with its order kept (Spec.md "USD per contract, and the two totals").
- Lines: `MarkoutsWidget.axaml.cs` +13 −9, `MarkoutsWidget.axaml` +3 −1, `MarkoutHistogram.cs` +3 −3; of code +11 −7.
  GUI only: no C++ change.

## 2026-11-30 — Simulator: our own live orders taken out of the recorded MBO

- New `Data/OwnOrderFilter.cs` and `Simulator/OwnOrderAudit.cs`. With `DataSimulator.OwnOrderAuditDirectoryPaths` set
  (live strategies' folders, or one above several), each MBO file gets a filter at the clock's start: our orders'
  exchange events are read from the audit trails and matched to the records they caused by exchange time, side,
  price and quantity. `DataSimulator.OnTickTock` passes its own copy of every MBO message through it: our Adds, Reduces
  and Cancels go, a print that filled our resting orders becomes `OwnMakerTrade` with those lots, a print of our own
  aggression `OwnTakerTrade` (`Data/Tick.cs`: the two in-memory actions, `Order.IsPrint`, `OwnFillQuantity`,
  `NewOwnMakerTrade`, `NewOwnTakerTrade`; `Data/MarketByOrder.cs`: both appliers ignore any print). An event with no
  record throws: the run does not start. The file-reading code is untouched.
- `Simulator/ServerSimulator.cs` — `InstrumentSimulator` notes the recorded best bid and ask when the exchange timestamp
  changes; a print carrying our lots whose price was better than that best is kept or cut by
  `ExchangeSimulator.IsOwnInsideTradeKept` (default true); an `OwnTakerTrade` only releases the mask (`ReleaseMask`, now
  the one place `OnTrade` does it too) and fills nobody; pass 2 skips prints.
- `Simulator/OrderManager.cs` — `QueueManager.OnTrade` takes the print's own lots: it expects that many fewer
  fill-removals, and market queue the print took beyond what the recording removes goes to `_tradedAhead`, squared only
  by a removal ahead of our orders.
- Why: a backtest of a day we traded live queued behind its own live self; and deleting our orders alone miscounts the
  queue (the print still says 4 lots traded, the removals now say 3).
- **Found while building it:** one exchange event is several messages, its prints usually in an earlier one than its
  removals, so a fill's print is looked for across the event; rarely a print follows the event's first removals (13
  messages in 1,475,808 trade events), so "the best price" is the best from before the event; one order can be filled
  twice in an event the recording removes once; a fill can be booked with no ack of its order in any trail (a manual
  order from a phone).
- **Tested** (scratch; nothing of it is in the repo). The real `OrderManager.cs` against a stand-in book: eight cases,
  MaskMade on and off, 66 checks, all pass; the file as it was fails 13 of them when our orders are only deleted.
  Recorded data, 16 to 27 November, five products: all 3,376,051 of our order events found, and the lots the prints
  carry are our live maker fills less those a print with no aggressor filled. The MGC ladder on 2026-11-24: no folders given 230 fills, the same as
  before the change, fill for fill; switch on 246 fills, +1,118 ticks x lots at the last mid; switch off 244, +1,066
  (live 248, +1,374). A sweep's last fill, staged as ours on the recording, is not the best price and is kept.
- **Per event:** with no folders given, one timestamp compare per MBO message and nothing else; with them, a hash
  lookup per record of each message. No allocation after the clock's start.
- Lines: `OwnOrderFilter.cs` +454 (346 of code), `OwnOrderAudit.cs` +126 (99), `ServerSimulator.cs` +56 −13,
  `OrderManager.cs` +35 −11, `DataSimulator.cs` +29, `Tick.cs` +18 −1, `MarketByOrder.cs` +2 −2. The simulator is C#
  only and no file or wire layout changes: no C++ change. Accepted limits are in Spec.md "Own orders".

## 2026-11-28 — Simulator: a pick-off taker driven by another instrument's book

- `Simulator/ServerSimulator.cs` — `InstrumentSimulator` gains `event QuoteHandler? ExchangeQuote` (recorded best changed,
  at exchange time), `SetPickOffFairValue(price)`, `PickOffEdgeTicks` (default 1) and the private `PickOff`: user orders
  a tick or more through the fair value and strictly inside the recorded book are filled by a synthetic trade that
  prints only what filled. Checked on a new fair value, after each recorded update's cross step, and when an order
  rests (`Enqueue`). `UpdateMarketByPrice` waits while `_isPickingOff`; PickOff republishes once.
- Why: quoting inside a wide spread (MNK) off a tight related book (NKD) was never picked off in a backtest.
- **Tested** on a scratch one-day MNK Dec25 backtest quoting one tick inside: P&L at the last mid +1,030 ticks x lots with
  the taker off, -972 with it on; 2,653 of 3,180 lots picked off; every picked-off maker fill in the fill file kept the
  rule (Simulator/spec.txt "Pick-off").
- **Per event:** with no fair value set, `PickOff` returns at its first check; no allocation anywhere.
- Lines: +63 −1 (code: +45 −1). The simulator is C# only: no C++ change. Nothing changes for a scenario that sets no
  fair value.

## 2026-11-27 — Markouts histogram: ctrl+wheel zooms the y axis

- `Widget/MarkoutHistogram.cs` — `OnPointerWheelChanged`: with Ctrl, each notch multiplies or divides `_zoom` by 1.25
  (never below 1); `NewValueAxis` divides the bars' range by it before choosing round steps, so the axis labels follow;
  `Render` clips the bars to the plot, so the tall ones are cut at its edge. The header hint says how to zoom, or how far
  it is zoomed. Why: one or two spikes (+580, -690 ticks) flattened every other bar.
- **Tested** off-screen through the window's wheel input: -800..600 to -80..80 after ten notches, a plain wheel ignored,
  back to -800..600 on the way down (Spec.md "Zoom").
- Lines: +22 −4. GUI only: no C++ change.

## 2026-11-27 — Tick history lock: the Databento update and backtests stop blocking each other

- New `Data/TickHistoryLock.cs`: per product folder, `Update.lock` (the gate) and `Backtests.lock` (the room), held as
  open handles. `EnterBacktest` (all folders or none, retry every second, one line when it waits), `TryCloseGate`,
  `TryEnterUpdate`, `Dispose`. The Databento pipeline is to use the last three (its change, in its own session).
- `Simulator/DataSimulator.cs` — `ClockStarted` decides the files, locks the folders with a file that is not ReadOnly,
  then opens; new `ClockStopped` closes every reader and lets go. Before, the files stayed open until the process
  exited.
- `Data/TickQueue.cs` — `TickQueueManager.Stop`: the file workers leave and it returns once none is reading, so the
  files can be closed safely.
- `Data/TickHistory.cs` — the reader opens with `FileShare.Delete` (the update can rename a delisted file a backtest
  of the past reads); the writer registers its exit action after its open (a refused open left an exit action that
  failed at exit).
- **Tested** on a scratch simulation over a copy of one NKD contract with a fake updater (Spec.md "Tick history
  lock"): waits while the gate is closed and starts by itself after; the updater is kept out while it runs and gets
  in, with the writer's open succeeding, once its clock stops and the process is still alive; a backtest of ReadOnly
  files never waits.
- **Hot path:** unchanged; `OnTickTock` and the readers' per-event code are untouched. The new code runs once before
  the clock starts and once after it stops.
- Lines: `TickHistoryLock.cs` +91 (68 of code), `DataSimulator.cs` +27 (20), `TickQueue.cs` +16 (14),
  `TickHistory.cs` +4 −2 (2 −2). The simulator and tick history are C# only: no C++ change.

## 2026-11-27 — Every DataGrid: the horizontal scrollbar no longer hides the last row

- New `Widget/DataGridStyles.axaml`: Avalonia's Fluent DataGrid styles plus one style that sets the template's
  `PART_RowsPresenter` to `Grid.RowSpan` 1 (the theme has 2, laying the rows under the horizontal scrollbar). Scrolled
  to the end, the last row was 16 px under the bar; it is now above it.
- The nine grid widgets (AuditTrail, Fills, InstrumentHeaders, Markouts, MessageEfficiency, Orders, Positions,
  RateLimit, RiskLimits) include that file instead of the Fluent one: one line each, changed in place.
- **Tested** off-screen on a 30-row, 9-column grid scrolled to the end, with the Fluent styles and with the new file
  built from the repo: hidden by 16.0 px before, clear after.
- Lines: one new 9-line file (4 of style), nine lines changed. GUI only: no C++ change.

## 2026-11-25 — Mirror: every console line starts with the time

- New `Mirror/MirrorConsole.cs` — `MirrorConsole.WriteLine(message)` writes `Clock.Now`, a space, then the message
  (UTC, `2026-11-25 09:34:43.752_265_200 TcpLinkConnector: ...`). All 20 `Console.WriteLine` calls in the Mirror now
  go through it: `Program.cs` 5, `MirrorRunner.cs` 4, `TcpLink.cs` 4, `RemoteMirror.cs` 3, `FileSync.cs` 3,
  `LocalMirror.cs` 1. The message texts are unchanged. Console and `Mirror.log` alike.
- `Mirror/Program.cs` — `Clock.Mode = ClockMode.Realtime` moves to the first statement, so the opening lines (which
  end this is, the config) carry the real time; it sat after them. Nothing between the two places reads the clock.
- **Left as it is:** lines that shared code prints inside the Mirror's process have no time (`Starting background
  thread: ...`, a context opening, the exit actions); a message of several lines has the time on its first line only.
  The risk desk guide quotes "RemoteMirror: copy complete, Workspaces may start": the console now shows the time
  before it.
- **Tested** on a scratch build run as a Remote dialling a port nothing listens on, console visible and console left:
  the opening lines and the `unreachable` line carry the time, in `Mirror.log` too.
- Lines: one new 13-line file (7 of code, one of them the method), 20 calls renamed in place, one line moved.
  The Mirror is C# only: no C++ change.

## 2026-11-25 — Markouts widget: the Instrument box also offers each root, which combines its contracts

- `Widget/MarkoutsWidget.axaml.cs` — the Instrument box lists each root above its contracts (`NQ`, `NQ Dec25`,
  `NQ Mar26`). A root selects every instrument whose `Instrument.Root` equals it and the rows total their fills
  together; a contract selects itself, as before. One condition in `AddToGroups` and the root joining the choices in
  `AddMarkouts`; `_shortSymbols` is renamed `_instrumentChoices`. No new box, no new state.
- Each fill is converted with its own instrument's tick size and USD multiplier. USD is exact for any mix; Ticks mixes
  tick sizes only when a spread on the root ticks finer than its outrights.
- **Changed by it:** a new widget starts on the root of the first symbol whose markouts arrive, not on that contract
  (the same rows when a root has one contract). A saved workspace opens on what it saved: the state's `ShortSymbol`
  keeps its name and now holds a contract or a root.
- **Left as it is:** an expired contract's markouts are still not shown (the context no longer lists it), so a root
  does not reach back across a roll. Grouped by Fill under a root, a row does not name its contract.
- **Tested** off-screen on the real widget against a scratch one-day simulation trading NQ Dec25 and NQ Mar26 beside
  four other roots, 20 checks, all pass (Spec.md "A root in the Instrument box"); the 14 checks of the Fill grouping
  pass on the same code. Example at -20 µs: 920 fills 5,985.00 USD and 195 fills 5,462.50 USD, root 1,115 fills
  11,447.50 USD.
- Lines: `MarkoutsWidget.axaml.cs` +16 −13 for this change (code only: 10 added, 7 removed). GUI only: no C++ change.

## 2026-11-25 — Markouts widget: Group by Fill shows every fill on its own

- `Widget/MarkoutsWidget.axaml.cs` — `MarkoutGrouping` gains `Fill`: one row per fill and markout duration, the Group
  column naming the fill (exchange time, side, price, fill type). The time is first so the rows sort in time order.
  No fill id in the name (the user's choice), so fills of one instant, side, price and type share a row, with Fills
  counting them: 79 of 1,048 fills in the test. The table opens newest fill first, like Day
  (`OnGroupingSelectionChanged`). Pick one duration for one row per fill; click USD for the worst fill first.
- **The rows reach the grid once per batch, not once per row.** `Rows` is a plain `List` (was `AvaloniaList`): a batch
  adds its new rows, sorts the list (`CompareRows`) and has the grid sort afresh; `ShowGroups` tells the grid when it
  clears. `InsertRow` is gone. Why: a row per fill is thousands of rows, and telling the grid of each cost about 65 µs:
  87,466 rows took 5.7 s to show, now 0.7 s; 9,869 rows 1.1 s, now under 0.1 s. `Rows` is public and nothing else in
  the repo reads it.
- `Widget/MarkoutHistogram.cs` — `Render` draws nothing while the control is hidden. Avalonia calls a hidden control's
  `Render` once it has been shown and its rows change; with thousands of groups that cost about 0.25 s per batch of
  lines on the UI thread while the table was the view on show.
- **Left as it is:** with very many rows on show each batch of lines that makes a row has the grid sort them all again
  (0.2 to 0.3 s at 87,000 rows), and the histogram as the view on show takes about 0.25 s to redraw at 10,000 fills.
  A fill missing from the strategy's fill file has no row (counted as unmatched, as before); in the first scratch
  backtest, on a machine busy with other simulations, the fill file held 759 of the 2,313 fills that had markouts.
- **Tested** off-screen on the real widget against a scratch two-day simulation, 14 checks, all pass (Spec.md
  "Every fill on its own"). The 2026-11-23 harness for the other groupings prints the same lines on the old and the
  new code.
- Lines: `MarkoutsWidget.axaml.cs` +18 −19 (code only: 9 added, 11 removed), `MarkoutHistogram.cs` +4 (2 of code).
  GUI only: no C++ change. Enums are saved by name, so a saved workspace is unaffected.

## 2026-11-24 — Logging keeps a writer's last records: a closed link is read to its end, a dead writer's rings are ended, a restart is read

- **Bug: every restart of the production server lost the day's message-efficiency counts.** The rows were not empty
  (read from the box: sequence 2 on the nine claimed rows) and the C++ server did post them at stop. Logging threw them
  away: its socket marks a link closed within a millisecond of the writer's process dying, the read then refused the
  link, and Logging looks for news only every 100 ms. The audit files on the box show it: nine rows at the 16:00 close
  on 2026-11-19, none on the restart days (2026-11-12, -15, -20). The same loss applied to the last 100 ms of every
  link Logging serves itself (the server's `.audit` and `.server`, every series, alert and markout link).
- **Logging reads a link to its end.** `Socket/Socket.cs`: new `ServerSocket.TryReadToEnd`, `TryRead` without the status
  gate (a close message still requests the close). `Logging/LoggingServer.cs`: `LoggingSocketReader.TryRead` uses it and
  reports `New` or `Empty`, never `Closed`; new `OnDirectClosed` (the socket's `ClientClosed`) drains the reader the
  moment the link closes; `LoggingSocketReader.Dispose` sets its flag under the writer's lock and
  `OnDirectUnsubscribed` calls it on the listen thread before that thread unmaps the ring. The trading server's
  `TryRead` is unchanged: nothing a dead strategy left unread is processed.
- **A dead writer's rings are ended for it.** New `ReadOnlySocket.CloseForDeadWriter`, `Socket.CloseForDeadPeer`;
  `ServerSocket.CloseClient` calls it when the client's process is dead. It writes a close message at the end of each
  ring, over a record the process left half-written, so no reader waits on that record for ever. Reproduced on the old
  code: a writer killed half-way through a record, with Logging already waiting on it, crashed Logging a second later
  (access violation in `Protocol.TryReadFromRing`, the ring unmapped under the waiting worker).
- **A connect never restarts a ring.** `ServerSocket.OpenClient` always calls `Recover`; without `Persistance` it called
  `Reset`, which cleared the ring and read from its start while the client was parked after the old records, so a writer
  restarted within about a second of its last run was not read for that whole session (every second run lost in the
  test). `Socket.Reset`, `ReadOnlySocket.Reset`, `WriteOnlySocket.Reset` and `SharedMemory.Clear` had no other caller
  and are deleted. Only Logging's socket ran without `Persistance`.
- **Tested** in a scratch copy with a writer that posts nine rows on two channels as its last act (Logging live, 100 ms
  poll), then again on Logging built from these files: old code 0 of 72 saved; now every row in all eleven cases
  (release, close message, killed between records, killed half-way through one; restarts 2 s apart and at once; a writer
  that closes and lives on for 500 ms; Logging stopped 300 ms after the writer), no exceptions, no spinning thread.
- Not covered: a writer that dies while Logging itself is shutting down. The seal assumes no new process attaches to the
  ring in the millisecond between the old one's death and the write.
- Lines: `Socket/Socket.cs` +45 −47, `Socket/SharedMemory.cs` −2, `Logging/LoggingServer.cs` +21 −4; code only, 43
  added and 45 removed. No hot member changed, nothing allocates. C++: the seal and the connect change are in shared
  socket code (cpp report P50, P51); until P50 is ported a strategy killed half-way through a record can still leave
  the C++ server's CoreGroup thread and a Logging tap waiting on it. Spec.md "Socket close protocol".

## 2026-11-23 — Message efficiency: a restart before the close no longer skips that day's close (the user's change: C++ on 2026-11-23, C# on 2026-11-24)

- **What was wrong.** When a row's day had ended, `MessageEfficiency.Reset` moved it to tomorrow
  (`TradeDate = dateTime.Date.AddDays(1)`). At a close that is right. At a restart before a close it is not: allocation
  loads the file's last line (yesterday's closed day), resets it, and the day's end jumped to tomorrow 16:00, so today's
  16:00 close found nothing ended, posted nothing, and the counters ran on. Production lost Friday 2026-11-20 this way
  after the 08:30 restart: every group's `.messageefficiency` file stops at 2026-11-19.
- **The change** (the user's form, in C++ `Execution/RateLimit.hpp` and C# `Execution/RateLimit.cs`): the new day is
  today's if it is still before today's `TradeTime`, else tomorrow's: `TradeDate = dateTime.Date; if (dateTime >=
  TradeDate.Add(TradeTime)) TradeDate = TradeDate.AddDays(1);`. The outer test is unchanged, so a restart while the row
  is already today's keeps its counts.
- **Known and accepted:** a weekend restart before 16:00 labels the next row with that weekend date, and a server
  running through a weekend labels Monday's row Saturday; counts and posting are right, only the label is off.
- **Both sides have it.** C++ first (the live server); the same three lines went into C# on 2026-11-24. Checked against
  the C# `Reset` in a scratch harness, ten cases: the close, one second before it, a restart at Friday 08:30 on
  Thursday's closed day (stays Friday; the old rule gave Saturday) and Friday's close after it, a restart after the
  close, a restart with the row already today's (counts kept), a simulation load, and the two weekend cases.
- Recorded in Spec.md ("Which day the row moves to") and in the cpp report as P52. Not the same loss as the 2026-11-24
  entry above: that is the rows posted at shutdown, this is the row posted at the close. Lines: `Execution/RateLimit.cs`
  +4 −1.

## 2026-11-23 — Markouts widget: durations stay in order under any sort; Value gains SameBest and FarBest

- **Bug: under a sort by Group alone a day's durations were jumbled** (100ms, 0, 5m, 1m, 10s, 1s, 15m, 10m, -20µs).
  They were not sorted by their text; they were not sorted at all. A click on a header leaves the table sorted by
  that column only, and the grid places each row that arrives later by a binary search that stops at the first row
  it ties with. `Widget/MarkoutsWidget.axaml.cs`, `AddToGroups`: when a batch makes a new row the grid sorts afresh
  (`CollectionView.Refresh`), a stable sort over the rows in their own order, so ties keep durations shortest first.
  The default sort (Group descending, Duration ascending) was right all along, fresh and restored: checked on the
  real widget the way the Workspace opens one, state loaded before it is shown.
- `MarkoutValue` gains `SameBest` (the best price on the fill's own side: the bid for a buy, the ask for a sell) and
  `FarBest` (the other side), chosen in the Value box like Mid and FairValue; new `GetValuePrice`.
- Lines: `MarkoutsWidget.axaml.cs` 19 more than before this fix. GUI only: no C++ change.

## 2026-11-23 — Markouts: a record names its fill, looks back before it, and carries the strategy's fair value

- **Why.** To tell "widen" from "the fair value is wrong" from "the quote was stale", a fill needs the book and the
  fair value from before it, at it and after it, and the record should not copy facts the fill file already holds or
  an `InstrumentId` that changes over a weekend.
- `Execution/Markout.cs` — the record is `MarkoutId` (the fill's `FillId`), `ExchangeTimestamp` (the fill's),
  `BidPrice`, `AskPrice`, `FairValuePrice`, `MarkoutDuration`, `MarkoutTag`: 49 bytes, was 58. Gone: `InstrumentId`,
  `FillPrice`, `FillQuantity`, `FillType`; `FillId` and `FillExchangeTimestamp` are renamed.
- `Strategy/Strategy.cs` — `MarkoutDurations` default is -20 µs, 0, 100 ms, 1 s, 10 s, 1 min, 5 min, 10 min, 15 min.
- `Strategy/Markouts.cs` — a duration may be negative or zero. New `MarkoutHistory<TValue>`: the recorder remembers
  the quote (on a book update that changed its prices) and the strategy's fair value (when it sets a different one),
  4,096 each, and a record takes what stood at fill time + duration. New `FairValuePrice`, which the strategy sets
  whenever its fair value changes; the `Markout` event still tags, once per fill. The fair value is not asked for in
  the event because the -20 µs and 0 records are written together after the fill arrives and would get the same
  answer. A book update with nothing due is one compare against the earliest pending moment, not a walk over every
  duration. The constructor takes the `Client`, for the exchange time a fair value is stamped with.
- `Widget/MarkoutsWidget.axaml(.cs)`, `Widget/MarkoutHistogram.cs` — the widget reads each symbol's
  `Fills/<symbol>.fill` beside its markouts and joins them by symbol, id and exchange time; a markout waits until its
  fill's line arrives, and the fills still waiting are counted beside the selectors. Two new boxes, Value (Mid,
  FairValue) and Against (FillPrice, FairValueAtFill), saved with the workspace: a row is
  `fill sign * (value - reference)`. The instrument is found by the folder's symbol. Durations are written short
  (-20µs, 0, 100ms, 5m) in the table, the Duration box and the histogram, from one function. A t-test bucket is at
  least one second long.
- **Tested.** Recorder: a scratch simulation whose strategy logged every quote, fair value and fill; with fills handed
  over 50 book updates late, all 12,741 records of five instruments matched a brute-force reading of the rule (quote,
  fair value, tag), looking back up to 56 book updates. Widget: off-screen on the real widget against a held scratch
  simulation, 11 checks: each Value against each reference equals the figures worked out from the files (NQ, 894
  fills, 8,036 records), the Side, FillType and Tag groups, the unmatched count, a markout arriving before its fill,
  the labels and the saved state.
- **Cost.** Warm: 4.0 ns a book update, against the old 2.3 ns (nothing pending) and 6.3 to 7.7 ns (fills pending).
  Cold inside a run on a machine at 100% CPU, old and new timed in alternate calls: 24 to 29 ns against 7 to 9 and
  57 to 59. Not yet measured on a quiet machine. See Spec.md "What it costs now".
- **Breaks.** Old `.markout` files are skipped (no `MarkoutId`). Logging and strategies deploy together: the record's
  size changed. A strategy that subclasses `NewMarkouts` or constructs `Markouts` passes the `Client` first. In a fast
  backtest the table now shows only the fills that reached the strategy's `.fill` file, and counts the rest: the
  Logging change that would complete that file is not made.
- Not done: `FillsWidget` still finds its symbol through `InstrumentId`. Lines against the last commit, with comments:
  `Markout.cs` +12 −13, `Markouts.cs` +122 −44, `Strategy.cs` +5 −3 for this change, `MarkoutsWidget.axaml.cs`
  about +177 −63 for this change, `MarkoutsWidget.axaml` +7 −1, `MarkoutHistogram.cs` +3 −13. C++: C35, nothing to port.

## 2026-11-23 — Markouts widget: the table lists days newest first

- `Widget/MarkoutsWidget.axaml(.cs)` — grouped by Day, the table opened with the oldest day at the top, so the day
  being traded was at the bottom of a list that grows every day. New `OnGroupingSelectionChanged` puts a sort on the
  grid when the grouping becomes Day (Group descending, then Duration ascending) and clears it for any other grouping,
  which stays in order as before. The headers show the sort; a click on a header still sorts by that column, until
  the grouping changes. The rows behind the grid are untouched, so the histogram still runs oldest day to newest, left
  to right.
- Tested off-screen on the real widget against a scratch simulation's context (18 checks): a fresh widget, a day that
  arrives while it is open, the histogram, each other grouping, a header click held through a change of duration, and
  saved Day and TimeOfDay states reopened.
- Lines: `MarkoutsWidget.axaml.cs` +11 code (+16 −1 with comments), `MarkoutsWidget.axaml` +1 −1. GUI only: no C++
  change.

## 2026-11-23 — The GC monitor starts once, from `Scenario.Start`, in every realtime process

- `Strategy/Scenario.cs` — the realtime branch of `Start` calls `GCMonitor.Start()` after `BuildRealtime`, so every live
  strategy has the monitor without its scenario starting it; 32 scenarios across the strategy repositories each started
  it themselves.
- `Tools/GCMonitor.cs` — `Start` does nothing after the first call (`s_isStarted`), so those scenarios' own calls, until
  deleted, give one monitor, not a second one printing every line twice.
- `Testing/Scenario.cs` (user-local, not committed) — its own call removed.
- Tested: realtime clock running, three `Start` calls, collections forced in two separate seconds: two lines, one timer.
- Not done: deleting the call in the other 32 scenario files (13 repositories, among them Adrian's and the Bitcoin
  workspaces); the user's call. Lines: `GCMonitor.cs` +9 −4, `Scenario.cs` +1. No C++ change.

## 2026-11-22 — Statistics carry their time, and the chart plots any value of a statistic's file

- `Data/Factor.cs` — `MeanPoint`, `StdDevPoint` and `CorrelPoint` get a `Timestamp` (`FactorPoint` through both
  channels, plus a top-level property), so a saved line can be charted. New `stat += (timestamp, value)`,
  `OnValue(timestamp, value)`, `correl += (timestamp, x, y)`, `OnValues(timestamp, x, y)` and
  `Regression.OnValues(timestamp, inputs, target)` stamp a time the caller holds (a timer's tick), the time before the
  value as the user asked. The existing forms stamp `Clock.Now`; `GetPoint` stamps nothing. Internal `Next` and
  `ComputeNext` take the time before the value too.
- `Widget/ChartWidget.axaml.cs` — Add Series takes `.mean`, `.stddev`, `.factor`, `.correl`: it lists the numeric
  members of the file's last line (`Score`, `Mean.Mean`, `Correl`, ...) and adds a line per value ticked, plotted
  against `Timestamp`, saved with the workspace as `ChartSeriesState.Value`. The colour-and-series code the point files
  used is now `NewPointSeries`, shared by both.
- `Widget/SelectNamesDialog.axaml(.cs)` — new: tick names, confirm. Used by Add Series (values) and Remove Series
  (series); replaces `Widget/RemoveSeriesDialog.axaml(.cs)`, deleted.
- Behaviour: (1) every existing `+= value` / `OnValue(value)` / `OnValues(x, y)` now reads the clock: about 25 ns more per
  update live, nothing in a backtest; passing the time costs nothing; (2) point sizes 24/32/56/48 become 32/40/72/56
  bytes, so Logging and every strategy deploy together; (3) `Regression.OnValues(inputs, target)` reads the clock once,
  not once per pair.
- Measured (native AOT, two runs): `GetPoint` unchanged (3.3, 9.5 to 9.6, 15.3 to 15.4, 14.2 ns); `+= (timestamp,
  value)` 4.2 to 4.7 ns against 4.1 to 4.3 without a time; `+= value` 26 to 28 ns live (the clock read is 25 ns).
- Tested: the statistics tests (stamped and plain forms, preview empty, time leads the line, old lines restore, the same
  values either way); a scratch simulation saving timestamped files; the real chart widget off-screen on them (every
  point with a time and a finite value plotted, saved and reloaded, Remove Series through the new dialog). Found: a
  factor stamped with `Client.ExchangeTimestamp` went back in time twice in two hours (cross-instrument exchange times);
  the chart drops such points. Not tested: the system file picker.
- Lines: `Factor.cs` +63 −29, `ChartWidget.axaml.cs` about +127 −23 (the picker; more than the 60 estimated),
  `SelectNamesDialog` +43, `RemoveSeriesDialog` −56. C++ report C34 (nothing to port).

## 2026-11-22 — `FactorPoint.Score` is a property; `FastFactor` and `FastStdDev` deleted

- `Data/Factor.cs` — `FactorPoint.Score` was stored on every update; it is now a property computed from the two
  channels, so the struct is 56 bytes, was 64. Same values: NaN for a new factor and for a NaN input (which leaves the
  factor's own score alone), and `Mean / MeanStdDev` otherwise. Still written to `.factor` lines; an old line that
  stored `Score` reads back to the same score. `FastFactor`, `FastStdDev` and `StdDev.NextEstimate` deleted: no faster
  (within 0.05 ns of `Factor` in six native-AOT runs) and unused in every repository; `StdDev` and `Factor` sealed,
  their weight helpers private.
- Behaviour: none for a caller, except a `FastFactor`/`FastStdDev` would no longer compile (none exists).
- **Deploy:** Logging before strategies. Points cross to Logging as raw struct bytes; an older Logging cannot read the
  shorter `FactorPoint` and would lose those lines. A newer Logging reads older strategies' points.
- Measured (native AOT): factor update 3.41 to 3.50 ns; update and read the score once 4.00 to 4.15 ns; three reads
  5.67 to 5.79 ns; 0 B. Tested: the statistics tests against the repo code (score equals `Mean / MeanStdDev` on every
  update, NaN cases, file round trip within 2.4e-15, old line read back).
- Also measured and not done (Spec.md "What the points hold"): `StdDevPoint.StdDev` as a property (slower almost
  everywhere), and a slimmer factor variance channel (40 bytes, no faster).
- `Tools.SqrtEstimate` is now unused in every repository; not deleted (public in Tools), proposed.
- Lines: `Factor.cs` about +11 −57 (the three deleted classes and method are 42). C++ report C33 (nothing to port).

## 2026-11-22 — Chart: Remove Series works again

- `Widget/ChartWidget.axaml.cs` — Remove Series did nothing, for two reasons. (1) It looked for its owner window with
  `VisualRoot is Window`; on Avalonia 12 the visual root is a `TopLevelHost`, so the handler returned before opening its
  dialog. It now uses `TopLevel.GetTopLevel(this)`, as every other widget's dialog does. (2) After removing, it called
  `InvalidateVisual` on the chart control, which does not redraw the plot inside it, so a removed line stayed on screen
  until something else redrew the chart. It now sets the stack again, as shading a session does.
- Tested off-screen on the real widget with two point files: before, no dialog; after, the dialog lists both series,
  removing one leaves one in the widget, in the saved state and in the picture (the axis rescales).
- GUI only: no C++ change. Lines: +4 −2.

## 2026-11-22 — Statistics start as a plain average instead of climbing from zero; a seed counts as one half-life

- `Data/Factor.cs` — every value used to get the fixed weight alpha, so an estimate started at 0 and read far too low
  for several half-lives (a 2 bp volatility at a 600 half-life: 0.21 after 10 periods, 1.41 after 600), which made
  early factor scores too big. The next value's weight is now the larger of alpha and 1 / (values so far):
  `Statistic<TPoint>.GetWeight`, used by `Mean`, `StdDev`, `FastStdDev`, `Factor`, `FastFactor` and `Correl`. For the
  first 1 / alpha values the estimate is the plain average of what it has seen; after that the update is unchanged.
  `Factor.GetValue` solves with the same weights. The static `Mean.Next` / `StdDev.Next` / `NextEstimate` take the
  weight where they took alpha (nothing outside this file called them).
- `Strategy/Strategy.cs` — `NewMean` and `NewStdDev` seed only when the seed is not 0, and set the seeded point's
  `Count` to the half-life (the user's design), so the rule treats the seed as one half-life of observations.
- Behaviour: (1) every unseeded statistic reads right from its first value in a backtest or a new live file; (2) a
  seeded one keeps about its old strength (47.1% of the estimate after one half-life, was 50.0%) but is
  `IsInitialized` from the start: `LeadRatio` (seeded at 1, half-life 300), gated in SecondOutright,
  SecondOutrightBackup and PRODUCTION_Second's `QuoteAlgo`, opens at once on a cold start; (3) a `Factor`'s first score
  is ±1, was ±1 / sqrt(alpha); (4) a live statistic restored with a `Count` at or past 1 / alpha is untouched, a
  younger one weights its next values by 1 / count until it gets there. Backtest results change.
- Tested (scratch): the worked example (0.07 / 0.08 / 0.13 becomes 2.00 / 1.58 / 2.16); the plain average and the
  switch to alpha exactly, at half-lives 1, 5, 60, 600; the steady-volatility table; the seed's share against the old
  decay; `GetPoint(GetValue(score))` within 7e-16; `FastFactor` equal to `Factor`; `Correl` equal to the sample
  correlation and beta; a restore mid warm-up; and a scratch simulation through `NewMean` / `NewStdDev` / `NewFactor`
  (a seeded point saved with Count 301, an unseeded one with Count 1). Not run: a live strategy.
- Measured (native AOT, statistic in a field, after the warm-up): `Mean` +0.12 ns, `StdDev` +0.22 ns on 3.33 ns,
  `Factor` unchanged at 3.65 ns; 0 B.
- Lines: `Factor.cs` +49 −23, `Strategy.cs` +8 −4. Spec.md "The statistics a strategy saves"; C++ report C32
  (nothing to port).

## 2026-11-22 — A strategy can make and save a `Correl`, with `correl += (x, y)`

- `Data/Factor.cs` — the user's new `Correl` was the maths only: nothing saved, restored or logged it, because
  `Strategy.AttachSeries` takes a `Factor<TPoint>` and saves through its `Value` event, and `Correl` takes two values
  so it is not one. What `AttachSeries` uses (name, point, `Value` event, and `AlphaFromHalfLife`) moved from
  `Factor<TPoint>` into a new base `Statistic<TPoint>`; `Factor<TPoint>` keeps the one-value recursion on top of it and
  `Correl` derives from `Statistic<CorrelPoint>`. `Correl.OnValues` now raises `Value`, and `correl += (x, y)` applies a
  pair. `Mean`, `StdDev`, `Factor` and their Fast variants are untouched; `correl += x` does not compile.
- `Strategy/Strategy.cs` — `NewCorrel(name, halfLife)`, beside `NewMean`; `AttachSeries` is constrained to
  `Statistic<TPoint>`, its body unchanged. `Data/Series.cs` — `FileType.Correl = 15`. `Logging/LoggingServer.cs` — its
  writer. Without these two Logging refuses a `.correl` connection.
- Behaviour: a `Correl` made with a null name now takes its class name, as the other three do.
- Measured: `Mean`, `StdDev` and `Factor` updates cost the same before and after the split (within 0.05 ns, same
  harness, three runs each, 0 B). Tested in a scratch simulation: the Testing strategy made a `Correl` and a `Mean` per
  instrument and fed them on every quote change; the `.correl` and `.mean` files were written (NQ 333,778 lines each,
  no gaps), every line read back, and a statistic restored from one line carried on to within 8.5e-15 relative (the
  file keeps 15 digits). Not run: the Realtime restore at a live start.
- Lines: about +16 net across the four files (the split about +10, the `+=` 5, the rest 1 to 4 each). The two outside
  users of the generic base (`Features`, `MarkoutSignals`) are unaffected. Spec.md "The statistics a strategy saves";
  C++ report C31 (nothing to port). Deploy: Logging before any strategy that calls `NewCorrel`.

## 2026-11-21 — Markouts are on for every position a strategy gets; durations on the strategy; UTC dates and hours

- `Strategy/Strategy.cs` — `GetPosition` makes a position's recorder the first time the position is got and keeps it
  in the new `MarkoutsByPosition` (keyed by the `Position` object); `GetMarkouts(position)` returns it, to subscribe to
  its `Markout` event and tag fills. `NewMarkouts(position)` is now protected and virtual: a strategy no longer calls
  it (a second call would make a second recorder on the same file). The durations are the strategy's new
  `MarkoutDurations` property (1 s, 10 s, 1 min, 5 min, 10 min), which a strategy sets before its first `GetPosition`
  to use its own. The file's date is the UTC date (`Clock.Now.ToDateTime`); it was the Chicago date, the only dated
  file that was not UTC.
- `Widget/MarkoutsWidget.axaml.cs` — the Day and TimeOfDay groups are UTC, from the fill's exchange time; they were
  Chicago time. Rechecked against an independent calculation on the NQ file by day: 43 rows identical.
- `Testing/Strategy.cs` — its own copy of the five durations and its `NewMarkouts` call are gone.
- Behaviour: every strategy now records markouts, every backtest included, with no switch to turn it off; each
  position adds one connection to Logging. A strategy started between 00:00 UTC and Chicago midnight names its file
  for the UTC day, one later than before; the widget's days split at 00:00 UTC and its hours are UTC hours.
- Deploy: Logging must be the build that knows `FileType.Markout` before a strategy built on this starts; an older
  Logging logs one "Invalid FileType extension" error per position and writes no markout file.
- Lines: `Strategy.cs` +18 −5, `Markouts.cs` +2 −2, `Testing/Strategy.cs` −6, `MarkoutsWidget.axaml.cs` +4 −4. No C++
  change (a strategy's own recorder and the GUI).
- Tested in a scratch copy under its own server name, six simulated hours of the Testing strategy with no markout
  call in it: each of its five positions wrote `Markouts/<symbol>/2025-11-25.markout` (the UTC date; Chicago's was
  the 24th), every one-second count equal to the server's fills for that symbol (739, 15, 274, 903, 918), and NQ had
  903 records at each of the five durations. Not tested: a strategy that sets its own `MarkoutDurations`, and
  `GetMarkouts` with a tag handler.

## 2026-11-21 — The GC monitor checks on the Clock thread; a live strategy no longer has a thread pool

- `Tools/GCMonitor.cs` — the monitor's one-second `System.Threading.Timer` ran its tick on a thread-pool worker, and was
  the only thread-pool user in a live strategy. On the CME box (looked at read-only) all four live strategies made a
  new `.NET TP Worker` about every 42 s; each costs about 9.4 KB of the 64 MB no-GC region (1.4 KB of objects, growing
  by 8 B per worker made, plus the thread's 8 KB allocation context), which is what ends the region after a few days
  and brings collections back. The check is now scheduled with a `TickTocker` and runs on the Clock thread: no timer
  thread, no pool threads. `Start()` is unchanged for its 33 callers; `Stop()` had no caller and is removed; the
  counters moved from a closure's locals into one `GcCounters` record. Same line, now written on the whole second.
- Reproduced and tested on a Linux native-AOT build in WSL (scratchpad `tpchurn`, `gccheck`, and `GcMonitorHost` in a
  copy of the repo): the timer gives the box's rhythm (new workers at 1, 22, 43, 106, 127 s); without it there are no
  pool threads; the new monitor made no thread in 130 s, allocated 0 B over 120 checks and wrote its line after a
  forced collection. The check costs 12 ns warm, about 1.2 µs once a second; the line about 0.3 ms and 960 B, only
  in a second with a collection.
- Lines: `GCMonitor.cs` +35 −49. Spec.md "The GC monitor runs on the Clock thread"; C++ report C30 (nothing to port).
- Not verified: a strategy on the box after a deploy. The other session's `ThreadTimeoutMs = -1` in
  `PRODUCTION_Second\HFT.targets` is now unnecessary and harmless; it is not this repository's to change.

## 2026-11-20 — `StackList` and `ArrayList` sorts no longer allocate

- `Tools/Collections/StackList.cs` — the section was headed "zero-alloc", but both comparer overloads went to .NET's
  span sort, which makes a delegate from the comparer on every call: 64 B with a comparer object, 88 B with a struct
  comparer (boxed first), the one commented "avoids interface dispatch". `Sort<TComparer>` is now an insertion sort
  over a struct comparer (0 B; 19 ns against 56 ns at 4 elements, 90 against 298 at 16, 760 against 1,381 at 64; slower
  than before from about 150 to 200 elements, 10,215 against 7,632 ns at 256). The `IComparer<T>` overload is removed
  (through the interface the insertion sort was three times slower than the library at 64 elements). `Sort()` is
  unchanged and its comment now says when it is free.
- `Tools/Collections/ArrayList.cs` — `Sort(Func<T, T, int>)` built a closure, a delegate and a comparer per call (176 B);
  it is now `Sort(Comparison<T>)`, which hands the delegate straight to the library (0 B; 226 against 372 ns at 16
  elements, 28,971 against 41,925 ns at 1,024). Lambda call sites compile unchanged: `Data/InstrumentDetails.cs:146`,
  `Data/TickHistory.cs:153`, `Data/MarketByOrder.cs:229, 277, 514`, and `RefinitivDownloader/Parser.cs:382-383` outside
  this repository. The `IComparer<T>` and generic-comparer overloads are removed: nothing called them.
- Behaviour: the `StackList` comparer sort is now stable (equal keys keep their order); the library's sort was not.
  No caller exists in this repository or the strategy repositories beside it, so nothing observes the difference.
- Lines: `StackList.cs` +18 −12, `ArrayList.cs` +5 −19. Measured with a stopwatch harness and the thread's allocation
  counter, not BenchmarkDotNet. Spec.md "Sorting without allocating"; C++ report C29 (nothing to port).
- Left: three insertion sorts now exist (`StackList.Sort`, `Tools/UnsafeStackList.cs:59`, `Strategy/Algo.cs:446`).
  Folding them into one is a hot-path change, proposed, not done.

## 2026-11-20 — Measured: the markout recorder's cost, and the tap after the cheaper writes (no code change)

- **Recorder (`Strategy/Markouts.cs`).** Timed inside a two-day backtest run from a scratch copy of the code under its
  own server name: about 4 to 7 ns per book update with nothing pending (92.5% of 58.5 million updates), about 18 ns
  with fills pending, about 280 to 340 ns for an update that writes records (0.06%), about 140 to 160 ns per fill; 5 to
  8 ns averaged over every update; 0 bytes allocated over 58.6 million calls. Recorded in Spec.md "Markouts".
- **Tap.** The user's rerun with the cheaper Logging writes still left the strategy's `.fill` files with 23,041 of the
  server's 29,320 fills (NQ 3,146 of 6,368). The scratch copy counted why: 114 laps of a 2 MB ring, 24% of the tap's
  records jumped over, although the tap was busy only a quarter of the time: bursts, not average speed. Tried in the
  copy only: 64 MB rings (1 lap, 4.5% jumped), a tap that writes at most 2,048 records per pass (21 laps, 9.4%), and
  both together (no lap, every fill in the strategy's files). Recorded in Spec.md "Logging's file writes". Nothing in
  the repo was changed for this. Declined by the user the same day: not important for a simulation, cannot happen live.
- **Seen on the way.** The same two simulated days gave 11,202, 11,115, 11,191 and 11,212 fills in four runs: the
  simulation does not repeat exactly. Not looked into.

## 2026-11-20 — Markouts widget: its choices are saved with the workspace

- `Widget/MarkoutsWidget.axaml.cs` — `SaveStateJson` returned null, so every reopen reset the view, the grouping, the
  instrument, the duration, the histogram's unit and any column shown or hidden. New `MarkoutsWidgetState` holds all six;
  `LoadStateJson` puts the saved instrument and duration into their boxes at once (their markouts are still being read
  when a workspace restores a widget), selects them and totals once. A state that does not parse leaves the defaults.
- Same file — the Duration box's choices are kept as seconds (`_markoutSecondsChoices`), the form the box shows, in
  place of a set of `Duration`s converted on every refill: three lines fewer in `ShowChoices`, and a saved duration
  needs no conversion back.
- `Widget/MarkoutHistogram.cs` — the unit is a public property (`MarkoutUnit`) so the widget can save and restore it.
- Tested off-screen on the real widget (no server, so no rows of data): defaults; a state set by hand; choices changed
  through the controls, saved, loaded into a new widget and saved again (identical); a half-second duration; a state
  saved before any instrument appeared; and five states that are missing or do not parse. 76 checks pass. Not tested:
  rows arriving after a restore in a running Workspace.
- No C++ change (GUI only).

## 2026-11-20 — Markouts: the histogram gets axes, and T-test counts buckets of time, not fills

- `Widget/MarkoutHistogram.cs` — rewritten. It had no y axis, printed every bar's label on top of the next, let bars
  touch and cut the tallest off at the top. Now: gridlines at round values labelled in the unit on show; a click on the
  y axis switches between Ticks and USD (one unit, one axis); each group named under its bars, names dropped where they
  would overlap; each bar's markout duration under it when they all fit, else listed once in the header; the bar under
  the pointer read out in the header; bars capped at 24 px with gaps, their data end rounded.
- Looked at, not only built: a scratchpad harness hosts the real control in an off-screen window (Fluent, light, Inter,
  as the Workspace) with rows from the live EMD file and saves pictures. Eight cases: every hour by every duration (the
  one in the bug report), the same hovered, the same after a click on the axis, one duration, by day, one group, a
  380 px wide widget, and no rows. The whole Markouts widget was not opened: it needs a running server's context.
- `Widget/MarkoutsWidget.axaml.cs`, `WidgetMarkoutGroup` — T-test's samples are buckets of time three markout durations
  long (`MarkoutBucket`), and a Samples column says how many. Ticks, USD, Mean and StdDev are unchanged. The old
  figure, each fill a sample, was not a small error: on fills with no edge at all it passed 2 in about one session in
  five at 1 and 10 s, and in up to three in four for one-sided fills at 300 and 600 s. The new one passes 2 in 4 to 6
  in a hundred with 150 or more samples, and 6 to 8 with 16 to 32.
- Verified: the widget's T-test and Samples match an independent two-pass awk calculation on the NQ and EMD files, by
  All and by Day, with the lines in order and scrambled (90 rows, identical). The simulation that chose three over one
  and five durations is in Spec.md "Markouts".
- Net lines up (the histogram is 368 lines where it was 57): it draws an axis, labels and a readout it did not have.
  GUI only, so no C++ item.

---

## 2026-11-20 — Positions title bar shows realized profit between PnL and Flt

- `Widget/PositionsWidget.axaml` — `Rlz:` and its value sit between `PnL:` and `Flt:`, so the bar reads total, banked,
  open, and `PnL:` is the other two added up.
- `Widget/PositionsWidget.axaml.cs` — `Refresh` adds up the rows' `Realized` in the walk it already makes and shows it
  through `Widgets.ShowProfit`, as the other two totals are. No new read, row, timer or thread.
- The ladder header keeps `Pos:`, `PnL:`, `Flt:`; it was not asked for there and its row has no room to spare.
- Built; not seen on screen. GUI only, so no C++ item.

---

## 2026-11-20 — Logging writes a simulation's records about thirteen times cheaper (the tap still loses some: see "Measured" above)

- **What was wrong.** In a Max-speed backtest the strategy's `.audit` and `.fill` files held about a tenth of its
  records. Logging's tap on the strategy's socket could write about 28,000 records a second and the run produced far
  more; the rings never wait, so an overtaken tap silently skips a ring's worth.
- `Logging/LoggingServer.cs`, `ObjectWriter.SetFileStream` — in `Simulation` a 64 KB buffer and no
  `FileOptions.WriteThrough`. `Realtime` keeps 4 KB and write-through.
- `ObjectWriter.SerializeToUtf8` and `WriteLineWithSymbol`, `AuditWriter.Write` / `WriteWithSymbol` — the five order
  records go from struct to UTF-8 in a reused buffer and are written around the symbol's cached bytes. No string, no
  `string.Replace`. The symbol is always injected: a record with no OrderHeader now throws where it used to be written
  bare. The five cases leave `SerializeToLine`.
- Small refactor: `GetSymbolWriter<T>` replaces the same get-or-open block written three times (fill, position,
  risk limit files).
- All three string variants were measured first (OrderState, per record): `Replace` 2,332 ns / 3,216 B; `Concat`
  1,689 ns / 3,216 B; encoded pieces 1,596 ns / 2,008 B; straight to UTF-8 1,469 ns / 880 B. The last is what shipped.
- Verified by compiling one harness twice, against HEAD's `LoggingServer.cs` and against the new one, and writing the
  same records through `AuditWriter` (every order type, symbol unknown and known, a risk limit): the audit, fill,
  position and risk-limit files are byte-identical, in both modes. Simulation: 32,000-40,000 ns a record before,
  2,500-2,800 ns after. Realtime: 32,700 ns before, 32,800 ns after, 880 B allocated a record against 3,448 B.
- Not verified: a simulation run showing the strategy's files now complete. Timings are on the local temp disk, not S:.
- Residual, in Spec.md "Logging's file writes": nothing makes the simulator wait for the tap, so a fast enough
  backtest can still lose tap records. No C++ item: Logging is C#-only.

---

## 2026-11-20 — Markouts widget: one instrument always selected, Mean / SD / T-test, and no join to the fill file

- **Bug: the grid showed about a quarter of the fills.** The widget joined each markout to the strategy's `.fill` file,
  and in a simulation that file is incomplete: NQ had 228 lines for 1,814 fills (ids 0-12, then 49), while the server's
  fill file had every one. The recorder was right all along: 7,102 server fills, 7,102 one-second records, none out of order.
- `Execution/Markout.cs`, `Strategy/Markouts.cs` — the record now carries `InstrumentId`, `FillPrice`, `FillQuantity`
  and `FillType` (41 to 58 bytes), so the file stands alone. `FillId` and `FillExchangeTimestamp` stay.
- `Widget/MarkoutsWidget.axaml(.cs)` — the fill reader, the key type and the join are gone. An Instrument box that
  always has a selection replaces the Symbol grouping. New columns Mean, SD and T-test, per fill in ticks. New lines add
  to the rows in place (rows no longer rebuild and lose their sort on every batch); a one-second timer finds symbol
  folders created after the widget opened, which is why a widget restored at simulation start used to stay empty.
- Verified: a scratchpad harness ran the widget's own row class and grouping over 35,321 real observations (the live NQ
  file joined to the server's fills) and matched an independent awk calculation on all 40 day-by-duration rows and all
  seven figures. Not verified: the widget on screen after these changes.
- Later the same day: Mean, StdDev and T-test are all quantity-weighted, each fill one sample counting in proportion to
  its quantity. T-test tests the Ticks column (`Ticks` over its weighted standard error); Mean equals Ticks; the SD
  column and property are named StdDev. Mean and StdDev are hidden by default. Checked against an independent two-pass
  awk calculation on the same 40 rows: identical.
- Open, not part of this change: why the strategy's `.fill` file loses fills in a simulation. It affects the Fills grid too.

---

## 2026-11-20 — Markouts: the quote after every algo fill, recorded by the strategy and shown in the GUI

- `Execution/Markout.cs` (new) — `Markout` (41 bytes: `FillId`, `FillExchangeTimestamp`, `BidPrice`, `AskPrice`,
  `MarkoutDuration`, `MarkoutTag`), the `MarkoutTag` enum (None, Exit, Entry) and `MarkoutHandler(in Fill, ref Markout)`.
  It lives in Execution, not beside the recorder, because Widget cannot see the Strategy project.
- `Strategy/Markouts.cs` (new) — one per position. Takes algo fills into a pre-allocated ring, raises `Markout` so the
  strategy can tag the fill, and on each book pass writes one record per markout duration the book's exchange time has
  passed. No timers; hot path, no allocation after construction.
- `Strategy/Strategy.cs` — `NewMarkouts(position, markoutDurations)`; "Markouts" joins the folders a simulation wipes,
  and the wipe now looks into subfolders (`SearchOption.AllDirectories`), since markout files sit in `Markouts/<symbol>/`.
  For Factors, Series, Fills and Positions this changes nothing unless one of them holds a subfolder with files.
- `Provider/Context.cs` — `GetMarkoutsFilePath` and `GetMarkoutsDirectoryPath` beside their siblings, and the
  `ClientContext` overload that passes its own directory.
- `Data/Series.cs`, `Logging/LoggingServer.cs` — `FileType.Markout = 14` and its `ObjectWriter<Markout>`. A Logging
  process built before this change refuses a `.markout` series, so Logging must be rebuilt with the strategy.
- `Widget/MarkoutsWidget.axaml(.cs)`, `Widget/MarkoutHistogram.cs` (new) — links markouts to fills on
  (`FillId`, `FillExchangeTimestamp`) and totals by group and markout duration, as a table or as bars.
  `Widget/Widgets.cs` registers it and gains `TryGetInstrument`; `Workspace/Workspace.axaml` gets the menu item.
- Small refactor: `Widget/FillsWidget.axaml.cs` uses `Widgets.TryGetInstrument` in place of its own try/catch lookup
  (behaviour identical, 6 lines fewer).
- `Testing/Strategy.cs` — calls `NewMarkouts` per position with 1 s, 10 s, 1 min, 5 min and 10 min; it sets no tag yet.
- Verified: the solution builds; a scratchpad check confirms the record is 41 bytes and a line round-trips through JSON,
  NaN included. Not yet verified: a simulation run producing a real file, the widget on screen, and the hot-path
  benchmark. Design and residuals are in Spec.md "Markouts". No C++ item: the server and the wire are untouched.

---

## 2026-11-17 — Instrument Headers' columns drag and resize like every other grid's

- `Widget/InstrumentHeadersWidget.axaml` — `CanUserResizeColumns` and `CanUserReorderColumns`, which the other seven
  grids (Audit Trail, Fills, Message Efficiency, Orders, Positions, Rate Limit, Risk Limits) have always carried and this
  one never did. It was the only grid where a column could not be dragged or hand-sized.
- Nothing else was needed: `DataGridColumnState` already saves and restores `DisplayIndex` and `Width` by header name,
  so a dragged order survives a workspace save, and `ColumnRegexFilters` keys its filters on the column object rather
  than its position, so a reorder leaves every active filter where it was.
- The regex filter was already case-insensitive — `RegexOptions.IgnoreCase | RegexOptions.CultureInvariant` since
  8befee8 (2026-09-03), and it is the only text filter in the GUI. No change was needed and none was made.

---

## 2026-11-17 — One place decides how a profit figure looks (refactor, no behaviour change)

- `Widget/Palette.cs` — `GetProfitBrush(double profit)`, one line over the existing `GetSignBrush`. The
  `ProfitGreen`/`LossRed` pairing was spelled out at four call sites after the two Flt changes; it is now written once.
- `Widget/Widgets.cs` — `ShowProfit(TextBlock, double)`: the figure to two decimals and the brush for its sign. The
  ladder header and the Positions title bar were each doing that in two lines per figure, the same block four times over.
  It lives on `Widgets` because that class already owns what every head of the GUI does the same way, and neither widget
  owns a profit.
- `Widget/LadderWidget.axaml.cs`, `Widget/PositionsWidget.axaml.cs` — both call it. The ladder's two brush locals go:
  the lookup now happens inside the UI post, which is three static reads and a compare against the `N2` formatting that
  was always there, so nothing measurable moves off the timer thread.
- `GetSignBrush` keeps exactly one caller, the ladder's position quantity with `BidActiveBlue`/`AskActivePurple` — a
  different pair for a different question, which is why the primitive stays. `PnLToBrushConverter` is untouched: it is
  the row-background form, with `Flat` white at zero rather than black, and it has one caller, so folding it in would be
  an abstraction over a single use.
- **Net +5 lines**, which a refactor has to justify: the Green/Red pair drops from four statements to one and the
  format-and-colour block from four to one, so the fifth profit figure on a screen is one call instead of two lines and a
  100-character brush expression that can silently take the wrong pair. Behaviour is identical, NaN included — it is
  neither `> 0` nor `< 0`, so it still reads black.

---

## 2026-11-17 — The Positions title bar shows floating PnL beside PnL

- `Widget/PositionsWidget.axaml` — `Flt:` and `TotalFloatingValue` after `PnL:` in the title bar's `TitleBarButtons`
  panel, spaced and coloured exactly as the pair beside it.
- `Widget/PositionsWidget.axaml.cs` — `_totalFloating` accumulated in the same walk as `_totalProfit` and posted with it.
  The widget already refreshed every row and already exposed `WidgetPosition.Floating` for the grid's own column, so no
  extra read, loop, timer or thread: one more add per row on the refresh pass.
- Why it earns the space: `PnL:` is total, which is floating plus realized, so a desk holding positions cannot tell from
  it how much of the number is still moving. The ladder gained the same pair yesterday and this is the same figure one
  level up — the sum down the grid's own `Floating` column, which was already on screen but never totalled.
- Unchanged: one holding with no quote makes the column's total `NaN`, which `PnL:` has always done for the same reason
  (Spec.md "A flat position with no quote is worth zero, not NaN"). GUI only — no wire, shared-memory or C++ impact.

---

## 2026-11-17 — The instrument header carries its fees

- `Data/Instrument.cs` — `InstrumentHeader` gains `ExchangeFee` (offset 73) and `ClearingFee` (offset 81), both `double`,
  both one contract's cost in the header's own `Currency`. Appended after `Currency` inside the fixed 128 bytes, so no
  existing offset moves.
- Measured after the change (.NET 10): `InstrumentHeader` 128, `InstrumentHeader256` 256, `FutureHeader` 145 with
  `Multiplier` @128, `MaturityDate` @136, `IsFrontMonth` @144, `ForexHeader` 136, `LeggedHeader` 192 — all unchanged, and
  `LeggedHeader`'s static fit check still passes. No array's `TypeSize` moves, so **`GetLayoutHash()` is unchanged** and
  the Mirror ends do not have to deploy together for this.
- Not padded to 8-byte alignment: `Pack = 1` already says byte-packed, and seven filler fields would align a value no hot
  path reads. The price is that the C++ port must assert 73 and 81 rather than infer them.
- Zero is the unstamped sentinel, so a server that never writes them reads "no fee known". That holds only if the writer
  zero-initialises the header struct — bytes 73..127 have been padding since P33, and a writer leaving them dirty now
  produces garbage fees instead of harmless noise. Recorded as P49 in `cpp_alignment_report_2026-10-12.md`.
- **Inert so far:** nothing writes them (the catalog has no fee field and `InstrumentDetails` does not carry one) and
  nothing reads them (no P&L figure is netted of fees). Layout first, on its own, so the two ends cannot drift later.

---

## 2026-11-16 — The ladder's header shows floating PnL beside PnL

- `Widget/LadderWidget.axaml` — the header's second row goes from two columns to three: `Pos:`, `PnL:`, `Flt:`, the
  position column narrowed to `4*` against the money columns' `5*` because a position is a handful of digits where either
  money figure may run to a signed thousands number. Both money labels gained a tooltip saying which figure they are.
- `Widget/LadderWidget.axaml.cs` — `profitFloating` and `profitFloatingBrush` beside the existing total, read from the
  same `Position.Profit` the pass already takes, posted to the UI thread with it. No new read, row, timer or thread, and
  the brush rule is the one PnL already used.
- Why it is worth a column: `PnL:` is `Total`, which is floating plus realized, so a trader holding a position cannot
  tell from it how much of the number the book in front of them is still moving. `Flt:` is exactly that part, and it is
  the one the ladder below it explains.
- Unchanged: holding a position with no quote still shows `NaN` in both money columns, for the reason in Spec.md
  "A flat position with no quote is worth zero, not NaN". GUI only — no wire, shared-memory or C++ impact.

---

## 2026-11-13 — The first snapshot gets its own phase, and stops killing the link

- `Mirror/TcpLink.cs` — no `SendTimeout`. It was the silence timeout, so a write that had not drained in 10 s threw and
  dropped the link; the remote redialled and began the snapshot again. A desk whose snapshot does not fit inside one 10 s
  write window could never converge. That is the ARB desk's log: `Unable to write data to the transport connection:
  Connection timed out`, then a new ephemeral port every second, forever. A blocking write is a peer reading slowly, not a
  dead peer. Liveness stays with the reader, which still fails a silent peer in 10 s, and the `Dispose` that follows throws
  the writer out of its blocked `Write`, so nothing hangs. A peer that truly cannot keep up is still dropped by
  `s_maximumQueuedPackets` — a volume bound instead of a time bound, which is the right shape.
- `Mirror/TcpLink.cs` — `WritePriority`, a second queue the writer drains first and flushes on its own, woken through the
  existing `BlockingCollection` by a zero-length packet so no poll is added. `Mirror/LocalMirror.cs` answers a `Ping` on it.
  Only a packet whose meaning does not depend on its place in the stream may overtake: rows, the heartbeat that closes
  them and a GUI's `AllocatedClientId` are read in order, so a timing probe is the only user.
- `Mirror/RemoteMirror.cs` — `_isSnapshotComplete`, cleared when a link is taken and set by that link's first heartbeat.
  `GetLatency` is now three-valued: `s_noLinkLatency` with no link, the round trip negated while the snapshot is still
  coming down, the round trip once synced. The 10 s heartbeat rule applies only after the snapshot, since until then no
  heartbeat is due. `Provider/RemoteClient.cs` names `s_noLinkLatency` beside `s_silenceTimeout`.
- `Latency[0]` now carries four meanings on one `Duration`: -1 ns no link, -2 ns (`s_brokenLinkLatency`) a link whose
  Local end has stopped publishing, any other negative the snapshot with its own latency, 0 or more a synced link. The two
  faults are kept apart because they are different things to a trader — nobody is dialling in the second case, the link is
  up and the screen is frozen — and collapsing them would have renamed the old "Connection broken" to "Connecting…".
  Four is the ceiling: a fifth state wants a row of its own rather than another sentinel.
- `Widget/Widgets.cs` — "Connecting…", "Connection broken – reconnecting…", "38.214 ms Initializing…", "38.214 ms"; the
  number leads either way, so it keeps the same place on the bar. `Phone/PhoneView.axaml.cs` starts the bar
  before the connect finishes and shows the same text while it runs, so a cold phone start shows all three; `GetText`
  takes a nullable `RemoteClient` for that one case (a GUI mid-snapshot has no client yet).
- Why the number was wrong rather than merely ugly: the latency is the worst round trip, or the age of the oldest
  unanswered ping when longer. Queued behind the snapshot, the Pong measured the snapshot's remaining transfer — 6,497 ms
  on the phone — not the link. Spec.md "The first snapshot has its own phase".
- Residual: what TCP has already been handed cannot be reordered, so the figure during a snapshot is the link's round trip
  plus the socket's own backlog. It reads a little high, not seconds high. Making it exact needs the snapshot budgeted per
  pass (so the socket never holds more than a pass), which is a change to the publish contract and is not done here.
- Not measured yet: the flush at `TcpLink.WritePackets` fires whenever the send queue momentarily empties, which with
  `NoDelay` may be putting the snapshot on the wire as thousands of tiny segments. Left alone deliberately — it is a
  separate behaviour change and wants a measurement first.
- C++ has no Mirror, so there is nothing to align: `cpp/HFT` is `Data`, `Execution`, `Provider`, `Socket`, `Strategy`,
  `Tools`. No cpp alignment report.
- Net +68 lines across six files (88 added, 20 removed), of which `TcpLink`'s priority lane is 31.

---

## 2026-11-12 — Seven more currencies, and the rate array is 32 rows (aligning to C++)

- `Data/Currency.cs` — `Currency` gains `GBP = 7`, `CHF = 8`, `CAD = 9`, `AUD = 10`, `NZD = 11`, `MXN = 12`, `ZAR = 13`,
  appended after `NOK` with nothing renumbered, and `Currencies.s_capacity` goes from 16 to 32.
- Why: this is the C++ side's change, not ours — its patch log of 2026-11-12 and §21 of its
  `csharp_alignment_report_2026-10-12.md` ask C# to carry the same names, numbers and capacity, because the header byte
  and the rate array both cross the Mirror. CME had been keeping about 218 served futures catalog-only for want of a name
  for their currency (GBP 88, CHF 39, CAD 33, MXN 25, NZD 14, AUD 14, ZAR 5). The names are the ISO codes exactly as
  CME's security definition spells them in tag 15, which is what the C++ server reads to stamp the header.
- 16 → 32 now rather than later: fourteen values still fit in 16, but leave room for two, where 32 leaves eighteen. The
  cost of the bigger array is the layout hash, and that is already moving for the currency work itself, which has not
  been deployed — so one deploy covers both instead of two.
- Breaks: `GetLayoutHash()` changes, so the box, the Threadripper relay, every desk and the phone deploy together.
  A server that already holds a 16-row `ExchangeRates` region must have it deleted while stopped — `CreateOrOpenShared`
  refuses to open a region of another length. Production has none (its CmeServer predates the currency work).
- Unchanged on purpose: a mixed-currency spread needs no rule. NKD–NIY is tag 15 `USD` with a USD leg and a JPY leg, and
  a fill posts under its own leg's `InstrumentId`, so `Server.OnFill` (`Provider/Server.cs:744`) already reads that leg's
  instrument and passes that leg's `UsdMultiplier`. Confirmed on this side at the C++ side's request.
- Also unchanged: `Currencies.FromString` still throws on a currency the enum does not name, where the C++ `CmeServer`
  keeps such a contract in the catalog and off the served channels (`CmeServer.hpp:661`). The two are right as they are —
  the C++ server reads one secdef file for the whole exchange and cannot refuse it over one contract, whereas C# only
  builds a header for an instrument somebody is allocating, and silently pricing that one in the wrong currency would be
  worse than refusing it.
- Net +7 lines, one file (9 added, 2 removed).

---

## 2026-11-12 — The ladder's header shows the instrument's trading status

- `Widget/LadderWidget.axaml` — the header becomes two rows: the instrument picker and the trading status on the first,
  the position and PnL on the second. The picker takes 7/13 of the first row, up from 5/13 of a three-column row, so a
  symbol as long as "MBT Nov26" no longer runs under the ComboBox's chevron. The second row costs 10 px, not 22: the
  Fluent ComboBox asks for 32 px of height, which is more than the one line of text in it needs, so the picker is held to
  `MinHeight="24"` and the two rows sit 3 px apart. Measured: the header is 55 px tall, where one row of it was 65.
- `Widget/LadderWidget.axaml.cs` — `Refresh` reads `Instrument.Header.TradingStatus` in the step that already gathers the
  position and PnL, and posts it with them; `GetTradingStatusBrush` gives it a traffic light (green `Open`, amber
  `Auction`, red `Halted`, gray otherwise), four brushes held like the Message Efficiency widget's but at full strength,
  since these colour text rather than a cell.
- `Workspace/Workspace.axaml` — "Ladder" in the Widgets menu, between Orders and Send Order. A ladder could only be
  opened by right-clicking an Instruments or a Positions row, both of which hand it an instrument; from the menu it opens
  empty with its picker already filled, which is how the phone has always opened one. `Widgets.NewWidget` already knew
  the key, so nothing else changed.
- Why in the widget and not the frame's title bar, which was the first design: the phone hosts widgets without a
  `WidgetContainer`, so a title-bar status would never show there. Spec.md "The ladder shows its instrument's trading
  status". The desk frame still shows the bare symbol.
- No new timer, thread or channel: the ladder's refresh already ran at 100 ms. One byte compared and one enum name taken
  per pass, beside the full book copy the pass already makes.
- Unchanged on purpose: a pass that returns early because the book row is unwritten (a Mirror refilling it) skips the
  status as it skips the position and PnL — the widget is stale as a whole in that window.
- Net +28 lines across the three files (51 added, 23 removed; most of the XAML's removals are the picker block
  re-indented into the first row's grid).

---

## 2026-11-12 — A flat position with no quote is worth zero, not NaN

- `Provider/Position.cs` — `Profit`'s two branches collapse to one: take the mid if there is a quote and `NaN` if there
  is not, then let `GetProfit` answer, since it already returns 0 for `quantity == 0` before it reads either price.
- Why: `TryGetQuote` is false for any instrument that is not `Open`, so every closed one returned `Total` and `Floating`
  as `NaN` even when the client was flat in it. One such row made the positions widget's total read "PnL: NaN" overnight.
  The widget was innocent — it sums what the library hands it. Spec.md "A flat position with no quote is worth zero".
- Unchanged on purpose: holding a position in a closed instrument still gives `NaN`, which is honest — it cannot be
  marked. The `IsEmpty()` branch above has the same flaw and was left alone; nothing was seen taking it.
- Net −5 lines, and a copy-and-override pair removed.

---

## 2026-11-12 — Every profit figure is USD, whatever the contract quotes in

- `Data/Currency.cs` (new) — the `Currency` byte enum (USD 0, USc 1, JPY 2, EUR 3, CNH 4, SEK 5, NOK 6), the
  `ExchangeRate` file record, and `Currencies` with the rate array's capacity and the catalog-string parse.
- `Data/Instrument.cs` — `InstrumentHeader.Currency` at offset 72 of its fixed 128, so no existing offset moves;
  `Instrument.UsdMultiplier` = multiplier × its currency's rate, read live; `GetValue` goes through it. Each instrument is
  handed its rate row at construction, as it already is its header row.
- `Provider/Context.cs` — `<server>/ExchangeRates`, a `SharedArray<double>` of 16 rows by `Currency` value, created last;
  `GetExchangeRate`; the startup load (USD and USc seeded, then whatever `.exchangerate` files exist, last line each);
  `ThrowIfExchangeRateIsNotValid`, called there and at `AllocateInstrument`, never on the read path.
- `Provider/Server.cs`, `Execution/Order.cs`, `Widget/TransferPositionDialog.axaml.cs` — every `OnFill` takes the
  converted multiplier, so `RealizedProfit` banks in dollars at the rate that applied when it was earned.
- `Simulator/ServerSimulator.cs` — stamps `Currency` from the catalog; a spread takes its legs', which are the source of
  truth, so no spread definition has to carry one.
- `Widget/InstrumentHeadersWidget.axaml[.cs]` — a Currency column beside Multiplier.
- Why: `GetProfit` was `(sell − buy) × Multiplier × quantity` and a multiplier is in the contract's own currency. NIY read
  ¥2 500 a tick as "2 500" beside MNK's $2.50, and the desk total added them. Spec.md "Every profit figure is USD".
- Unblocked: NIY, MNI and TPY can be allocated; the Databento catalog already labels them `JPY`, so no catalog edit is
  needed, only a `JPY.exchangerate` file in the server's folder.
- NOT fixed, and it is a catalog bug: the grains (ZC, ZS, ZW, ZL, MZC, MZL, MZS, MZW, HRS) are quoted in cents a bushel
  but the Databento catalog labels them `USD`, where the Refinitiv catalog labels them `USc`. `USD` has rate 1.0, so they
  compute exactly what they did before — still 100× too big. The fix is one field in the Databento import.
- Breaks: `GetLayoutHash()` changes, so the box, the Threadripper relay, every desk and the phone must deploy together.
- Residual: a replay values its yen at the file's newest rate, not its own date's. Nothing writes `Currency` on the C++
  side yet, so a C++-fed server prices everything as USD until it does — do not allocate NIY, MNI, TPY or a grain there
  until `cpp_alignment_report_2026-11-12_currency.md` is ported.
- Verified: a harness drove the real `ServerSimulator` with MNK, MNI and ZC from the catalog. MNI one tick $1.6129 (not
  250), MNK $2.50 unchanged, the two sum to $4.1129 (was 252.50); ZC ×50 (was ×5000); a round turn banks $64.516 (not
  ¥10 000); with no JPY file the allocation is refused and the server stays usable; with an empty one it refuses to start.

---

## 2026-11-11 — Adrian's desk reaches the box through the Threadripper, with the box as its fallback

- `Publish/RiskDesk/Templates/Adrian/MirrorConfig.json` — `ConnectAddresses` is now the Threadripper's relay port
  (`100.86.63.127:27794`) then the box (`100.119.146.54:27793`), in that order of preference.
- `Publish/RiskDesk/Templates/THREADRIPPER/MirrorConfig.json` — `RelayIPWhitelist` gains `100.125.122.28` (adrian-laptop)
  beside `100.99.246.93` (emils-s22); the relay admits only the addresses listed there.
- Why: one fewer direct session on the box. The relay runs the same `LocalMirror` class the box does, so it serves a desk
  as readily as a phone. Spec.md "Relay: a desk serves its copy onward".
- Cost: availability, not latency. His desk depends on the Threadripper's Mirror running, and a fallback is kept until it
  dies, so a Threadripper restart slower than the 2 s connect timeout leaves him on the box until his next restart.
- Templates only: `Publish.ps1` copies Templates into Staging, so this reaches Adrian on the next publish and install, or
  he edits the one line in his own `MirrorConfig.json`. Config only, no code.

---

## 2026-11-11 — The simulator marks each product's front month for the whole run

- `Simulator/ServerSimulator.cs` — `SetFrontMonths`, on `Clock.Started` from `Connect`, groups the loaded futures by exchange
  and root, drops any contract matured before the run began, sorts each product's maturities, marks the nearest front, and adds
  one `Clock` reminder per later contract at its predecessor's maturity to hand over, stopping at `Clock.End`: a reminder past
  the run's end never fires, and `RunSimulation` takes the earliest pending one as its next stop, so it would drag the final
  tick past `End`. `SetFrontMonth` writes the header as the scheduled tick-size change does (read the row, change the copy,
  write it back); `GetMaturityDate` is the lookup over the details map.
- Why: nothing wrote `FutureHeader.IsFrontMonth`, so every group scored at a tenth (the entry below). Deciding it at allocation
  would depend on the order the details search returned files in, and searching siblings at each roll would re-derive an
  ordering the start of the run already had. Simulator/spec.txt "The Front Month Is Marked for the Whole Run".
- Accepted: the handover is at expiry where CME's lead month moves several days earlier, and live takes CME's own Y/N flag, so
  a backtest and a live day can disagree in a contract's last week.
- Small refactors: `using System.Collections.Generic` added, so `SessionManagerByExchange` and `legDetailsList` drop the
  fully-qualified names they carried for want of it. Code: +64 lines net, simulation only.

---

## 2026-11-11 — Message efficiency charges the full weight only for a lead-month outright

- `Execution/RateLimit.cs` — `CMEGetWeightedMessage.GetWeightedMessage` takes `isFrontMonthOutright` and applies the MEP's
  ×0.1 when it is false, as it already did outside 07:00-16:00 CT. `MessageEfficiency.CanSend` and `Send` pass it through.
  `EMTWeightedMessages` is unchanged: the EMT weighs every hour and every month alike.
- `Data/Instrument.cs` — `InstrumentHeader256.IsFrontMonthOutright()`, true only for an `InstrumentType.Future` whose
  `FutureHeader.IsFrontMonth` is set, so a spread answers false by construction (`AsFuture` would throw on one).
  `Instrument.IsFrontMonthOutright` is the one-liner over it.
- `Provider/Client.cs` — `OnOrderTarget` reads the instrument once and passes both its `ProductGroupId` and the flag.
- Why: CME scores a message from three weight tables (its document, section 3), amend 1 / cancel 3 only for a lead-month
  outright in regular hours and a tenth for a back month or a spread at any hour. Reading the hour alone scored a
  back-month or spread day ten times what CME scores it, so a strategy quoting one met its tier at a tenth of the real
  allowance. Spec.md "The lead month carries the full weight".
- Residual: nothing writes `FutureHeader.IsFrontMonth` yet, so every instrument answers false and every group scores at a
  tenth until the feed sets it. C++ report P47. Hot path: no allocation, one byte load and one branch per send. Code: +10 lines.

---

## 2026-11-07 — Every ring has eight channels per direction; a region of another length is refused

- `Socket/Socket.cs` — `SocketChannel.ChannelLengths`, one constant array (eight channels per direction, one hugepage each,
  `ChannelLength`), replaces `BuildChannelLengths(CoreGroupIds)` and the two equal lengths `AdminChannelLength` and
  `ExecutionChannelLength`. Callers: `Client`, `Server` (the audit and ServerStrategy sockets, and its per-group arrays are sized
  `ChannelCount`), `AlertManager`, `RemoteClient`.
- `Tools/Memory.cs` — `CreateOrOpenShared` grows only a new, empty file; an existing region of another length throws, naming
  both lengths and the cure.
- Why: Metals was added on 2026-11-06 with the server restarted mid-week. The server and Logging rebuilt every known client's
  ring from the week's `Clients` record (five channels per direction), while each reconnecting client built six from the new
  header; nothing compared them. The sixth channel, MGC's risk-limit requests from the ARB desk, landed in the server's first
  reply channel, and every reply a reconnected client read was one channel off. Spec.md "The ring's channel layout is constant".
- Transition: stop every process that maps the rings (GUIs and strategies, the Mirror, Logging, the server), delete the rings
  under `/dev/hugepages`, move the week's `Clients` file aside, start again. C++ report P46. Code: -8 lines.

---

## 2026-11-06 — One Avalonia version for the desks and the phone; the phone build fails on a mismatch

- `Directory.Build.props` — `AvaloniaVersion` (12.1.5), read by `GUI.targets` for the core, Desktop, Fluent and Inter packages and by
  `Phone.csproj` for Avalonia.Android. The DataGrid (12.1.2) and Diagnostics (11.3.22) keep numbers of their own: they are released apart.
- `Phone/Phone.csproj` — `ThrowIfAvaloniaAndroidVersionDiffers`, after the packages resolve: the build fails when the resolved
  Avalonia.Android version differs from the resolved Avalonia core, naming both and the one place to set the number.
- Why: the 2026-11-06 Visual Studio upgrade raised Avalonia to 12.1.5 by writing override blocks into Chart, Widget and Workspace
  (GUI.targets, the owner, stayed at 12.0.1) and left Avalonia.Android at 12.0.1. The phone pulls the core through Widget, so its
  APK carried Avalonia 12.1.5 with Avalonia.Android 12.0.1, whose TopLevelImpl then failed to load at activity start ("app keeps
  stopping"; TypeLoadException, VTable setup failed). NuGet did not object: Avalonia.Android asks for the core "12.0.1 or newer".
  The override blocks are deleted and the versions live in GUI.targets. An upgrade through Visual Studio will write overrides
  again; from now on that fails the phone build instead of the phone.

---

## 2026-11-06 — A Remote dials its addresses in order of preference; the phone falls back to the box

- `Mirror/TcpLink.cs` — `DialTcpLinks` keeps one link: with none live it tries `ConnectAddresses` in order every second and
  keeps the first that answers until it dies, then starts the order again. Before, every address got a link of its own,
  so two addresses could not be listed (each new link replaces the live one and the box cancels every remote order).
- `Phone/MirrorConfig.json` — the Threadripper's relay port first, the box's port second: the box carries a session of its own
  for the phone only while the Threadripper is down. The box's whitelist already lists both phones.
- Why no switch back when the preferred address recovers: a new link replaces the live one and cancels the phone's orders;
  the fallback stays until it dies or the app restarts.
- Spec.md "Dialling in order of preference"; the relay section no longer says a phone cannot reach the box. Code: -2 lines.

---

## 2026-11-06 — The phone picks its view: the server or a connected strategy

- `Phone/PhoneView.axaml`, `Phone/PhoneView.axaml.cs` — a view picker above the widget picker: "Server", then each strategy
  connected to the server, read from the copy's client headers when the picker opens (the phone syncs no folders, so a desk's
  directory list is not there). A pick reconnects the GUI under the picked principal: the restart rebuild without the context
  renewal, so the box starts a stand-in under that strategy exactly as for a desk's strategy window. The connect guard
  `_isRebuilding` is now `_isConnecting` and is set inside `ConnectAsync`, so the first connect, a rebuild and a view change share it.
- `Provider/Context.cs` — `ServerContext.GetClientName(clientId)`: a client's directory from its socket header, `ServerStrategyName`
  for strategy 0. Replaces the same lookup written out at the allocation seed and in `TransferPositionDialog.NewTransferBooks`;
  the phone's picker is its third caller. C++ report P45.
- Why: the phone opened its one client under the server's name and could show nothing but the server workspace, while a desk's
  strategy windows already work over the Mirror: the phone lacked only the principal's name.
- Residual: a strategy that leaves stays listed until the app restarts; its pick says "connect failed: … Client not connected".

---

## 2026-11-04 — Latency probes run only while something listens

- `Tools/Latency.cs` — the public static `Enabled` flag is deleted. A probe constructs as a no-op while `OnFlush` has no
  subscriber; Dispose keys off the probe's own skipped state (`_recordIndex < 0`), not a flag that can flip between open and close.
- Why: the flag was true by default and nothing ever set it false, so every probe (two per `Client.ReadSocket` pass, one per
  `Position.TryGetQuote`) read the Stopwatch clock and wrote a record that, outside `Testing/Strategy.cs`, nobody read. A
  backtest with no subscriber paid 0.9 s a day for it; a live client pays the same two probes on every empty poll.
- Verified (scratchpad `makerfill`, MBT Jul26, 2026-07-01): every count identical; client bucket 4.8 s → 3.9 s (about 47
  million probes at ~20 ns). Testing's plot keeps its probes because it subscribes. C++ report P44. -2 lines.

---

## 2026-11-04 — Nothing writes ServerHeader.Timestamp; a simulated Workspace's clock follows the newest book

- `Simulator/ServerSimulator.cs` — `OnTickTock` no longer takes the ServerHeader lock to store the simulation time on every
  pass of the clock (19.5M a day), and the once-a-minute reminder that existed only to move that clock in a quiet market is gone.
- `Workspace/Program.cs` — a Workspace run in simulation mode sets `Clock.Begin` and offers `Context.GetLatestMarketDataTimestamp()`
  (the newest book NIC time, what its top bar already shows since P34) instead of the header's timestamp.
- `Provider/Allocate.cs` — `ServerHeader.Timestamp` stays for the layout, marked unused.
- Why: a seqlock acquire, store and release on every tick, for a reader that already had a better clock.
- Verified (scratchpad `makerfill`, MBT Jul26, 2026-07-01): every count identical but for the minute ticks (19,475,027 →
  19,473,593 ticks); the day 11.6-11.9 s → 11.3 s. Layout unchanged; C++ report P43. -10 lines.

---

## 2026-11-03 — A queue-position change caused by a market event carries that event's timestamp

- `Simulator/ServerSimulator.cs` — `InstrumentSimulator.BeginRecordedEvent` / `EndRecordedEvent` (was `SetLastRecordedNicTimestamp`)
  bracket a recorded event's application at `ExchangeSimulator`'s three entry points; while one is applied, `NewEngineNicTimestamp`
  returns that event's NIC time, so the `AheadOfOrder` the event causes leaves with the event's market data, as the maker fill it
  causes already did. Outside an event the lookahead stamp is unchanged.
- Why: stamped with the next event's latency, the queue-position update sat ahead of the same event's maker fill in the
  instrument's in-order queue and held the fill whenever the next event was the slower: 233 fills on the makerfill day, up to
  402 us (next 667 us against own 265 us) after the trade print they belong with.
- Verified (scratchpad `makerfill`, MBT Jul26, 2026-07-01): order states read after their NIC time 233 → 0; of 968,428 engine
  messages none before the previous print or after the next; 10,957 maker fills all with a print's stamps; the day 10.9-12.0 s.
  Simulator/spec.txt "Engine Messages Lag as the Feed Does". Simulator only: nothing to port. +8 lines.

---

## 2026-11-03 — The simulated server's replies to a target reach the client at once

- `Provider/Server.cs` — `ReadExecution` returns true if it read anything (one local bool; the simulator is its only caller).
- `Simulator/ServerSimulator.cs` — `OnInterject` offers `Clock.Now` when `ReadExecution` read something, so the clock ticks
  once more at the same instant and the client reads what the server wrote back on reading the target: the InFlight for every
  Create, and the Rejected state and reject for a Create the server's own risk layer refuses. A re-tick only follows a read, and
  a read only follows a client write, so it cannot spin. `FromClientToExchange_OrderTarget`'s own offer of the target's
  exchange time (2026-10-23) is redundant on that pass, where the exchange simulator offers its queue head: removed.
- Why: those writes make no exchange trip, so nothing offered the clock a time for them; an accepted Create's InFlight waited for
  the exchange arrival and a refused Create's states waited for the next event of any kind (1.49 s once on the makerfill day,
  a rate-limit refusal in a quiet market). Exchange-side rejects were never affected: they ride the execution FIFO with a NIC time.
- Verified (scratchpad `makerfill`, MBT Jul26, 2026-07-01, with and without the re-tick): order states read after their NIC time
  88,264 (longest 1.49 s) → 233 (longest 402 us); bounds and fills unchanged; 783,607 same-instant ticks among 18,333,990
  (4.5% more); the day 10.2-11.0 s → 11.3-11.6 s. Simulator/spec.txt "A Target Wakes the Clock at Its Exchange Time". Nothing
  on the wire; the C++ server's `ReadExecution` need only return the same bool if its simulator is ported. +7 lines.

---

## 2026-11-03 — The simulated matching engine's messages lag as the feed does, not a fixed 10 us; DataSimulator merges the file queues themselves

- `Simulator/ServerSimulator.cs` — `InstrumentSimulator.NewEngineNicTimestamp` stamps what the engine sends itself (OrderStates,
  rejects and AheadOfOrder through `ServerSimulator.NewEngineClientNicTimestamp`; taker fills; the book republish after a user
  order) with the feed's latency at that moment, read on the line from the previous recorded market event's latency
  (`BeginRecordedEvent`, from `ExchangeSimulator.OnMarketByPrice`, `OnMarketByOrder` and trade ticks only) to the next's
  (`DataSimulator.TryPeekNext`): computed as the previous event's NIC time moved towards the next's by the fraction of the gap
  that has passed, so the message lands between the two NIC times. One neighbour's latency when only one is known; the fixed
  `FromExchangeToNicLatency` with neither and under `OverrideNicTimestamp`. The outbound path is unchanged.
- `Simulator/DataSimulator.cs`, `Data/TickQueue.cs` — `PriorityTickQueue` (a merged ring filled ahead of time from the file
  queues, which hid each instrument's next event) is replaced by `TickMerge`, a priority queue of the file queues keyed by each
  front's exchange time; `OnTickTock` copies the event in hand into `_eventBuffer` and dequeues it before dispatch, so every file
  queue's front is the event behind it; `TryPeekNext(instrumentId)` is the earliest front among an instrument's files.
- Why: with maker fills stamped at their trade's recorded NIC (entry below), a cancel acked 10 us after the match waited in the
  instrument's in-order queue behind the fill (up to 141.8 ms on the test day), and a fixed 10 us was unrelated to the feed's
  real latency. Two forms were tried and rejected: the previous event's latency alone (a lag seen before a quiet gap put a
  message after the next event, which the feed delivered in less), and the next event's latency alone bounded below by the
  previous event's NIC time (within the bounds, but a message sent just after an event was pinned to that event's NIC time).
- Verified (scratchpad `makerfill`, MBT Jul26, 2026-07-01 full day, final form with the two entries above): of 1,453,538 engine
  messages none arrived before the trade print before it or after the one after it; all 9,461 maker fills match a print; taker
  fills' NIC minus exchange time 80 us min, 347 us median, 68.5 ms max; no order state read after its NIC time; the day
  11.6-11.9 s. Scratchpad `mergecheck` (two MBT contracts, four files, 8,410,969
  events): the same order byte for byte, merge alone 1.6 s against 1.8-2.0 s, the day 10.2-10.8 s against 15.2-15.4 s.
  Simulator/spec.txt "Engine Messages Lag as the Feed Does". Simulator only: nothing to port. -10 lines.

---

## 2026-11-03 — A simulated maker fill carries its market event's exchange and NIC timestamps

- `Simulator/ServerSimulator.cs`, `Simulator/OrderManager.cs` — `OrderManager.OnTrade` passes the triggering trade's TickHeader to
  `Make`, and `FromExchangeToNicToClient_Fill` stamps the fill (its OrderState and every leg fill) with that event's exchange time
  and the NIC time the event itself is delivered at. `NewClientNicTimestamp` is now the one formula for the delivered NIC (book
  updates and trade prints used two copies of it). Taker fills pass the same stamps as before (`Take`: Clock.Now and Clock.Now +
  FromExchangeToNicLatency), unchanged while the user decides on them.
- Why: a maker fill was stamped match time + 10 us (MicroOutright) and so reached the strategy ahead of the market data showing
  the trade, by the data's whole capture latency: overly optimistic.
- Verified (scratchpad `makerfill`, MBT Jul26, 2026-07-01 full day, under %TEMP%, no Logging server): maker fills' NIC minus
  exchange time went from exactly 10 us to 80 us min, 229 us median, 64.7 ms max, and all 20,877 maker fills carry the exchange
  and NIC times of a trade print (before: none of 18,831); taker fills stay at exactly 10 us. Simulator/spec.txt "A Maker Fill
  Carries Its Market Event's Timestamps". Simulator only: nothing to port. +8 lines.

---

## 2026-10-31 — The ServerStrategy is saved through a socket of its own, not a separate link

- `Provider/Server.cs` — strategy 0 gets a client socket of its own at startup (`ServerStrategyName`, a strategy's channel
  layout, built Detached by `CreateDetatchedClient`, announced to Logging on `.server`), so the server's ordinary writes to its
  channel land and Logging taps and files them like any strategy's. The third Logging link `<ServerStrategyName>.audit` and
  `WriteToBook` are gone; `OnFill` and `WriteTransferFill` write plain `WriteToExecution` again (no compare on the fill path);
  the first allocation of an instrument sends strategy 0 the admin reply that names its files. Why: the user's choice, the
  existing protocol with no special case. Not raised through `OnClientAllocated`, so no subscriber can record it as a client.
- Verified in scratchpad `transferrig` (its stand-in Logging taps clients announced on `.server` into the real `AuditWriter`,
  as `OnChildSubscribed` does): strategy 0 announced first, under its own directory; a transfer of 1 of its 2 lots wrote its
  Transfer fill and +1 row there; a restart on those files loaded it at +1 @ 6810.25. C++: P41 rewritten. −8 lines.

---

## 2026-10-30 — The ServerStrategy's fills and position are saved, so it survives a server restart

- `Provider/Server.cs` — a third link to the Logging server, `<ServerStrategyName>.audit` (`_serverStrategyAudit`), which Logging's
  `AuditWriter` files under strategy 0's directory as it files a strategy's tap. `WriteToBook` sends a book's own fill and
  position row to the strategy's execution channel, or for strategy 0 to this link (`OnFill`, `WriteTransferFill`);
  `OnAllocateInstrument` writes each allocation to it too, so the files carry their symbols. Hot path (`OnFill`): one more
  compare per write, no allocation.
- Why: strategy 0 has no client, so its writes were dropped and its position file never written; it started flat at every
  server start. On 2026-10-29 three manual exits booked to it vanished at the next restart, leaving the strategy showing the
  positions they closed. One-off restore for that: scratchpad `positionfix/restore_server_book.sh` writes strategy 0's three
  positions and fills on the box, after which a server workspace transfers them to the strategy.
- Verified in scratchpad `transferrig` (its stand-in Logging hands this link to the real `AuditWriter`): the link connects,
  a transfer of 1 of the ServerStrategy's 2 lots wrote its Transfer fill and its +1 row under strategy 0's directory, and a restart
  on those files loaded the ServerStrategy at +1 @ 6810.25. C++: P41, no lockstep. +19 lines.

---

## 2026-10-30 — The transfer dialog picks its instrument, resizes, and lines up its preview

- `Widget/TransferPositionDialog.axaml(.cs)` — the instrument title is a dropdown of every instrument the server trades,
  opening on the row's; picking another refills both books, the quantity and the price (`SetInstrument`). The window resizes
  (`CanResize`, `MinWidth` 380). The preview is a grid (name, before, →, after, realizes) instead of space-padded text, so its
  columns line up whatever the books' names: "Crypto_Testing_Production" (25 characters) overflowed the 22 the text padded to.
  Verified in scratchpad `transferrig` with a second contract and a 27-character strategy name: switching to ES Mar27 refilled
  the books, its transfer's four fills all carried Mar27's instrument id, and the dialog stretched to 680 × 420. +33 lines.

---

## 2026-10-30 — A position transfer moves both books under both locks

- `Provider/Server.cs` — `OnControlTransferPosition` locks the from row and the to row before moving either, applies both
  fills, and releases in reverse, then records each fill (`WriteTransferFill`); `ApplyTransferFill` is gone. Why: each row was
  moved under its own lock in turn, so a reader between the two saw one book moved and the other not, and the books no longer
  summed to the firm's row. Cost: one more row lock held for one position update, a few nanoseconds, no allocation. C++: P40
  updated. +5 lines.

---

## 2026-10-30 — A server workspace transfers a position between books

- `Widget/PositionsWidget.axaml.cs`, `Widget/TransferPositionDialog.axaml(.cs)` (new) — in a server workspace only, a
  position row's menu offers "Transfer Position…": From and To side by side (the ServerStrategy or a strategy trading the
  instrument, never a GUI), each with its position, then Quantity in lots and Price with Avg and Mid, a preview of both books
  after when the check passes; Transfer does nothing when it fails. Re-reads the rows four times a second.
- `Provider/Allocate.cs` — `ControlType.TransferPosition` (202), `ControlTransferPosition` with `NewTransferFill`.
  `Data/Series.cs` — `FillType.Transfer` (3).
- `Provider/Context.cs` — `CanTransferPosition`, the one check the server enforces and the dialog applies.
- `Provider/Server.cs` — `OnControlTransferPosition` on the CoreGroup thread: two Transfer fills at one price, each applied to
  its book's row and recorded as a fill is (execution channel and audit); the firm's row, the exchange and every count
  untouched; a request the check refuses returns early, silently (refusal messages, their enum and the throw removed the same
  day at the user's request; error handling to come).
- `Provider/Client.cs` — `ManualClient.OnControlTransferPosition`; `Client.OnFill` skips message efficiency for a Transfer
  fill (one byte compare on the fill path, no allocation); `ManualClient.IsGuiName`, with `TryParseRemoteGuiName` now sharing
  its suffix parse (`GetGuiSuffixIndex`), behaviour unchanged. `Provider/RemoteClient.cs`, `Mirror/LocalMirror.cs` — the
  call through the Mirror. `Logging/LoggingServer.cs` — the request in a GUI's audit.
- Why: exits booked to the ServerStrategy by mistake (MBT and MET, 2026-10-29) needed a server stop and a file edit to undo, and
  a strategy's open position could not be handed to another strategy.
- Verified in scratchpad `transferrig` beside the server and from a remote desk through both Mirrors (Spec.md "Position
  transfer"). Found on the way: the ServerStrategy's position is never filed, so it starts flat at every server start (noted in
  Spec.md, not changed). C++: P40, in lockstep. +402 lines (dialog 213).

---

## 2026-10-28 — The THREADRIPPER and Adrian desks reach the CME box over Tailscale

- `Publish/RiskDesk/Templates/Adrian/MirrorConfig.json` — dials the box's Tailscale address `100.119.146.54:27793` (was:
  listening on 27793 for the box's public address). `Templates/THREADRIPPER/MirrorConfig.json` (edited by
  hand) dials the same address, the VPN one kept in a comment. Why: the TNS VPN drops constantly, and each drop closes a
  desk's stand-ins, which cancels its remote orders. Both configs load and pass `MirrorConfig.ThrowIfInvalid`. Needs on
  the box: each desk's Tailscale address in the Local Mirror's `IPWhitelist`, and Adrian's address dropped from its
  `ConnectAddresses`. Spec.md "Setting up a remote desk".

---

## 2026-10-28 — A spread leg on another product keeps its product in the spread's name

- `Data/Symbology.cs` — `LeggedSymbology` writes a leg on the spread's own root as before ("+2026-10-30") and a leg on
  another root as its signed weight, a space and its own ticker: `Spread XCME SR1 +2028-04-30 - ZQ 2028-04-30`, short
  `SR1 +Apr28 - ZQ Apr28` (was `SR1 +Apr28 -Apr28`). `FromString` reads a token too short for a date as such a leg's sign
  and weight, followed by its root and date. Why: the Symbol names an instrument's risk-limit, position and fill files, and
  893 names on CME_Production were shared by two or more spreads; now 127, all instruments the header cannot tell apart
  (Spec.md "Spread names"). Calendar spreads keep their names. All 91,894 production spreads round-trip through FromString.
  Breaks: a file under a renamed spread's old name (3,882 spreads with a leg on another root) is no longer read. C++: P39,
  in lockstep. +11 lines.

---

## 2026-10-28 — A remote desk names every spread, not "?" for the ones whose legs arrived late

- `Workspace/Workspace.axaml.cs`, `Phone/PhoneView.axaml.cs` — `Connect` warms the symbol strings after `ManualClient.Open`,
  not before. Why: the Remote Mirror copies the server's headers row by row (149,402 on CME_Production) and lets GUIs attach
  only once the copy is complete; a Workspace started with it warmed against the partial copy, and a spread whose legs had not
  arrived cached "?" until the Workspace closed. Seen on the THREADRIPPER desk: SR1 spreads 18 to 25 (legs from header 35467
  up) showed "?", SR1 spreads 0 to 17 (legs up to 35458) were named; the same rows read later all name correctly. 0 lines.

---

## 2026-10-28 — A widget restored after a minimise keeps its height

- `Widget/WidgetContainer.axaml.cs` — `OnMinimizeClick` keeps the frame's height in `_restoredHeight` when it minimises and puts
  it back on restore (was: `Height = NaN`, then a fixed 400 when that came out small, so every widget returned at 400).
  Verified on a desk Workspace: Positions at 400 px, minimised, restored at 400. A layout saved while a widget is minimised
  still records the title bar's 32 px (no minimised state saved; not changed). −7 lines.

---

## 2026-10-27 — The phone shows a widget's title bar in a strip of its own

- `Phone/PhoneView.axaml(.cs)` — under the green bar, a strip on a desk title bar's background (#F3F3F3) holds the shown
  widget's `TitleBarContent` (Positions: Resume/Pause All and the total PnL), hidden for a widget with none. Why its own strip:
  the PnL is green or red, unreadable on the green bar. Verified on the S22+: Positions shows "PnL: 77.63" in green. +8 lines.

---

## 2026-10-27 — Positions shows its total PnL in the title bar

- `Widget/PositionsWidget.axaml(.cs)` — after the Resume/Pause All buttons, "PnL:" and every row's Profit added up, refreshed
  with the rows (100 ms) and coloured by its sign as the ladder's PnL (`Palette.GetSignBrush`). A row whose Profit is NaN (no
  price yet) makes the total NaN rather than hiding it. +12 lines.

---

## 2026-10-27 — The phone app turns with the phone

- `Phone/MainActivity.cs` — no `ScreenOrientation = Portrait`: the app follows the phone's rotation (auto-rotate on). The
  activity already kept itself across orientation and size changes (`ConfigurationChanges`), so a turn resizes the view and
  the relay link stays up. −0 lines.

---

## 2026-10-27 — Json finds a context Mono has not registered yet

- `Tools/Json.cs` — `MutableResolver.GetTypeInfo` looks twice: when no registered context knows the type, it runs the type's
  module initializer (`RuntimeHelpers.RunModuleConstructor`, a no-op where it already ran) and looks again. Why: Mono (the
  phone) runs a module's initializer, which registers its generated context, only once a method of that module runs, not when
  a type is first named; the phone's Release app read its built-in config with `Json.Deserialize<MirrorConfig>` before any
  Mirror method ran and failed `NoMetadataForType, Mirror.MirrorConfig` (the Debug app read it through
  `MirrorConfig.LoadOrCreate`, a Mirror method). Verified: the NativeAOT desk Workspace still restores its layout and ladders.
  +12 lines.

---

## 2026-10-27 — The publish builds the phone app, its config built in

- `Phone/MirrorConfig.json` (new): the phone's config, dialling the Threadripper's relay `100.86.63.127:27794`, built into the
  APK as an Android asset (`Phone.csproj`); `PhoneView.Start` reads it from the assets instead of the external files folder.
  Why: every phone (mine, Adrian's) dials the one always-on relay, and Android gives no way to hand a phone a file in the
  app's folder without USB debugging. A phone is admitted by its Tailscale address in the THREADRIPPER template.
- `Publish/RiskDesk/Publish.ps1` step 8: publishes the Release APK once, `Staging\HFT.apk`, signed with this PC's Android
  debug key (the Debug builds' key too, checked: same SHA-256), so a newer APK installs over the old one. Installing: send the
  file to the phone, tap it, allow "install unknown apps" once. `TrimmerRootAssembly Widget` takes `RootMode="All"` (the
  Android trimmer requires it). Verified: the Release APK builds (48 MB). +8 lines.

---

## 2026-10-27 — The THREADRIPPER desk template relays to the phone

- `Publish/RiskDesk/Templates/Production` renamed `THREADRIPPER` (by hand: the desk that runs on this PC); its `MirrorConfig.json`
  adds `"RelayListenPort": 27794, "RelayIPWhitelist": ["100.99.246.93"]` (the S22+'s Tailscale address). The phone's config
  dials `100.86.63.127:27794` (the Threadripper's). Spec.md "Setting up a remote desk".

---

## 2026-10-27 — Every ladder picks its instrument in its header

- `Widget/LadderWidget.axaml(.cs)` — a ComboBox in the header lists the primary client's instruments (the server's `Instrument`
  objects, so the pick is the ladder's own `Instrument`; the ones not listed yet are added each time it opens, so one allocated
  since is there) and `SetInstrument` selects the ladder's. A ladder added without an instrument (a desk's Add Widget, the
  phone's picker) shows one once picked; Instrument Headers' Open Ladder and a restored layout preselect it. The header is one
  row split 5:3:5 that follows the widget's width: the picker on the left, Pos and PnL each centred in
  its share, PnL's the larger (its value is the longer). The picker draws its symbol by a compiled binding (`x:DataType`
  Instrument): a reflection binding showed blank in the published, trimmed desk. Its symbol may run to 18 px from the picker's edge and the
  arrow sits 4 px from it (two styles on the Fluent template's named parts: the theme reserves a fixed 32 px arrow column and
  has no setting for it). All three shrink with the widget (no minimum: a very narrow one ends the symbol in "…"). The frame's title is the instrument's symbol and follows a pick
  (`WidgetContainer.ShowTitle`). The centre-lock toggle is gone (`_isCenterLocked`, `OnLockCenterChanged`, its styles): a ladder centres once
  when it shows. Desk and phone alike. Net −8 lines; the phone's own instrument picker of the same day is gone again (−20).

---

## 2026-10-27 — The phone app: `Phone/`, a desk in one process on Android

- `Phone/` (new, not in `HFT.slnx`): `Phone.csproj` (net10.0-android, Avalonia.Android 12.0.1, every library referenced
  without the Android runtime identifiers), `MainActivity.cs` (Avalonia 12's `AvaloniaAndroidApplication<App>` and a
  plain `AvaloniaMainActivity`), `App.axaml` (the desk's light Fluent theme), `PhoneView.axaml(.cs)`: the Mirror loop on a
  thread over in-process memory, the GUI client opened off the UI thread, one widget at a time from a picker, the clock
  and latency bar, the server-restart rebuild. `Widget/Widgets.cs` (new): `Widgets.NewWidget` (the widget table) and
  `LatencyText` (the latency rule), moved out of `Workspace.axaml.cs` so both heads share them (−27 lines there).
  Spec.md "The phone". About +190 lines plus 55 moved.
- The phone hosts the widgets a menu opens: `PhoneView : IWidgetHost` (`AddWidget` shows the widget in place of the one shown)
  and `Widget.AddToHost` finds the nearest `IWidgetHost` above a widget (was: the Window, which a phone has none of, so the
  menu items did nothing there). Instrument Headers' long-press menu opens a ladder and Send Order on the phone as on a desk;
  its orders are a desk GUI's, cancelled by the box when the session ends. `FastLadderControl` opens its right-click menu on
  Avalonia's Holding gesture too (a touch has no right button; a tap only selects a tick). The Ladder is in the widget picker
  too. Supersedes "no Send Order, no Ladder". +33 lines.
- Toolchain on this PC: the .NET Android workload, the Android SDK and JDK under `%LOCALAPPDATA%\Android`.
- Verified on a Samsung S22+ (SM-S906E, Android 16, arm64) over USB (`adb reverse tcp:47890`, config pushed to the app's files
  folder) against the loopback rig (harness server + Local Mirror → relay `Mirror.exe`, scratch `relaytest/run_relay_for_phone.ps1`):
  the phone's Mirror dialled the relay, the GUI connected as `MLTest_GUI0@SM-S906E` (relay client id 3), the box opened its
  stand-in, and the screen showed the desk's bar (link latency 20–40 ms) and the Positions grid's row from the box. Two Android faults found on the device and fixed in the foundations entry below (`Application`'s signal hooks,
  `FileSystemPath.OSType`); `PhoneView` shows an exception's base message (a type initializer's wrapper names no cause).

---

## 2026-10-27 — The phone's foundations: in-process memory, the Remote loop as a library call, ARM64 guards

- `Tools/Memory.cs` — `Memory.IsInProcess`: a process whose writers and readers of every region are its own threads (a
  phone: Mirror and GUI in one process) gets each region as a plain zeroed block found by name (`s_inProcessByName`),
  never freed; no mapping, lock, mlock or orphan reclaim. `Context`, `SharedArray`, `LetterBox` and the socket rings
  are unchanged: they only ever hold the pointer.
- `Mirror/MirrorRunner.cs` (new) — `RunRemote`, `RunRelay` and `ReadServerHeader` moved verbatim out of `Mirror/Program.cs`
  so a phone app can run the Remote loop on a thread; `RunRemote` takes the pass interval (1 ms on a desk).
- `Tools/Tools.cs` — `X86BaseWrapper.Pause` checks `X86Base.IsSupported` (it throws on ARM64): benchmarked, the x64 code is
  byte-identical (`pause; dec; jne`, 12 B; 1.404 vs 1.393 us per 100 spins). `Platform.Name` is settable: Android reports
  "localhost" and remote GUI names carry it. `Tools/ProcessId.cs` — `IsAlive` is true for this process's own id (Android is
  neither Windows nor Linux to it), and `FileSystemPath.OSType` is Windows else Linux (it threw "Unsupported OS platform").
  `Tools/Application.cs` — the static constructor registers only `ProcessExit` on Android: the SIGHUP hook and
  `Console.CancelKeyPress` each create a `PosixSignalRegistration`, which Android's runtime refuses
  (`PlatformNotSupportedException`, surfacing as "the type initializer for Tools.Clock threw": `Clock` adds its exit action).
  `Provider/Client.cs` — `GetGuiName` names a remote desk's machine by `Platform.Name` (was `Environment.MachineName`: the
  phone announced itself as `@localhost`).
- Verified (scratch `oneprocessdesk`: `Memory.IsInProcess = true`, `MirrorRunner.RunRemote` on a thread and the lifecycle
  harness's GUI role in one process, against the harness box): GUI connected in 183 ms, probe 74 ms; server restart →
  rebuilt in 109 ms, probe 154 ms; Local Mirror restart → probe 124 ms. +45 lines, 122 moved.

---

## 2026-10-27 — Mirror relay: a desk serves its copy onward to a phone

- `Mirror/LocalMirror.cs` — takes a stand-in factory `(clientName, principalName) => IManualClient` instead of building
  a `ManualClient` and taking an `AlertManager`; `GuiStandIn` holds an `IManualClient` and its name; `Dispose` ends every
  session (a relay's server restart). `Mirror/Program.cs` — `NewStandIn` (the box's factory: the `ManualClient`, its
  instruments, its rejects to the alerts) and `RunRelay`, a thread running a `LocalMirror` over the copy whose stand-ins
  are `RemoteClient`s of this desk, restarted when the copy's header names a new server. `Mirror/MirrorConfig.cs` —
  `RelayListenPort`, `RelayIPWhitelist`. `Mirror/TcpLink.cs` — `TcpLinkConnector(listenPort, ipWhitelist, connectAddresses)`.
  `Provider/RemoteClient.cs` — `IManualClient.ClientId()`, which `RemoteClient` keeps from its connect. `LocalMirror.PublishRows`
  skips the `Latency` array (each end's is its own link's). Why: a phone off the box's network reaches the desk; to the box
  the phone is one more window of that desk (Spec.md "Relay"). About +60 lines net.
- Verified (scratch `relaytest/run_relay.ps1`, loopback: harness server + Local Mirror → relay Mirror.exe → phone-desk
  Mirror.exe + the harness GUI and compare roles): the phone-desk GUI connected through the chain in 158 ms (a
  `RemoteClient` on the phone-desk, a `RemoteClient` stand-in on the relay, a `ManualClient` stand-in on the box, all
  `MLTest_GUI0@THREADRIPPER`); its allocate + risk-limit probe went through in 136 ms, 123 ms after a relay restart and
  92 ms after a server restart (the GUI rebuilt on the new server's id in 113 ms); rows byte-equal box vs phone-desk each
  time. The lifecycle harness (21 scenarios) passes on the same build.
- C++: nothing (the Mirror is C#-only; the box's Local Mirror is the C# one).

---

## 2026-10-27 — The Local Mirror publishes on one 100 ms cadence, however many desks

- `Mirror/LocalMirror.cs` — `IsPublishDue` is a 100 ms timer while a remote is connected; a ping is answered at once
  (`TcpLink.Write`), not queued behind the publish it used to trigger; the stand-in's order-state trigger is gone.
  `Mirror/RemoteMirror.cs` — the silence rule (`Latency[0]` = -1 after 10 s) reads heartbeats, not pongs: a Local end
  that answers but no longer publishes still reads as broken. Why: a publish ran on every remote's ping and on every
  order state a stand-in read, so the server's row scans (330 ns per hot line written since) scaled with desks: about
  30 passes a second with Production's three desks, 40 with a phone; now 10 flat. Supersedes the declined 2026-10-12
  "no minimum gap" item (Spec.md "Rows down"). −3 lines. A remote trader's own order shows within 100 ms (was next pass);
  the latency number no longer includes a publish.
- Measured (scratch `relaytest/measure_rate.ps1`: heartbeats per second at a fake remote, loopback): the 10-23 build
  published 9-10 a second with one remote and 18-20 with two (each remote's pings adding passes); this build 9-11 with
  one or two. The lifecycle harness (21 scenarios) passes.

---

## 2026-10-26 — Every grid column sorts, in the published desk build too

- `Workspace/Workspace.csproj` — `TrimmerRootAssembly Include="Widget"`. Why: the DataGrid sorts by a column's property
  name (reflection); AOT trimming stripped the row classes' property metadata, so in a published Workspace no column
  sorted (Instrument Headers, the one grid with sort keys, sorted only under the debugger). Measured in scratch: a sort
  by path under AOT left the rows in place; with the assembly rooted it sorted real `WidgetFill` rows by price and time.
- Widgets' `.axaml` — a `SortMemberPath` on every column of Orders, Positions, Risk Limits, Message Efficiency, Rate
  Limit, Fills and Audit Trail (compiled bindings give the grid no key; only Instrument Headers and three Positions
  columns had one); Fills and the Audit Trail have sorting switched on (`CanUserSortColumns`, off since the first commit
  with no reason). Text columns sort by their number: Orders' prices by ticks, Audit Trail's by `Price`, and new
  `WidgetPosition.AvgPrice`, `WidgetMessageEfficiency.EfficiencyRatio` / `EMTEfficiencyRatio`,
  `WidgetRateLimit.DurationSeconds`.
- `Tools/Timestamp.cs` — non-generic `IComparable` (the grid compares cells as objects; a time column would have thrown).
- About 95 attributes on existing lines, +8 lines. GUI only (Timestamp's new overload is not on the hot path). Spec.md
  "Workspaces". A desk sees it after new packages (`Publish.ps1`).

---

## 2026-10-24 — Charts shade session hours

- `Widget/ChartWidget.axaml(.cs)` — right-click *Add Session* lists a tick-box per session; a ticked one is shaded behind
  every panel in its own pale colour (the series palette at 15%), and a saved layout keeps them (`ChartWidgetState.Sessions`,
  by name). `Chart/ChartModel.cs` — `ChartStack.Sessions`, `SessionShading(Session, Brush)`. `Chart/ChartRender.cs` —
  `DrawSessions`, after the grid, before the series. `Tools/Session.cs` — `AllWithHours` (every session but Perpetual) and
  `EnumerateOpenIntervals(start, end)`. Why: to see which session is open and performance against session hours (user
  request). +76 lines. GUI only.
- Checked in scratch: CME over 2026-01-04 to 01-11 gives Sun 17:00 to Fri 16:00 Chicago with the daily 16:00-17:00 gap and
  no weekend; London Mon-Fri; across the US daylight-saving change (2026-03-08) the UTC times move from 23:00 to 22:00.
  Not yet seen on screen.
- C++: nothing (GUI).

---

## 2026-10-24 — The server keeps an exchange message's NIC stamp

- `Provider/Server.cs` — `OnOrderState`, `OnOrderRejected` and `OnFill` no longer overwrite `OrderHeader.NicTimestamp`
  with `Clock.Now`: the receiver stamps it (the C++ router's hardware stamp, else its kernel-socket read; the simulator
  already stamps arrival). The server's own refusal is stamped where it is made, in `OnOrderTarget` after
  `NewOrderRejected` (its header is the target's: the client's send time). Why: the CME side will stamp order events with
  the NIC's hardware time, which the overwrite discarded. Their proposal, "stamp only when zero", would have kept the
  client's send time on the server's own refusals, sorting the reject before its InFlight state (Spec.md "NIC
  timestamps"). −6 / +4 lines; 3-4 fewer clock reads per execution report.
- Verified (scratch backtest, MicroOutright MES/ES 2026-01-01 to 01-20, before and after): all 732,137 strategy audit
  records carry identical stamps; the server audit is identical; only Logging's run-to-run write order differs.
- C++: MUST PORT, cpp_alignment_report_2026-10-12.md P38.

---

## 2026-10-23 — Risk-desk packages: one per template folder

- `Publish/RiskDesk/Publish.ps1` — builds one package per folder in `Publish/RiskDesk/Templates` (the user's reorganisation:
  Adrian, NewRelease, Production) instead of the two fixed flavour folders beside it; a new desk is a new template folder.
  "Flavour" renamed "template" throughout. Spec.md "Risk desk package" updated.
- Templates: Production (the risk team's) has folder sync off; NewRelease and Adrian (our own desks) have it on, since
  the risk team no longer gets NewRelease (Spec.md "Folder sync").
- Published 2026-10-23: `Staging/BigajRiskDesk_{Adrian,NewRelease,Production}.zip` (26 MB each), from the current working
  tree (including the uncommitted Mirror banner).

---

## 2026-10-23 — The Mirror opens its console with its end and its config

- `Mirror/Program.cs` — once the config passes `ThrowIfInvalid`, the first lines printed are a banner
  (`################### REMOTE MIRROR ###################`, or LOCAL) and the config's full path and JSON as parsed:
  defaults included (an absent `IsFolderSyncOn` shows `false`), fields no longer read left out (`ClockMode`). An invalid
  config prints only its error. Why: what a desk runs with was invisible. +3 lines. Checked in scratch: a valid config
  printed banner, path and JSON before the first thread line; an empty `ServerName` printed only its error.
- Residual: a desk with `IsConsoleVisible: false` prints this to the console it then detaches, not to `Mirror.log`.

---

## 2026-10-23 — A strategy ends when its server goes

- `Provider/Client.cs` — `IsServerAlive`: false once the server this client connected to has exited, or its header names another
  process (`RemoteClient.IsSessionEnded`, inverted). `Strategy/Scenario.cs` — in realtime a once-a-second `TickTocker` (made before
  the strategies' timers) checks it on the clock thread; on the first false: one alert, and `_isServerAlive` cleared, which ends the strategy loop;
  the loop disposes the `AlertManager` (the alert is sent) and runs the exit actions. Why: after a server shutdown the
  strategy ran on against wiped allocations, one "instrumentId has not been allocated" alert a second (Spec.md "A strategy
  ends when its server goes"). Hot path: one never-written `volatile bool` read per loop pass; nothing allocated. +22 lines.
- Not built: reconnect in place, or an automatic restart (option 2b: exit code + restart loop), both in Spec.md.
- Not yet tested against a real server stop (needs a scratch realtime server and strategy).
- C++: nothing to port (strategies are C#); it relies on the C++ server posting its `ServerProcessId` (P22).

---

## 2026-10-23 — `SessionRateLimit` and `RollingRateLimit.CanSendOrder` deleted

- `Execution/RateLimit.cs` — the `SessionRateLimit` class (a per-session message counter with a fixed limit) is gone: nothing
  built or called it since the risk layer moved to `RollingRateLimit` and the server-owned `MessageEfficiency`. So is
  `RollingRateLimit.CanSendOrder`, the read-only check beside `TrySendOrder`: the risk layer only commits
  (`TrySendOrder`), and the Rate Limit widget reads `GetCount`. −46 lines.
  `RiskLayerRefactorPlan.md` still names it; that plan is historical.
- C++: PORT-IF, cpp_alignment_report_2026-10-12.md P37.

---

## 2026-10-23 — Simulator: a target reaches the exchange at its own time, not at the next market event

- `Simulator/ServerSimulator.cs` — `ExchangeSimulator.FromClientToExchange_OrderTarget` offers each target's exchange time to
  the clock (`Clock.OnInterject`). Why: the server simulator reads a client's targets after the exchange simulator has
  offered its queue head, so the clock jumped to the next event and the exchange applied that event's market data before
  the target (Simulator/spec.txt "A Target Wakes the Clock at Its Exchange Time"). Before, on the MicroOutright MES run of
  2026-10-22: 18.4% of targets handled over 1 ms late (up to 999 ms), 5 of 801 fills on orders a Replace should already
  have moved, and the MLK-day `NotInSession` alert (a Replace sent 128 ms before the 18:00 UTC halt, judged after it).
  1 line. Backtest results change: fewer fills that a cancel or replace would have escaped, better queue positions.
- `Simulator/ServerSimulator.cs` — the once-a-minute reminder no longer writes `ServerHeader.Timestamp` (OnTickTock writes it
  every pass, under the row lock; the reminder's unlocked write was a duplicate); it only guarantees a pass each simulated
  minute, so a quiet market still moves the clock a simulated Workspace follows. Its local function is static (no closure).
- Verified (scratch, MicroOutright MES/ES 2026-01-01 to 01-20, the same code with and without the line, temp roots,
  Telegram stubbed): targets handled over 1 ms late 67,753 of 368,706 (18.4%, up to 999 ms) → 0 of 365,403 (every one at
  exactly send + 10 us); fills on an order its Replace should already have moved 4 → 0; StateIsDone rejects 7 → 2; fills
  325 → 311, realized profit 1,296.25 → 1,177.50 (the late handling did not only cost the strategy; paths diverge after
  the first difference). The 10-22 MLK-day Replace did not recur in either run: the strategy has changed since.
- Note for scratch runs: `Telegram` reads `S:\Telegram.json` whatever the run's root, and a simulation's LoggingServer
  sends every alert, so a scratch backtest needs Telegram stubbed in its copy.
- C++: nothing (the simulator is C# only).

---

## 2026-10-22 — A hidden Mirror keeps its 1 ms timer on Windows 11

- `Tools/LowLatency.cs` — `RaiseTimerResolution` first opts the process out of timer power throttling
  (`SetProcessInformation`, `ProcessPowerThrottling`, `PROCESS_POWER_THROTTLING_IGNORE_TIMER_RESOLUTION`). Why: Windows 11
  ignores `timeBeginPeriod(1)` after about 4 s for a process with no visible window of its own, so a hidden desk Mirror's
  1 ms loops fell back to 15.6 ms passes (every row and file request delayed; file sync 66 → 21 MB/s in the retests).
  Measured (scratch `sleeptest`): `Sleep(1)` 15.4 ms from 4 s on before, about 2 ms for 20 s after. +17 lines.
- C++: nothing (Linux).

---

## 2026-10-22 — Folder sync rides the GuiList: one byte replaces the subscribe packet

- `Mirror/MirrorPacket.cs` — `FileSubscribe` removed; `FileAnnounce`/`FileRequest`/`FileChunk` renumbered 9-11 (never
  shipped); `MirrorGuiList` header with `IsFolderSyncOn`; `CreateGuiPacket` renamed `NewGuiPacket<THeader>`, read back by
  `ReadMirrorGuis<THeader>`. `Mirror/RemoteMirror.cs` sends the flag (`_fileSyncRemote != null`); `EnumerateGuiClientNames`
  deleted. `Mirror/LocalMirror.cs` — `AttachGuis` hands the listed names and the flag to `FileSyncLocal.Serve`, which
  derives the folders on the box. Why: the GUIs and the sync can no longer disagree, the folder rule has one owner, one
  packet type fewer (user's design).
- `Mirror/FileSync.cs` — a withdraw (`FileVersion.s_withdrawn`, length −1) answers a request for a file not offered or
  gone; the desk stops asking. Why: a deleted box file was asked for every 100 ms (Spec.md residual removed).
- Verified in scratch: the adversary's rig (overshoot, overshootheld, empty, starve, sizes, latency, cuts, restart,
  subchange, smallfiles, deleted: 0 requests after the delete, rangelockbig), `filesync2` (14 checks) and the lifecycle
  harness (real Mirror processes, 22 scenarios: restarts, kill-everything in three orders, link cuts, flapping, 200 MB
  catch-ups interrupted four ways, each resuming from what the desk held) pass.
- Deploy: both Mirror ends together (the packet numbers moved; an old end misreads them). C++: nothing.

---

## 2026-10-22 — Folder sync is off unless the desk's config turns it on

- `Mirror/MirrorConfig.cs` — `IsFolderSyncOn`, default `false`. `Mirror/Program.cs` — `RunRemote` builds a `FileSyncRemote`
  only when it is on; `Mirror/RemoteMirror.cs` — the sync is optional (`_fileSyncRemote?`). Why: the risk team's desks need
  not see the strategies' audit trail and series; the risk-desk packages leave the field out, so they are off. A desk
  preference, not access control (Spec.md "Folder sync").
- Verified in scratch (lifecycle harness, real Mirror processes): with the field absent, no subscribe, announce or chunk
  crossed the link and both Workspaces worked; with `true`, the sync ran as before.

---

## 2026-10-22 — A connect request leaves the letterbox only as it is answered

- `Socket/Socket.cs` — `ServerSocket.PollLetterBox` reads the request with `TryPeek`, decides, and empties the letterbox
  just before it replies (it emptied it first). Why: on a desk deciding takes a round trip to the box, and a Remote killed
  in that window lost the request, so its Workspaces waited forever (lifecycle harness S7b, about 1 run in 3). Emptying
  after the reply instead was tried and refuted: a death between reply and empty answered the request twice and brought
  the Workspace back as GUI1. Residual: a death between emptying and replying (microseconds). 1 line moved, 1 changed.
- C++: PORT-IF, cpp_alignment_report_2026-10-12.md P36.

---

## 2026-10-21/22 — Folder sync: a desk gets the box's files for its open Workspaces (pull, on the row link)

- `Mirror/FileSync.cs` (new) — `FileSyncLocal` (box, one per `MirrorSession`, Local main thread): announces each file under
  the desk's folders whose length or write time changed (every 100 ms) and answers `FileRequest`s with 64 KB chunks from
  the offset asked for; it keeps no model of the desk. `FileSyncRemote` (desk, inside `RemoteMirror`, one per desk):
  subscribes its GUIs' folders (each principal and the GUI's own folder), compares each announcement with its copy on
  disk, asks for what the copy lacks (from its length for a bigger file that only grew, else whole), stamps a whole copy
  with the box's write time; a locked desk file is asked for again once writable. `FileSyncPacket`: the four packets
  and the path rules (relative, '/'-separated, every segment checked; `Workspaces` excluded).
- `Mirror/MirrorPacket.cs` — `FileSubscribe`, `FileAnnounce`, `FileRequest`, `FileChunk`.
- `Mirror/LocalMirror.cs`, `RemoteMirror.cs`, `Program.cs` — the sync on the existing link and loops; `RemoteMirror` takes
  the desk's `FileSyncRemote` and keeps it across server restarts.
- `Tools/LowLatency.cs` — `RaiseTimerResolution` (`timeBeginPeriod(1)` on Windows); the Mirror calls it at startup: a
  Windows desk's 1 ms loop passed every 15.6 ms, delaying every row and every file request (measured by the adversarial run).
- Why pull, on one link: the same day's first design (a second link with a hello, the box pushing from its own model of
  the desk) failed adversarial and lifecycle tests in ways that were all that model drifting from the desk's disk, or the
  two links failing apart (see Spec.md "Folder sync"). `Mirror/TcpLink.cs` is back to the committed version.
- Verified in scratch (`filesync2`, one process over loopback): 14 checks pass; append median 63 ms, 40 MB at 66 MB/s, link
  flaps and bursts caught up at once, a desk restart fetched no file.
- Fixed after the verification workflow (2026-10-22): the desk asks only up to the length announced (a live big file
  was refetched from 0 forever: the box served appends past the announcement and the copy looked rewritten); one ordered
  pending map replaces the announced map and the pending set, and an answer's end hands its slot to the file waiting
  longest (a live fill waited 8.8 s behind four catch-ups, now 659 ms at 100 Mbps); an empty answer writes an empty copy
  (an empty box file never synced); a refused write holds its slot until its answer ends (the 2 MB bound held);
  `ToRelativePath` replaces this end's separator only (a Linux '\' in a name travels as itself). Net +10 lines.
- On a Windows box (a test PC) the scan refreshes each file (`OperatingSystem.IsWindows()`): NTFS kept a held-open file's
  listed size stale, so LoggingServer's all-day appends were never announced (0 bytes in 10 s); now synced while the writer
  stays open. Costs about 16 ms per 1,000 files per scan there (2 ms without); Linux skips it. A file named for a day
  before yesterday (`yyyy-MM-dd.*`) is finished and closed, so it is not refreshed: a 200-file folder with 90 days of
  history scans in 0.8 ms (about 2.8 ms refreshing every file); today's held-open audit still synced while open (78 ms).
  The adversary's rig (overshoot, empty, starve, sizes, latency, cuts, restart, subchange, smallfiles) passes.
- Deploy: no lockstep (an old end ignores the new packet types; it just does not sync).
- C++: nothing (the C++ server only starts the Local Mirror).

---

## 2026-10-21 — The Mirror is realtime only

- `Mirror/MirrorConfig.cs` — `ClockMode` removed; `Mirror/Program.cs` sets `ClockMode.Realtime`, drops the Local end's
  clock that followed a simulated server's header, the Remote's "another simulation run" refusal and the "ClockMode must
  match" wording; `Mirror/RemoteMirror.cs` — a server restart is always rebuilt (a simulation desk used to stop).
- `Publish/RiskDesk/{NewRelease,Production}/MirrorConfig.json` — the `"ClockMode"` line removed (an old file's is ignored).
- Why: nobody streams a simulation; it also lets the planned folder sync assume files only grow.
- Built; the remote-desk restart harness was not rerun.
- C++: nothing (the C++ server only starts the Local Mirror).

---

## 2026-10-21 — A refusal made only of races is discarded, whatever the mix

- `Provider/Server.cs` — `OnOrderRejected` rewrites each race reason on its own (a done order's `OrderNotFound` to
  `StateIsDone`, `NotInSession` through `RiskLayer.GetNotInSessionReason`) instead of only a refusal that is exactly
  that reason; the two `s_orderNotFound`/`s_notInSession` constants are gone.
- `Tools/Bitset.cs` — `Bitset64.Replace(fromIndex, toIndex)`: moves a set bit, else changes nothing.
- Why: a replace reaching the simulated exchange just after a close (which cancels every order) came back
  `OrderNotFound|NotInSession`, matched neither rewrite and paused the algo (EMD, 2026-06-15 21:00:00.000150).
- Verified in scratch (closewf, 2026-03-19 close): before, the replace and the cancel after it each paused the algo
  (`1125934266580992`); after, both `StateIsDone|NotInSessionInFlight` (`141836999983104`), discarded.
- C++: P33 updated (per-bit rewrite).

---

## 2026-10-21 — One session rule for what may be sent: cancels pass an auction

- `Provider/RiskLayer.cs` — `static MaySend(TradingStatus, OrderTargetAction)`: Open and Auction anything, Halted a
  cancel only, Closed and Unknown nothing; `ValidateInstrument` refuses a create by it (was: unless Open).
- `Strategy/Algo.cs` — `Send` applies it in both modes (was: best effort only, and only Open); `TryTarget` is best effort
  on the risk limits only. Comments of `Target`/`TryTarget` updated.
- `Simulator/ServerSimulator.cs` — the simulated exchange refuses a target by it, on both the found and not-found paths
  (was: everything unless Open, cancels included).
- Why: EMD went to Auction (velocity logic) at 2026-03-23 11:05:25.143739 for 10 s; the quoting algo's empty target list
  cancelled its orders, the simulator refused every cancel, the first refusal more than 1 s in (11:05:26.300) paused it,
  and the paused algo's cancel on every Execute was refused and alerted again (about 20 Telegram alerts).
- Verified in scratch (closewf, 2026-03-23): before, a strict create at 11:05:30 in the auction was refused by the client
  and paused the algo; after, it was acked and the algo's next Execute cancelled it in the auction (Canceled).
- Open: the simulator fills a marketable order accepted in an auction at once (CME holds it for the reopening).
- C++: PORT (server risk check): cpp_alignment_report_2026-10-12.md P35.

---

## 2026-10-21 — The server stops writing a timestamp into its header per book update

- `Provider/Server.cs` — the book-update path no longer stores `ServerHeader.Timestamp`: every CoreGroup thread wrote that
  one shared line on every update, and the risk check reads the same line (`ClientIds`, `InstrumentIds`) on every order.
- `Provider/Context.cs` — `GetLatestMarketDataTimestamp()`: the newest `NicTimestamp` among the context's own books (all
  instruments for the server's context, the strategy's for a client's); reads rows directly so an instrument freed during
  a refresh cannot throw on the UI thread.
- `Workspace/Workspace.axaml.cs` — the top-bar clock shows it. `ServerHeader.Timestamp` stays as the simulation clock
  (`ServerSimulator` writes it; simulated Workspaces and Mirrors follow it).
- Not benchmarked (a pure removal on the server); the GUI clock change was built, not run against a live server.
- C++: PORT, no layout change, no lockstep: cpp_alignment_report_2026-10-12.md P34.

---

## 2026-10-21 — An order in flight at a session close no longer pauses the algo

- `Data/Instrument.cs` — `InstrumentHeader` 64 → 128 bytes with `TradingStatusTimestamp` at offset 64;
  `InstrumentHeader128` → `InstrumentHeader256` (renamed at every use); its overlay members are `readonly`, which
  fixes a dangling ref (a non-readonly call through `ref readonly` copied the row, and `Instrument.Header` pointed into
  the copy: the server read status `Unknown` and a 1970 time in `OnOrderRejected`).
- `Provider/Server.cs` — `OnTradingStatusUpdate` writes the time, then the status (`Volatile.Write`), on a change only;
  `OnOrderRejected` rewrites an exchange's bare `NotInSession` through `RiskLayer.GetNotInSessionReason`; small
  refactor: `_orderNotFound` renamed `s_orderNotFound` (constant naming).
- `Provider/RiskLayer.cs` — `NotInSessionInFlightWindow` (1 s) and `GetNotInSessionReason`; `ValidateInstrument` uses it.
- `Execution/Order.cs` — `OrderRejectedReason.NotInSessionInFlight = 47`, in the discarded set.
- Verified in scratch (closewf): before, a create sent 10 µs before the 21:00 close came back `NotInSession` and paused
  the algo; after, `NotInSessionInFlight`, algo live; a strict create 5 s after the close still pauses.
- C++: MUST PORT and deploy in lockstep (shared layout): cpp_alignment_report_2026-10-12.md P33.

---

## 2026-10-21 — A strategy's quote stops chasing its own orders

- `Simulator/ServerSimulator.cs` — `UpdateMarketByPrice` stamps the republish of a user order's book change
  `Clock.Now + FromExchangeToNicLatency`, so it reaches the client with its ack. Since fdae2ab (2026-10-04) split the
  exchange-to-client FIFO into market data and execution, the republish skipped the exchange-to-NIC leg and showed an
  amended order 50 µs before its ack; `Position.TryGetQuote` then subtracted the order at its old price and left it in the
  quote, and EMD_TESTING re-priced off itself (bisected in scratchpad\repricewf).
- `Provider/Position.cs` — `TryGetQuote` subtracts an order only once the exchange has answered its latest target and
  the book's `ExchangeTimestamp` has reached the state's; otherwise it holds the last such quote (still true, so a
  strategy never gets an empty target list from it). IOCs are no longer subtracted. The book is read in place instead of
  copied. `ActiveTargets` and `TryGetQuote` share the new `OrderTarget.IsConfirmedBy`.
- `Data/MarketByPrice.cs` — `SideByPrice64.TryGetBestLevelExcluding` (best level with given quantities taken out);
  `MapBestOffsetToTicks` and `MapBestOffsetToRingIndex` are `readonly`.
- Verified (scratch EMD_TESTING, EMD/RTY Jun26, 2026-03-19 00:00-16:00): 604,330 re-prices before, 23,839 after
  (09-24 build 23,206). Swapping the two `ReleaseToServer` calls changed nothing (identical counts). BenchmarkDotNet
  (JIT, dev PC): quote with 0 / 2 / 4 orders per side 11.1 / 24.8 / 38.6 ns → 4.6 / 13.9 / 19.6 ns, no allocation.
- Open: an order that has just left (Done) is not subtracted until the next book update; the user will handle it.
  C++: nothing to port, but live correctness needs the server's order states and book stamped with CME TransactTime
  (cpp_alignment_report_2026-10-12.md C23).

---

## 2026-10-20 — Risk desk packages per server flavour

- `Publish/RiskDesk/Publish.ps1` — builds the exes once into `Staging\Build`, then packages `BigajRiskDesk_NewRelease` and
  `BigajRiskDesk_Production`, each with `Start.bat`, the short guide and everything in `Publish\RiskDesk\<flavour>\` (its
  `MirrorConfig.json`, `WorkspaceConfig.json` and `Data` folder template with the default layout), zipped beside its
  folder. The configs moved from `Publish\RiskDesk\` into the two flavour folders (the user's layout). Verified by a dry
  run of the packaging steps with stand-in exes; the full build was not run. Older `Staging` outputs are left alone.

---

## 2026-10-20 — Simulator applies the exchange's recorded TradingStatus

- `Simulator/ServerSimulator.cs` — `InstrumentSimulator.OnRecordedTradingStatus` publishes the recorded status through
  `OnTradingStatus` when it changes the status; from a contract's first recorded tick (`_hasRecordedTradingStatus`)
  `UpdateTradingStatus` returns, so the session schedule and the crossed-book guess stop setting it. A contract with no
  `.TradingStatus` file keeps them. Why: the schedule knows no holidays, early closes or halts, and the crossed-book guess
  flickered through pre-opens (2025-11-28's NotInSession rejects). Databento's files now cover all 306 products.
- Verified: scratch run (scratchpad\statuscheck, root off S:) on NQ Dec 2025: 2025-11-25 Open (00:00), Closed 22:00,
  Auction 22:45, Open 23:00 UTC; 2025-11-28 Open, Halted 02:44:27, Closed 11:55:34, Auction 13:00 (stopped before 13:30,
  see the next item).
- Alert flood fixed: at 13:30:00 on 2025-11-28 CME's reopen message cancels 305 NQ bids at once; the changed-levels
  update overflowed `OnMarketByPriceUpdate`'s 128-level `StackList` ("Fixed capacity exceeded"), and because
  `DataSimulator.OnTickTock` dequeues only after a message is handled, the already-applied message was re-applied on every
  tick ("SideByPriceByOrder corrupt: Buy does not own level 95000", 348,544 alerts in one run). The feed data is clean: a
  straight replay of 2025-11-25 to 13:31 on 11-28 through `MarketByPriceByOrder` holds every level. Now the lists are
  sized from the update (its levels + `SideByPrice64.Capacity` + the side's `TicksRemoved` and queue count), and a
  message whose handling throws stops the clock (`Clock.Stop`, rethrown): one alert, the run ends (user's choice over
  continuing on a damaged book). Verified: NQ 2025-11-28 to 13:35 passes the reopen with 0 exceptions (Open at 13:30:00);
  the same run with the simulator's MBO aggregation emptied at 13:29:59 (scratch, reflection) gives exactly 1 alert and
  stops at 13:29:59.385.
- simulator spec.txt. C++: nothing (C21-style C#-only item).
- Then: fills and targets read `TradingStatus` only. The resting-order cross step runs only while Open (was: unless the
  book is crossed); `Take` and `IsMarketable` lose their crossed-book refusals (a target reaches them only once accepted,
  which needs Open); the fallback guess (schedule + crossed book = Auction, for a contract with no status data) is kept and
  runs before matching instead of after it. Why: the crossed-book checks were the old stand-in for a pre-open and would
  have refused fills while the recorded status said Open; the fallback stays for data sources without status.
  Verified (scratchpad\statuscheck): NQ 2025-11-28 to 13:29:59 with the recorded status: Open, Halted 02:44, Closed
  11:55, Auction from 13:00 and steady, while the pre-open book was crossed on 20,067 of 173,890 updates. The same window
  with the status file hidden from the search (fallback): the schedule's Open, then Auction at the first crossed update
  (13:00:02.698, already in force for that update's matching), flipping Open/Auction as the pre-open book uncrosses
  briefly, the guess's known weakness. A busy 2025-11-25 session in fallback: 26.3 million updates, never crossed, Open.

---

## 2026-10-20 — Message efficiency widget: EMTEfficiency coloured against the EMT

- `Widget/MessageEfficiencyWidget.axaml(.cs)` — the EMTEfficiency cell has the Efficiency cell's four colours, against
  `EMTBenchmark` (green until RawMessages passes `TierEMT`); Efficiency is coloured against the MEP tier only (it was the
  nearer of the two, so a red Efficiency could have been the EMT). One `GetBenchmarkBrush(ratio)` serves both cells.
- Builds; GUI only, no hot path. Detailed guide and Spec.md updated.
- Then: both cells also warn ahead of a tier: when the score is already over a tier's benchmark but raw messages have not
  reached its threshold, the colour follows raw messages' share of the threshold (yellow from 75%, orange from 90%;
  `MessageEfficiencyTier.GetWarningRatio`, replaces `GetBenchmarkRatio`). The MEP cell takes the highest of Tier1-3
  (`MessageEfficiency.GetMEPWarningRatio`), so it also warns before the next, stricter tier. `Efficiency` and
  `EMTEfficiency` are `readonly` getters. Scratch checks: EMT at 70% / 80% / 95% / past 1,000,000 raw give green /
  yellow / orange / red, a score under 500 stays green; 6E at 140,000 raw and 60/lot is orange (Tier1 approach 93%).
- Declined: a continuous green-to-red gradient instead of the four bands was tried and reverted (the user preferred the
  bands).

---

## 2026-10-20 — Message efficiency weighter without an interface

- `Execution/RateLimit.cs` — `IGetWeightedMessage` deleted (one implementation); `CMEGetWeightedMessage` is sealed and
  `MessageEfficiency.CanSend`/`Send` take it by its own type; the unused `TrySend` is deleted. Why: the interface call
  could not be inlined on the per-order path. BenchmarkDotNet `Send` (6E past Tier1): 1.38 ns before the EMT, 2.90 ns
  with the EMT through the interface, 1.93 ns now; no allocation. No behaviour change: the scratch EMT checks pass
  unchanged, including new == old for 6E in 2,000,000 random states.
- C++: P32 note (call the weights directly).

---

## 2026-10-20 — Message efficiency checks CME's EMT (TierEMT); CME files rebuilt from the Q3 2026 benchmarks

- `Execution/RateLimit.cs` — `Tier0` renamed `TierEMT` and now checked: CME's iLink session Excessive Messaging Threshold
  (over 1,000,000 raw messages and over 500 per lot, $10,000 and port closure), on a new `EMTWeightedMessages` (the MEP's
  weights without the overnight ×0.1; row 84 → 92 bytes, `Reset` zeroes it). Within = within the EMT and the MEP tier the
  day is in; a cancel always is. A tier of 0 never applies (`MessageEfficiencyTier.IsApplied`), so a group outside CME's
  MEP list is held to the EMT only. Realtime with no file: the EMT and no MEP tiers (`GetMinLimits`; was all zeros,
  breached by every message). The weighter returns both weights from one call. Why: `Tier0` was never checked, and the
  MEP score understates the EMT ratio up to 10× overnight.
- `Widget/MessageEfficiencyWidget.axaml(.cs)` — columns TierEMT, EMTBenchmark, EMTWeightedMessages, EMTEfficiency; the
  Efficiency colour is the nearer of the EMT and the MEP tier, through the same helpers (its copy of the tier choice is gone).
- `S:\CME\MessageEfficiency` rebuilt: the 75 groups of CME's Q3 2026 benchmark list with their tiers, and every other
  group in the instrument details (169) with `TierEMT` only; EMD and the other root-named files are gone. Backups
  `MessageEfficiency_backup_2026-10-20_beforeRebuild` (the old 95) and `_Tier0` (the rebuild before the rename). GC and SI
  are the only tiers that changed (raised by CME).
- Verified: scratch checks (scratchpad\emtcheck) load BF and 6E from the new files; the BF example (1,050,000 raw, EMT
  1,000/lot) refuses an amend and allows a cancel; the no-file default; for 6E below 1,000,000 raw messages the new
  decision equals the old one in 2,000,000 random states. BenchmarkDotNet `Send`: 1.40 → 2.90 ns, no allocation (5.51 ns
  with a second weighter call, which is why it is one call).
- Spec.md "Two CME limits on one row", both guides. C++: P32 MUST PORT with P24, lockstep L13 (the box needs the rebuilt
  files first: a file still saying `Tier0` leaves the EMT off).

---

## 2026-10-20 — A user's Pause cancels the algo orders it stops, at the server

- `Provider/Server.cs` — the `ControlType.AlgoStatus` case calls the new `CancelAlgoOrders` after `OnControlAlgoStatus`
  when the control pauses: the working algo orders on the instrument (every strategy's for the master switch, that
  strategy's for its own), never a manual one. Each cancel is sent by the new `SendServerOrderTarget` (written to the
  owner's execution channel for the audit, then `OnOrderTarget`), which the injected-cancel drain now uses too. Why: the
  pause only turned the switch, and each algo cancelled its own orders on its next tick, so a quiet or stuck algo left
  them working. A reject's pause still cancels nothing.
- `Execution/Order.cs` — `OrderTarget.s_foreignCancelSeqJump` (1,000,000) names the jump a non-owner's cancel takes past the
  owner's seqs; `ManualClient.Amend` and `Server.TryCloseOutOrders` use it (same value, no behaviour change).
- `Provider/Client.cs` — the read switch's comment on `OrderTarget` names the pause cancel too (still ignored).
- Verified: scratch simulation (scratchpad\pausecancel, root off S:), two algos with 8 resting orders each and two
  manual orders on 6E (one from A's GUI on A's book, one from a server GUI on the ServerStrategy). Master Pause from the
  server GUI: 16/16 algo orders `Done` with seq >= 1,000,000 within 100 ms, both manual orders `Active`. Master Live: the
  algos re-quoted. B's Pause from B's GUI: B's 8 cancelled, A's 8 and the 2 manual untouched. No non-discarded reject;
  switches ended master Live, A Live, B Paused.
- Spec.md "Algo pause", both risk-desk guides (pausing cancels the algo orders at once). C++: P31, PORT.

---

## 2026-10-20 — A desk GUI no longer leaves an empty `_GUI0` folder beside `_GUI0@MACHINE`

- `Provider/Client.cs` — the `Client` constructor no longer creates `<name>\Audit` before connecting; only an algo in a
  simulation clears an existing audit folder. Why: a desk's `ManualClient.Open` first tries the plain name, the Remote
  Mirror refuses it (`RemoteDesk`) and the retry as `name@MACHINE` succeeds, so the refused try left an empty
  `…_GUI0\Audit`. The folder is now made only by the accepted client's `ClientContext`. C++: nothing to port.
- Verified: desk-style run (simulated server, Local and Remote Mirror on loopback, two desk windows) on a fresh desk
  folder: both windows connected and only `…_GUI0@THREADRIPPER` folders were created.

---

## 2026-10-20 — Names are 256 bytes; IPWhitelist ranges; Disconnect polls instead of Join

- `Socket/Socket.cs`, `Provider/Allocate.cs`, `Provider/Context.cs`, `Provider/Server.cs`, `Simulator/ServerSimulator.cs`,
  `Mirror/MirrorPacket.cs`, `Mirror/LocalMirror.cs`, `Mirror/RemoteMirror.cs` — `SocketHeader.ServerName/ClientName`,
  `ServerHeader.ServerName`, `AllocateClient.ClientName` and `MirrorGui.ClientName` are `String256` (were `String128`);
  `ServerHeader` is 305 bytes (`Persistance` @300, `ServerProcessId` @301). Why: a name is the full folder path, and a
  desk's install folder is part of every name it sends, so 128 ran out on ordinary desk folders. C++: P30, MUST PORT,
  deploy in lockstep with fresh shared memory (the Mirror's layout hash changes).
- `Mirror/MirrorConfig.cs`, `Mirror/TcpLink.cs` — an `IPWhitelist` entry may be a CIDR range (`"10.10.0.0/16"` admits
  10.10.*.*), for desks on a VPN whose addresses change; a plain address still means exactly that address.
- `Workspace/Workspace.axaml.cs` — `Disconnect` waits for its client thread with `Thread.Sleep(1)` polls instead of
  `Join`: the same STA message pumping as the start-up freeze, here letting another window's refresh start a second
  rebuild inside the first after a server restart.
- Verified: whole solution builds; a scratch check of the whitelist parser (exact address, /16, /24, /8, and refusals of
  `10.10.*`, `/33`, empty, text); an end-to-end run (simulated server, Local and Remote Mirror on loopback, desk Workspace
  with two windows) with ~185-character names and a `127.0.0.0/8` whitelist: both windows connected and loaded. The
  `Disconnect` path (a server restart) was not exercised.
- Guides: the folder-path limit reads 256.

---

## 2026-10-19 — Desk Workspace froze with several windows (NativeAOT): no kernel wait in StartBackgroundThread

- `Tools/LowLatency.cs` — `StartBackgroundThread` waits for its thread to start by spinning on a flag instead of a
  `ManualResetEventSlim`. Why: a desk `WorkspaceConfig` with several windows froze the NativeAOT `Workspace.exe` at random.
  Native stacks (scratch dbghelp walker against the AOT PDB) showed the UI thread in `Workspace.Connect` →
  `StartBackgroundThread` → `ManualResetEventSlim.Wait` → `CoWaitForMultipleHandles`, with every client thread already
  running: a kernel wait on the STA UI thread pumps messages under NativeAOT, Avalonia re-entered and built the next
  window inside the wait, and the nested wait consumed the outer one's wake-up. 2 of 7 AOT starts loaded every window
  before, 10 of 10 after; the JIT build never hung. Every caller keeps "running and pinned on return".
- `Workspace/WorkspaceRunner.cs` — startup requests go into the same queue as later ones (`s_startupRequests` is gone), and
  a window that cannot open (a strategy unknown to the server) is printed and skipped instead of ending the Workspace.
  An earlier entry today blamed Avalonia's XAML load before the loop for the freeze; that was wrong, and posting the
  windows alone did not fix it.
- Open: `Workspace.Disconnect` joins its client thread on the UI thread (a desk rebuild), the same kind of wait.
  C++: nothing to port.

---

## 2026-10-19 — Recorded trading status: plumbing (applying it pending)

- `Data/Tick.cs` — `TickTypeExtensions.IsTick()`: the "one 64-byte Tick record" decision, written five times as
  `Trade || Settlement` (TickHistory decode, both TickQueue paths, DataSimulator), now in one place and including
  `TradingStatus`; `Tick.SizeOf` knows `TradingStatusUpdate`.
- `Data/TickHistory.cs` — `WriteTick`/`ReadTick` store Settlement and TradingStatus header-only in one shared case;
  `DeltaSettlement`/`RestoreSettlement` (one-line wrappers) are gone.
- `Simulator/ServerSimulator.cs` — `ExchangeSimulator.OnTick` routes a TradingStatus tick to
  `InstrumentSimulator.OnRecordedTradingStatus`, which does nothing yet (the status is not applied) until the final piece is
  written. A `{Symbol}.TradingStatus.Tick.zstd` beside the MBO file is found by the
  existing search and merged by time. Why: the session schedule has no holidays or halts and the crossed-book guess
  flickers through a pre-open (2025-11-28). Verified: a three-update file written with `TickHistoryWriter` reads back
  identical (status, exchange and NIC time, instrument) through `TickHistoryReader`. C++: nothing to port (simulator and
  tick history are C#-only).

---

## 2026-10-19 — Simulator: one Mask per side; Ghost decays against the current depth

- `Simulator/OrderManager.cs`, `Simulator/ServerSimulator.cs`, `Simulator/Program.cs` — `OrderManager.CrossMask` is
  gone: a cross adds everything it fills on our side (our orders and the Ghost market ahead of them) to the opposite
  side's `_bidMask`/`_askMask` (`OrderManager.OnTrade` returns market + user filled), which decays only on historical
  trades. Why: CrossMask decayed on same-side book activity and was subtracted only during cross processing, not at
  publication or in Take, so the published book showed spent asks beside our own bid at the same price: a locked book
  with status Open, which made Testing's `Make` throw "Self-crossing targets" (reproduced on 6J and 6A, 2025-11-25).
  Trades, not book activity, are the clock: a maker pegged to the mid shows book activity at every mid move without
  its liquidity returning. One trade of Q now releases at most Q, not Q from each of two masks.
- `QueueManager.DecayGhost` divides by the side's current depth instead of a Ghost-weighted depth snapshot taken when
  Ghost was added; the snapshot fields are gone.
- `Simulator/spec.txt` — Ledger Catalog, Ghost Decay, Crossed Market Sweeps and both lifecycle tables rewritten; Ghost
  decays on its own side (the text said "anywhere in the book", the code never did).
- Simulated fills change: after a cross the opposite side shows less depth until real trades eat the mask. C++: nothing
  to port (no C++ simulator).
- `Simulator/ServerSimulator.cs` — `OverwriteBid`/`OverwriteAsk` (mirror copies) are one `OverwriteLevel` that finds the
  price anywhere in the update being built. They assumed price order and inserted before the first worse price, but the
  list starts in feed order (MBO: event order), so a masked level could be published ahead of its own raw entry and the
  raw quantity won at the client: seen as `bids[ 12771x0 12770x-1 12771x1]` on 6J, a masked bid beside our ask at 12771.

---

## 2026-10-17 — File menu: New Server Workspace

- `Workspace/Workspace.axaml(.cs)` — "New Global Workspace" is "New Server Workspace" (handler
  `OnNewServerWorkspaceClick`): it opens a workspace on the server context, which the rest of the GUI calls a server
  workspace. "New Strategy Workspace..." keeps its ellipsis (it opens a picker first). C++: nothing to port (GUI only).

---

## 2026-10-17 — Positions pause/resume sends the workspace's strategy id

- `Widget/PositionsWidget.axaml.cs` — `ControlAlgoStatus.StrategyId` is `_context.Primary.StrategyId` (as Edit RiskLimit
  sends), not the row's `OrderHeader.OrderId.StrategyId`. Why: `PositionHeader.OnFill` copies the last fill's header,
  so after an algo fill a server workspace's Pause turned that algo's own switch instead of the master switch, the row
  stayed Live and the other algos kept trading; Resume could switch on an algo paused in its own workspace. Now a
  server workspace always turns the master switch and a strategy workspace its own. The hidden StrategyId column still
  shows the row's last-fill strategy. C++: nothing to port (GUI only).

---

## 2026-10-17 — Risk Limits menu: no file path or folder items

- `Widget/RiskLimitsWidget.axaml.cs` — the row menu lost "Copy .risklimit File Path" and the menu lost "Open RiskLimits
  Folder"; a row shows its instrument and Edit RiskLimit, empty space shows nothing (as Rate Limits). Why: they date
  from editing `.risklimit` files by hand, which ControlRiskLimit replaced, and on a desk they point at an empty local
  folder. `Context.RiskLimitsDirectoryPath` stays. C++: nothing to port (GUI only).

---

## 2026-10-16 — a strategy's own book is a field of its Instrument; a GUI's P&L marks to the server's book

- `Provider/Position.cs`, `Provider/Context.cs` — `Profit` marks to the new `Context.TryGetQuote`, which picks the book:
  in a strategy's own process (its context open for writing) its own book, anywhere else (a GUI, the server) the
  server's, read in place between two sequence reads (no copy of the book; false instead of a spin
  when the row is mid-write). Why: a strategy workspace's P&L read the strategy's own book from the GUI process, which
  is what made that book shared; marking a GUI to the server's book also gives a remote strategy workspace its P&L
  (only the server's book is copied to a desk). A strategy never reads the server's book for P&L.
- `Widget/RiskLimitsWidget.axaml.cs` — the Position column reads the position row, not `.Profit` (which built a quote it
  never used).
- `Data/Instrument.cs` — the book is a plain `MarketByPrice64` field (`ref MarketByPrice`); the constructors no longer take
  a shared entry; `TryGetQuote(out quote)` lost its sequence-retry loop (only the feed thread reads the field); the quote
  rule is written once in `TryGetQuote(in book, out quote)`.
- `Provider/Client.cs` — the snapshot is copied into the instrument's field; the three `AcquireLock`/`ReleaseLock` pairs
  around book updates are gone. `Provider/Context.cs` — `MarketsByPrice` is the server's book only (`<server>/...`); no
  shared array uses a context's own directory now.
- Hot path: two volatile stores fewer per book update on the strategy's feed thread, and the book sits in the instrument
  object. Not benchmarked (the user's call). C++: C18 (nothing to port).
- Breaks (realtime only, open): a strategy's P&L series runs on the Clock thread and now reads the instrument's own book
  without a sequence check, as it already read the cached quote; torn values are possible. Proposed fix in Spec.md (the
  trading thread fires the due reminders, as in simulation).
- Tested: the risk suite (50/50, 13/13 on reload), with a new check that a strategy's P&L marks to its own book's quote
  and a GUI-style read-only view of the same strategy marks to the server's book's quote (`Context.TryGetQuote`).

---

## 2026-10-16 — OrderRisk rows move from shared memory into the RiskLayer

- `Provider/RiskLayer.cs` — `private readonly OrderRisk[] _orderRisks` (`OrdersCapacity` rows, indexed by
  `OrderId.GlobalIndex`, allocated in the constructor) and a private `GetOrderRisk`; every use reads it instead of the
  context's shared region.
- `Provider/Context.cs` — the `OrderRisks` region (one per context, under its directory), `GetOrderRisk` and the dump's
  risk line are gone.
- Why: only the RiskLayer of that process ever read or wrote the rows, the Mirror already skipped them (never stamped),
  and no restart reads an old row (a Create resets its slot). One owner; one 512 KB region less per process; rows 64
  bytes apart instead of 128. Not benchmarked (the user's call). C++: P29 (optional, internal). The C# Mirror's
  array ids shift down by one from `OrderTargets` (C3).

---

## 2026-10-16 — shared arrays declared and created grouped by concept

- `Provider/Context.cs` — fields and creation now go: client headers, instruments, subscriptions and the book; then
  positions, limits and exposure as server/local pairs; then orders; then message efficiency, rate limits, core groups
  and latency. Until now each new array was appended last to keep the others' Mirror ids, which bought nothing (the
  layout hash refuses two different builds, and both Mirror ends ship together) and scattered the pairs. The "created
  last" comments are gone; one line says why the order matters. No array changed; the C# array ids did (C++ report C3
  lists them). Deploys with the layout change already pending (L11).

---

## 2026-10-16 — strategy exposure rows under the server's name, so a remote desk sees them

- `Provider/Context.cs` — `_workingRisks` (one region per context, under its own directory) is now two arrays named like
  the position rows: `ServerWorkingRisks` (the firm's, in the old slot, same id) and `LocalWorkingRisks` ([strategy,
  instrument], created last), which each strategy writes, as it writes its `OrderTargets`. `GetWorkingRisk(instrumentId)`
  is per context (as `GetRiskLimit`): each override reads its own array, and there is no "server" accessor (on the server
  there is nothing to tell apart). `GetServerRiskLimit` and `GetServerPositionHeader` deleted for the same reason (the
  server's `GetRiskLimit(instrumentId)` / `GetPositionHeader(instrumentId)` are those rows). `_marketsByPrice` and
  `_orderRisks` stay under each context's directory (the user's call).
- The server also seeds a strategy's `LocalWorkingRisks` row when it allocates the instrument to it (so the region is
  writable on both sides, as `MessageEfficiency`): after a server restart replays the allocations, a strategy that has
  not reconnected yet still has a readable row. The strategy reseeds it at its start, as before.
- Why: the Mirror copies only the server's regions, so a remote strategy workspace's Risk Limits widget could not read
  the strategy's exposure; its `Read()` threw on the unwritten row and the grid came up empty (found on a desk copy of
  `CME_NewRelease`, `Equity_Testing`). The RiskLayer and the widget are unchanged.
- Hot path: the strategy's row moves region, and a client's `GetWorkingRisk` is now a virtual call plus the local index
  (about 1–2 ns per leg, as `GetRiskLimit`). While a Local Mirror runs, its read of a strategy's row costs that
  strategy's next write a cache-line transfer, at most once per pass. C++: P28, L11. Layout hash changes.

---

## 2026-10-16 — the risk desk package: one zip, one double-click

- `Publish\` (new) holds both deploy scripts, each building into a `Staging` folder beside itself (ignored):
  - `Publish\CME\PublishAndDeploy.ps1`: the CME deploy, copied in from `C:\Home\csharp\Scripts\deploy_aot.ps1` (that copy
    is unchanged). It now finds the solution from its own location when no folder is passed, and stages into
    `Publish\CME\Staging` instead of `deploy_stage`; the build, rsync and snapshot are as before.
  - `Publish\RiskDesk\Publish.ps1` builds `Mirror.exe` and `Workspace.exe` (NativeAOT for AVX2, one build node) with
    `Start.bat` and the two config templates into `Staging\BigajRiskDesk\`, and zips it to `Staging\BigajRiskDesk.zip`
    beside that folder. `Start.bat` starts this folder's Mirror unless it runs, then the Workspace.
- `Workspace\WorkspaceConfig.cs` (new) and `Workspace\Program.cs`: with no arguments the Workspace reads
  `WorkspaceConfig.json` beside it (server, directories root, one window per entry, Realtime); the command line becomes
  a one-entry list through the same code. `WorkspaceRunner.RunOnThisThread` takes the list (`WorkspaceRequest` is now
  internal and shared). `Main` brought up to the naming rules (`argumentIndex`) and numbered steps.
- `Mirror\MirrorConfig.cs` `IsConsoleVisible`, `Tools\Application.cs` `DetachConsole`: a hidden Mirror leaves its
  console and writes `Mirror.log`.
- Why: the second trader, the risk desk and a home desk each get the GUI from one zip and a double-click.
- Tested on this PC with a localhost-only copy: a first double-click starts the folder's Mirror (hidden, no console host,
  `Mirror.log` written) and a Workspace that reads its config and waits on `Data\Servers\Realtime\CME_NewRelease`; a
  second double-click starts no second Mirror; a Mirror run from another folder is ignored. Not tested: windows opening
  against a live copy (needs the box).

---

## 2026-10-16 — WorkingRisk names; the Risk Limits widget shows worst-case positions and fills

- `Execution/Order.cs`, `Provider/RiskLayer.cs` — renamed `WorstLongQuantity`/`WorstShortQuantity` to
  `WorstWorkingLongQuantity`/`WorstWorkingShortQuantity` and `AlgoWorstQuantity` to `WorstWorkingFills`. Layout unchanged.
- `Widget/RiskLimitsWidget` — after the limits: `Position`, `FillsThisSession`, `WorstWorkingLongPosition` (position +
  working buys), `WorstWorkingShortPosition`, `WorstWorkingFillsThisSession` (fills + working algo lots); the raw
  `WorstWorkingLongQuantity`, `WorstWorkingShortQuantity` and `WorstWorkingFills` are hidden until turned on. Why: the
  sums are what a limit is compared with. C++: P26's field names.

---

## 2026-10-16 — a manual order is never limited by fills; the risk-limit tests

- `Provider/RiskLayer.cs`, `Execution/Order.cs` — a manual order (ServerStrategy, or booked to a strategy) is out of the fills
  limit entirely, on the server and in a strategy: `OnFill` counts only an algo order's fill; the new
  `WorkingRisk.AlgoWorstQuantity` (24 bytes) holds only the working algo orders' worst, kept in `ApplyWorstQuantityDelta`,
  and the fills room uses it instead of `WorstLong/ShortQuantity`; `ValidateOrder` runs the fills check for algo orders
  only. Why: an algo that runs away and uses up the fills is exited by hand, and that exit must go through. Manual
  orders still move the position and still meet the firm's position limit.
- Hot path: one more add per leg per reservation change, and one select per fill: about 1 ns. C++: P26 updated.
- Spec.md — the server trusting a control's `StrategyId` (0 from a strategy workspace, or a stray -1) recorded as out of
  contract, with the Local Mirror guard it would take.
- Tested: a scratchpad simulation harness ran 54 checks on 2026-10-15 (strategy clip, firm refusal, manual orders, edit
  routing and files, reload, fills room and amend delta, counting, the Closed reset, reason order, refusals not
  discarded): all passed; rerun after this change below.

---

## 2026-10-15 — strategy risk limits; the firm's limit is the master

- `Provider/Context.cs` — two limit arrays named like the position rows: `ServerRiskLimits` (was `RiskLimits`, the firm's,
  per instrument) and the new `LocalRiskLimits` (per strategy and instrument, created last so every other array keeps its
  id). `GetRiskLimit(instrumentId)` is now per context, as `GetPositionHeader` is: the firm's on the server, the strategy's
  own in a client, so the `RiskLayer` is unchanged. `GetRiskLimit(clientId, instrumentId)`, `GetServerRiskLimit`,
  `Context.StrategyId` (the idiom `CreatePosition` used). The server loads each strategy's row at its allocation from
  `<strategy>/RiskLimits`. `PrintLocalSharedArray` dumps both [clientId, instrumentId] arrays.
- `Execution/Order.cs` — `RiskLimit.FromFile`: the last saved line, or Max in a simulation and Min in realtime; the firm's
  and the strategy's loads share it.
- `Provider/Server.cs` — `OnControlRiskLimit` edits the firm's row for strategy 0 and the strategy's otherwise;
  `WriteToRecord` (shared with `OnControlAlgoStatus`) puts a server row on the audit channel and a strategy's on its
  execution channel, where Logging's tap already saves `RiskLimit` rows to that client's `RiskLimits` folder.
- `Provider/Allocate.cs` — `ControlRiskLimit.StrategyId`. `Provider/Client.cs` — a client ignores a `RiskLimit` on its
  execution channel.
- `Widget/RiskLimitsWidget` — shows and edits the principal's rows: the firm's in a server workspace, the strategy's in a
  strategy workspace (on a remote desk a strategy's exposure columns read 0: its `WorkingRisks` are not mirrored).
- Why: the risk desk wants each strategy capped below the firm. Manual orders keep the firm's limit only. Declined: a
  strategy clipping to the firm's room too, and the server checking strategy limits (see Spec.md "Two levels of risk
  limit"). Hot path: the client's check reads its row through a virtual call, about 1–2 ns per leg; none on the server.
- Breaks: a strategy with no file is Min (blocked) in realtime until its limits are set. C++: P27, L11. Builds; not yet run.

---

## 2026-10-15 — max fills per session

- `Execution/Order.cs` — `RiskLimit.MaxFillsPerSession` (28 bytes), `WorkingRisk.FillsThisSession` (20 bytes),
  `OrderRejectedReason` 57 renamed `TooManyFillsPerSession` (was `TooManyOrdersPerSession`, never raised); the worst fields
  renamed `WorstLongQuantity`/`WorstShortQuantity`. `Provider/Allocate.cs` — `ControlRiskLimit.MaxFillsPerSession`.
- `Provider/RiskLayer.cs` — `OnFill` counts `|q|`; `GetAbsAllowedOrderQuantity(target, isFillsRoom, isWithinLimit)` holds
  the fills room (every working lot on both sides may fill, so an amend counts its delta); `ValidateOrder` checks it after
  the position room; `TryClipToRiskLimit` clips to the smaller room; `OnSessionClosed` zeroes the count;
  `ApplyWorstWorkingQuantityDelta` renamed `ApplyWorstQuantityDelta`.
- `Provider/Server.cs`, `Provider/Client.cs` — the instrument's `Closed` zeroes the count, beside the message-efficiency
  day's end. `Client.IsDiscarded` deleted: its simulation-only discard of 57 would now swallow `TooManyFillsPerSession`.
- `Widget/RiskLimitsWidget`, `Widget/RiskLimitEditDialog` — `MaxFillsPerSession` and `FillsThisSession` columns, a "Max
  Fills / Session" input.
- Why: the risk desk's new limit. Not persisted (accepted): a server restart in a session starts the count at 0.
- Breaks: a `.risklimit` line saved before today loads `MaxFillsPerSession` 0 and refuses every order until it is set.
  Hot path: one add per fill, one more leg loop per check and per clip. C++: P26, L11. Builds; not yet run.

---

## 2026-10-15 — a second algo switch: the server's master per instrument

- `Provider/Context.cs` — `IsAlgoLive(strategyId, instrumentId)`: the strategy's row and the server row both Live.
  `ServerPositionHeaders` is now mapped by every context (read-only in a client), created last among the shared arrays
  so a ServerContext's array ids are unchanged; `GetServerPositionHeader`. The server row starts Live at every
  allocation, whatever its file says (a kill switch).
- `Provider/RiskLayer.cs`, `Provider/Position.cs` (`IsAlgoLive`), `Strategy/Algo.cs` — the algo, the client's risk copy and
  the server's risk copy all check both switches.
- `Provider/Server.cs` — `OnControlAlgoStatus` for strategy 0 (a server workspace's Pause/Resume) writes the server row
  only and audits it; a strategy's control writes its own row, as before. Why: the ServerStrategy has no algo, so a server
  workspace's pause used to set a status nothing read.
- A refusal for `AlgoIsPaused` alone was already discarded, so the master never auto-pauses a strategy's own switch.
- Hot path: one more byte read per algo decision and order check; the server's fill write may pay a cache-line
  transfer when a client has just read the row (see Spec.md "Algo pause"). Builds; not yet run.

---

## 2026-10-14 — either Mirror end may dial, set in the JSON alone

- `Mirror/MirrorConfig.cs` — the Local end may now listen: the guard that refused a Local `ListenPort` is gone. Every
  listening end still needs its `IPWhitelist` (a listening box: each risk desk's address) and refuses to start without
  one; the link stays unauthenticated, so the whitelist, a firewall rule to the same addresses and the VPN are its only
  protection. Why: the network path to the ARB office may make a desk dialling the box easier than the box dialling the
  desk. The connector and the Local end already handled links in either direction; nothing else changed.

---

## 2026-10-14 — the GUI shares its plumbing: one refresh timer, row reconciliation, hit-test and menus; three thread races fixed

- Three races between a widget's refresh (timer thread) and a click (UI thread), each touching one collection: Orders'
  Cancel All copied `_active` while a refresh refilled it (could miss orders or throw); Positions' Pause/Resume All
  enumerated `_positions` while a refresh added to it ("Collection was modified"); Send Order's wheel and middle-click
  rebuilt the ladder on the UI thread into the buffers the timer pass was writing (`RefreshLadder`, deleted: the next pass
  redraws within 100 ms). The first two now iterate `Rows`.
- `Widget/Widget.cs`: `WidgetRefreshTimer` (one pass at a time; the next starts after the UI thread has applied the
  last, so a pass never rewrites what a pending post reads; a failed pass is logged, not swallowed), `DataGridRows`
  (`GetDataGridHit`, `ReconcileRows`, `IsScrolledNearEnd`, `CompareOrders`), `WidgetMenus` (`NewMenuItem`,
  `NewTitleMenuItem`, `AddColumnVisibilityMenuItems`, `AddOrderMenuItems`, `NewCopyPathMenuItem`,
  `NewOpenFolderMenuItem`, `OpenInExplorer`), `WidgetHost.OpenMenu`, `IWidget.TypeKey` defaulting to the class name.
  Elsewhere: `OrderState.NewCancel`, `Instrument.PriceFormat`/`TicksToPriceString` (`TicKDecimals` renamed
  `TickDecimals`), `Context.DirectoryName`, `WorkspaceContext.AllocateToManualClient`, `Palette.GetSignBrush`.
- Every widget uses them (8 timers, 7 hit-tests, 6 row reconciliations, 8 column menus, 23 menu items). Also:
  `ColumnRegexFilters` keeps one `Regex` per column and owns its saved state (`ColumnRegexFilterState`, same JSON as
  before); Chart's four series bindings are one `SeriesBinding<T>`; `WidgetContainer` shares drag and resize state;
  Workspace builds widgets in one `NewWidget(typeKey)` (the Widgets menu passes the type in `Tag`) and containers in one
  `AddWidgetContainer`; Send Order keeps each tab's inputs in one place; row view-models notify every pass instead of
  comparing; dead code deleted (unused colours and converter, unbound properties, events with no subscriber, the Widget
  project's own never-run app template: Widget is now a class library).
- Behaviour changes, approved: menu title lines are bold and disabled everywhere; rows follow the source's order; a
  ladder redraws on the next 100 ms pass after an instrument change, the Show My Orders toggle, a wheel or a middle-click.
  Column widths saved before today without a kind: above 1 is a hand-sized pixel width, 1 or 0 was Auto.
- Checked: every project builds; every `{Binding}` and XAML handler resolves; the real Workspace opened all 11 widget
  types against a simulated server (screenshots: columns restored, title-bar buttons, filter and column menus); an
  independent review of the whole diff found no regression. Net about −1,900 lines (Widget, Workspace and helpers).
- After the box test: while a restarted Remote Mirror (or server) refills a desk's wiped copy, the Ladder and Send Order
  read an empty book (`Read()` throws "Slot is empty"), which now logged ten lines a second for the ~5 s refill
  (the old code swallowed it). `Context.TryReadMarketByPrice64` returns false for an empty book; both widgets skip that
  pass (the Ladder before flipping its row cache), and Send Order's instrument picker leaves the price blank. The shared
  timer logs a repeated failure once, and again only after a pass succeeds.
- Not done, by decision: a shared Fills/Audit pager (they sort differently); persisting Audit Trail's filters (new
  behaviour). Kept: Risk Limits' unbound `LongQuantityAllowance`/`ShortQuantityAllowance` (owner to decide), the
  widgets' design-time constructors.

---

## 2026-10-14 — saved grid columns keep their width's kind; one column-layout helper for five widgets

- `Widget/Widget.cs` — `DataGridColumnState` (header, width, width kind, position, visibility) with
  `NewDataGridColumnStates` / `ApplyDataGridColumnStates`, and `DataGridWidgetState` for the widgets whose state is their
  columns only. Replaces five copies: `InstrumentHeadersWidget` (keeps its filters), `OrdersWidget`,
  `MessageEfficiencyWidget`, `RateLimitWidget`, `RiskLimitsWidget` (their save and load are now one line each).
- Why: every copy saved `Width.Value` without its kind, so an Auto column (value 1) came back as 1 px; on the CME desk
  (2026-10-14) a saved default workspace reopened Instrument Headers and Orders with empty 1-px columns. A file saved
  before this change has no `WidthUnit`, so it now loads as Auto (checked against that file: its columns, hidden ones and
  the Instrument Headers filter all load). Net −160 lines.

---

## 2026-10-14 — a Remote Mirror restart rebuilds the open Workspaces; the latency number is the Remote's alone

- `Mirror/Program.cs` — `RunRemote` no longer waits for the last run's Workspaces to close (`WaitForPreviousCopyToClose`
  deleted): when the copy's header is still posted it reuses the copy, wiped as on a server restart. It stops, as before,
  on a copy of other capacities or another build, and on a simulation desk on a copy of another run.
- `Mirror/RemoteMirror.cs` — posts its process id in `<server>/RemoteMirrorProcessId` once it listens.
- `Provider/RemoteClient.cs` — notes the Remote's id at connect; `IsSessionEnded` (a new server or a new Remote) replaces
  the Workspace's own server-id check and decides whether `Dispose` closes; `IsRemoteMirrorAlive`.
- `Workspace/Workspace.axaml.cs` — rebuilds on `IsSessionEnded`. The latency text is `Latency[0]` exactly as the Remote
  writes it, to the microsecond (`0.000 ms`), "Connection broken – reconnecting…" below 0, "Remote Mirror offline" once
  its process has exited (within about 100 ms, however it ended), "Remote Mirror not responding" when alive but not
  rewriting the row for 10 s. Why: the Workspace showed the row's age when longer, so a closed Remote read as a latency
  climbing to 10 s; and a whole-millisecond figure on a steady link looked frozen.
- Restart harness: new R8 (two GUIs open, the Remote killed and restarted: both rebuild under their own names, both calls
  reach the server) passes; R1 now judges the latency's return by its samples (a new link starts at exactly 0).

---

## 2026-10-14 — the Workspace finds its own windows: a server restart rebuilds them

- `Workspace/Workspace.axaml.cs`, `Workspace/WorkspaceRunner.cs` — `Workspace.OpenWorkspaces`, a list each window joins
  when built and leaves when closed, replaces every use of Avalonia's `desktop.Windows`: the server-restart rebuild,
  closing (shut down after the last), saving a workspace's other windows, and `WorkspaceRunner`'s screenshot and close-all.
  Why: Avalonia 12 lists only windows opened after the lifetime starts, and `WorkspaceRunner` opens the first one before
  (a scratch Avalonia 12 app showed `Windows.Count` 0 with it up, 1 after a second opened). On the CME box (2026-10-14) a
  server restart found no window to rebuild: `RestartWorkspaces` ran every 100 ms creating a `ServerContext` each time,
  the latency text stayed blank and the window's calls went to the stand-in the Remote had closed. The same gap made
  closing the first window shut the app with others open, and left it out of saved layouts and close-all.
- Close-all now closes only Workspace windows; other top-level windows go when the app shuts down. Net −16 lines.

---

## 2026-10-14 — a Local Mirror restart no longer reads as a latency spike

- `Mirror/RemoteMirror.cs` — taking a new link starts its latency afresh: the last 10 round trips are cleared, the
  newest-answered-ping time is reset to now, and the first ping goes out at once. Why: the desk's latency includes the age
  of the oldest unanswered ping, measured from the last pong; after a Local Mirror restart that was the old link's last
  pong, so the reconnected desk showed the whole outage (8329 ms on the CME box, 2026-10-14) climbing until the new
  link's first pong; the old link's round trips (high if it was degrading) also stayed on screen for 10 more pongs. Now
  it starts at 0 and climbs only while the new link's snapshot is in flight.

---

## 2026-10-14 — a Workspace rebuilt after a server restart no longer closes another window's name

- `Provider/RemoteClient.cs` — remembers the copy header's `ServerProcessId` at connect; `Dispose` skips the close message
  when the header now names another process. Why: after a server restart a new window can take the old window's GUI name
  before the old window rebuilds; the old window's close then ended the new window's session on the box (its stand-in
  closed, its calls went nowhere). The old session needs no close: it ended with its server.
- Verified with the restart harness rebuilt on today's code: every check passes, T4b included (it failed before); the new
  window's allocation now takes effect in about 1.1 s instead of timing out.

---

## 2026-10-13 — the server owns message efficiency; groups come from CME's security group

- `Data/Instrument.cs` — `InstrumentHeader` gains `sbyte ProductGroupId` (offset 7, was reserved; -1 until allocated)
  and `String4 ProductGroupRoot` (offset 60, was reserved); still 64 bytes. `Instrument.ProductGroupId` reads the header.
- `Data/InstrumentDetails.cs` — new `ProductGroupRoot`: CME's security group (tag 1151), which is not always the root (MNQ
  is NQ, M2K is RY). Databento fills it (the user is adding it there). `Simulator/ServerSimulator.cs` copies it into the
  header. Details files without it can no longer be allocated: regenerate them.
- `Provider/Context.cs` — `ServerContext.AllocateInstrument` assigns the row (`AllocateProductGroupId`, moved from
  `ClientContext`: the group's first instrument claims the next row and loads the group's file). Clients no longer scan,
  claim, load, reset or append; `SaveMessageEfficiceny` is deleted. Why: one shared row was appended by every process
  that allocated it (strategies, Workspaces, the Local Mirror's stand-ins); the day flipped only on the first instrument
  the first client allocated; two clients could claim the same row. The array is writable by the server now (it was
  mapped read-only there).
- `Provider/Server.cs` — on `Closed`, `OnTradingStatusUpdate` resets the instrument's group row, and in Realtime posts the
  day that ended on the audit channel only when the reset changed the row, so once per group. `Dispose` posts every
  group's row on the audit admin channel just before closing the audit link; Logging drains it on close.
- `Execution/RateLimit.cs` — the row is its own record: `MessageEfficiency` starts with `Header<OrderType>` (new
  `OrderType.MessageEfficiency = 18`, `Execution/Order.cs`), 84 bytes, and its constructor is parameterless so a JSON load
  runs the initialisers (an old line, with no `Header` key, loads as type 18; checked in a scratch harness against
  `S:/CME/MessageEfficiency/6B.messageefficiency`).
- `Logging/LoggingServer.cs` — `AuditWriter` appends a posted row to `<server>/MessageEfficiency/<group>.messageefficiency`;
  the sort key puts it at the high-water mark (it has no `OrderHeader`).
- `Execution/RateLimit.cs` — `MessageEfficiency.ProductGroup` renamed `ProductGroupRoot` (one name with the header and the
  details), and the widget's column with it. The files' JSON key changes; an old line still loads, as the server sets the
  field after reading it.
- `Testing/Scenario.cs` — its MNQ/M2K/MYM group dictionary is gone; the details carry the group.
- `Widget/MessageEfficiencyWidget.axaml.cs`, `Widget/RiskLimitsWidget.axaml.cs` — "Copy … File Path" gave
  `<server>/MessageEfficiency/MessageEfficiency/<group>…` (and the same for `RiskLimits`): each passed the folder to a
  helper that adds it again. Both now pass the server's directory.
- Deploy: the C++ server first fills both header fields (report P24, L10); until then C# clients on the box count every
  instrument into row 0. Untested end to end; all projects build.

---

## 2026-10-13 — the Local Mirror's alerts connect under their own name

- `Provider/AlertManager.cs` — an optional `directoryPath` names the Logging connection (`<directoryPath>.alert`; default
  the context's folder, as before). `Mirror/Program.cs` — the Local Mirror passes `<server>/LocalMirror`. Why: on the CME
  box the Local Mirror stopped at startup with `ConnectRefusedException … CME_NewRelease.alert: AlreadyConnected`; the
  C++ server (`CmeServer`) holds `<server>.alert` itself, and Logging keeps one connection per name. Its alerts now go to
  `<server>/LocalMirror/Alerts/<date>.alert` and the same Telegram chat. Deploy the new Mirror to the box.

---

## 2026-10-13 — Instrument Headers opens order entry and ladders; the search widget is gone

- `Widget/InstrumentHeadersWidget.axaml.cs` — right-click a row: "Create Order" and "Open Ladder" after "Allocate X",
  greyed out unless the instrument is allocated to this Workspace's principal (order entry and the ladder need its id
  there).
- Deleted `Widget/SearchWidget` (Instrument Headers finds and filters instruments better), with its two openers: the
  Workspace's Widgets → Ladder menu item and the ladder's "Set Instrument" title-bar item. Ladders are opened from
  Instrument Headers or Positions.
- `Widget/Widget.cs` — `WidgetHost.AddToHost(control, widget)`, with `SendOrderWidget.NewCreateOrder`/`NewAmendOrder` and
  `LadderWidget.NewLadder`, replaces the six copies of "find the Workspace window, build the widget, add it" in Ladder,
  Orders and Positions (each is now one line). A widget outside a Workspace window now logs that it opened nothing.
- Net about −180 lines. Not covered by the restart harness (it has no widgets): check in a Workspace.

---

## 2026-10-13 — restarts: a Mirror restart is a link drop; a server restart rebuilds the desk in place

- `Mirror/RemoteMirror.cs`, `Mirror/Program.cs` — the server's process id in each server header decides: the same server
  means a restarted Local Mirror is just a link drop (Workspaces carry on, stand-ins restart under the same names and
  ids). Another one: that `RemoteMirror` stops reading and `RunRemote` replaces it with a fresh one over the same copy and
  link, which resets every row of the copy to unwritten, applies the new snapshot, and writes the new header and starts
  listening at the heartbeat that closes it. One object per server process, so no old GUI slot survives (a first version
  tracked "stale" GUIs instead; the harness showed a reconnecting GUI landing in another name's old slot and its calls
  lost). Every header's `LayoutHash` is checked; a mismatch, or a server restart on a simulation desk, stops the Remote.
  Nothing goes up a new link until its first header is checked. The start-time check
  (`MirrorHeartbeat.LocalStartTimestamp`, `_localStartTimestamp` on both ends) is deleted.
- `Socket/SharedArray.cs` — `Clear(index)`: a row back to unwritten (sequence 0, zero bytes, frame kept), for the wipe.
- `Workspace/Workspace.axaml.cs` — a remote Workspace that sees a new `ServerProcessId` rebuilds every Workspace of its
  process in place (`RestartWorkspaces`): `ContextManager.Renew()`, then per window capture its layout, `Disconnect()`, take
  the renewed context for its principal, `Connect()` asking for its own GUI number first, `RestoreWidgets` (size,
  position and state untouched; `RestoreLayout` now calls it). The constructor and close handler use
  `Connect()`/`Disconnect()`; closing a window disposes its widgets and stops its refresh timer (they used to run on after
  it closed). A second round of the harness found two GUIs rebuilding seconds apart could swap names (the lowest free one)
  and hit each other's rings; asking for the own number fixes it. A third review: every window is disconnected before any
  reconnects (a fallback number could otherwise be another window's that had not rebuilt), `Open` wraps round the 8
  numbers, only a connected window starts a rebuild (a closed one's queued refreshes started another), and
  `RemoteClient.Dispose` retires its context (`ContextManager.Retire`) instead of unmapping it (a dialog awaited across
  a rebuild read the unmapped view and killed the desk).
- `Provider/Context.cs` — `ContextManager.Renew()`: fresh contexts over the same copy (a strategy context's client id,
  cached instruments, positions and symbol strings start over); the replaced ones stay mapped until exit, so nothing reading
  them can touch freed memory. The GUI's symbol strings move from the static `SymbolCache` (deleted) to
  `ServerContext.GetSymbolStrings` and `WarmSymbolStrings`. `Provider/Client.cs` — `ManualClient.Open` takes the GUI
  number to try first; `TryGetPrincipalName` is renamed `TryParseRemoteGuiName` and also returns that number.
  (`Widget/SearchWidget` is deleted: see the next entry.)
- Kept by design: widgets restore by instrument id (declined: by symbol). Residual: a reader descheduled across the wipe
  and the row's first rewrite could accept a torn row. Start order on the CME box: the Local Mirror after the server has
  loaded its clients and instruments.
- Breaks: the heartbeat packet shrank 8 bytes, so both Mirror ends deploy together. Nothing for C++ beyond the start order
  (P22, C15).

---

## 2026-10-13 — "self-crossing targets" in the Forex simulation: two book fixes

- Symptom: the Testing scenario's Make threw `Self-crossing targets` thousands of times on 2025-11-28 (8,309 alerts),
  because its quote showed the bid 10 or more ticks above the ask. Diagnosis in Spec.md; harnesses in the session
  scratchpad (`selfcross`).
- `Simulator/ServerSimulator.cs` — `InstrumentSimulator` publishes `TradingStatus.Auction` while the session is open and
  its book is crossed (`OnSessionChanged` replaces the timetable's direct `OnTradingStatus` calls; `UpdateTradingStatus`
  runs on every market-data update before the book is published). Why: on the Globex-outage day the real 6E/6A/6C books
  were crossed in CME's pre-open, which live CME reports as PreOpen; the simulator said Open (61% of the alerts).
  Status is now published only on a change.
- `Data/MarketByPrice.cs` — `SideByPrice64.TrySetQuantity`: a delete of a price better than the best is a no-op. It used
  to clear the worse level sharing that ring slot, without a broadcast, so the server's and clients' books diverged
  (replica fuzz: 616 of 3,000 runs before, 0 after). The old far-better-delete special case folds into it. Hot path:
  about +1 ns per update measured (JIT), no allocation.
- Not fixed by these two: a rerun the same day still shows the 6B alerts (13:11, bid 13239 against ask 13224). That 39%
  (6B 13:04 to 13:33, 6C after the reopen) comes from a stale level the real data never had, not, or not only, the ring
  defect; the remaining candidate is Make's own moved order left in the simulator's published book. Open.
- Breaks: nothing on the wire. The C++ server needs the ring fix (cpp_alignment_report_2026-10-12.md P23).

---

## 2026-10-13 — the Mirror takes its config path on the command line

- `Mirror/Program.cs`, `Mirror/MirrorConfig.cs` — `Mirror <absolute config path>` reads that file; with no argument,
  `MirrorConfig.json` in the working directory (was: always beside the executable). `LoadOrCreate` and `ThrowIfInvalid`
  take the path, and every refusal names its full path. Why: one build serves both roles from separate files, and the C++
  server's main can start the Local Mirror with its config wherever its working directory is. `DirectoriesRoot` still
  resolves a relative folder beside the executable, as the Workspace's `-d` does.
- Breaks: a Mirror started from another folder with no argument no longer finds the file beside the executable; start it
  from that folder or pass the path.

---

## 2026-10-13 — Logging polls every 100 ms live

- `Logging/LoggingServer.cs` — `PollerLoop` sleeps 100 ms after each pass in `Realtime` (was a continuous spin). Why:
  each poll reads the line a writer writes next, so nearly every message write on the trading server paid about +330 ns
  to take that line back from Logging's cores; now at most the first one or two writes per ring per 100 ms do.
  `Simulation` keeps the continuous poll (a backtest at Max speed could lap a 2 MB ring in 100 ms). The redundant
  empty-set branch is folded into the pass (same behaviour). The `WatermarkMargin` comment is corrected: the margin covers
  one pass's drain, not the poll interval, so it stays 10 ms.
- Costs: alerts and strategy logs land up to 100 ms later; a client's audit file up to about 200 ms later (records within
  the 10 ms ordering margin of the newest wait for the next poll); a crash can lose up to about 200 ms of unappended
  lines. Tested on the dev PC (scratchpad loggingpollverify: 0 lost of about 100,000, 0 inversions, typically 80 ms,
  worst 167 ms in normal running); not measured on the CME box. See Spec.md "Logging polls every 100 ms live".

---

## 2026-10-13 — `ServerHeader.ServerProcessId`; the Local Mirror exits with the server; a restart names why it cannot start

- `Provider/Allocate.cs` — `ServerHeader` gains `int ServerProcessId` at offset 173, after `Persistance`; every earlier
  offset is unchanged and the size check is now 177 bytes. Why: nothing in shared memory said which server process wrote
  the header, so nothing could tell a dead server from a live one.
- `Provider/Context.cs` — `ServerContext.Connect` stamps it with `Environment.ProcessId` beside the ServerStrategy reservation,
  so every host (Server, ServerSimulator, tests) gets it without setting it. When the post is refused (the previous run's
  header is still there because some process maps it) it now says which case: "already running as process N" or
  "previous server (process N) has exited, but other processes still map its shared memory; stop its clients…" (was
  "Failed to write ServerHeader to shared memory"), and disposes its handle first, so an in-process retry is not blocked
  by it. Overwriting a dead run's header was declined: the server would start on that run's rows and rings (Spec.md).
- `Mirror/Program.cs` — `RunLocal` runs while the server's process is alive (`ProcessId.IsAlive(ServerProcessId)`, every
  pass) and then exits. Why: a dead server's stand-ins are read by no one, and the server cannot restart while the Local
  Mirror maps its header. It checks once right after attaching, before its `AlertManager`: started on a dead run's header,
  it exits at once instead of waiting forever in the `AlertManager`'s connect to that server's Logging, which had exited
  with it (the test's one failure). Started before any server, it waits for one. Each server run needs its own Local
  Mirror (the C++ server's main will start it). Residuals in Spec.md: a server dying during that connect, and a reused
  process id.
- `Mirror/RemoteMirror.cs` — `GetLatency` returns -1 ns as soon as the link is down, not only after 10 s without a pong,
  so a remote Workspace shows "Connection broken" within one network trip of the Local end exiting.
- `Mirror/RemoteMirror.cs` — when a restarted Local end makes the Remote exit, it first writes -1 ns into `Latency[0]`.
  Why: the test showed it froze a positive value there (2,687 ms, a link up but no pong yet), so the desk's Workspaces
  showed a climbing number for up to 10 s instead of "Connection broken".
- `Workspace/Workspace.axaml.cs` — a Workspace beside the server (its manual client is not a `RemoteClient`) shows
  "Disconnected – server stopped, close this Workspace" beside the clock once the server's process has exited (checked
  each refresh). Why: its clock just froze before, and while it stays open it blocks the server's restart.
- Breaks: the header layout. The C++ `Provider/Allocate.hpp` must add the field and stamp `getpid()` in the same deploy
  (cpp_alignment_report_2026-10-12.md P22, L9); without it a Local Mirror reads process 0 and exits at once. Both Mirror
  ends and every Workspace deploy with it (the server-header packet grew 4 bytes).

---

## 2026-10-12 — remote desks: a `RemoteClient` passes every call to the Local end's ManualClient; the remote copy has one writer

- `Provider/RemoteClient.cs` (new) and `IManualClient` — a remote Workspace's manual client is a pass-through: each call
  (`OnOrderTarget`, `OnAllocateInstrument`, `OnControlAlgoStatus`, `OnControlRiskLimit`) goes up its ring to the Remote
  Mirror and on to the stand-in ManualClient the Local end runs under the same name and client id, which does the slot,
  risk check, target row and send. It holds no order state and writes no row, so the remote copy's only writer is the
  Mirror, applying the Local end's rows: an order appears once the Local end has it, never at the click. Why: the remote
  side guessing order state caused every link-loss defect of the last week (L, O, P/M, N, J, the half-sent race).
- `Mirror/` — `MirrorPublisher` is renamed `LocalMirror` and `MirrorSubscriber` `RemoteMirror` (files too), after the two
  roles; the `GuiReply` packet is `AllocatedClientId` (it carries what the Remote's `AllocateClientId` hook returns: a
  client id or a negative `ConnectRefusal`), with `ApplyAllocatedClientId` and `SendAllocatedClientId`. Entries below this
  one use the old names.
- `Mirror/RemoteMirror.cs` — deleted `ReconcileGui`, `CloseOutGui`, the forwarded bits, readiness bits, the `ApplyRow`
  skip rules and order states pushed into GUI sockets (333 → 227 lines). Only a RemoteClient attaches: a plain
  ManualClient is refused `ConnectRefusal.RemoteDesk` (new, -7) and `ManualClient.Open` opens a RemoteClient instead, so
  only a live Remote Mirror makes a Workspace remote. Remote GUI names end `@<machine>`, so no CME-box Workspace can take
  one during an outage.
- Latency display: one link per remote machine, one number. `Context.GetLatency(coreGroupId)` is a new shared array
  (`<server>/Latency`, a `Tools.Duration` per CoreGroup, below 0 = disconnected), appended after `WorkingRisks` so
  earlier array ids keep their mirror order. The Remote Mirror pings the Local end every 100 ms, the Local end echoes each
  ping straight back, and the Remote writes `Latency[0]` in the copy every pass: the worst of the last 10 round trips, or
  the age of the oldest unanswered ping when longer, -1 ns after 10 s without a pong. All Mirror timing (ping, pong, the Workspace display) uses `Timestamp.StopwatchNow` (new in `Tools/Timestamp.cs`: the machine's monotonic `Stopwatch` as a `Timestamp`) and `Duration`. A remote Workspace shows it beside the
  clock (or how long since the row last changed, so a dead Remote Mirror climbs too) and "Connection broken –
  reconnecting…" when below 0 or unchanged for 10 s. Clicks while the link is down are dropped; the number is the signal.
- `LocalMirror.IsPublishDue` (was `HasQueuedPackets`) — the Local end also publishes on the same pass when any stand-in
  ManualClient reads an order state from the server (its `OrderState` event sets a flag that `Publish`
  clears). Before, nothing was queued for an order once rejects stopped travelling, so its rows waited for the 100 ms
  tick (smoke run: shown 139 ms after the click while the server had it at 39 ms). Still one publish per pass.
- `Mirror/TcpLink.cs` — the constructor closes its socket if it throws (production review S13); the accept path leaked one
  socket handle per connection that failed while its link was built. Also fixes the truncated "gives up as soon" comment.
- `Provider/Context.cs`, `Mirror/MirrorPacket.cs`, `Mirror/LocalMirror.cs`, `Mirror/Program.cs` — layout check (production
  review S8): `Context.GetLayoutHash()` fingerprints the array layout (FNV-1a over each array's row size and capacity);
  the Local end sends it in every `MirrorServerHeader`, and `RunRemote` throws at startup when the desk's own differs,
  naming both values. Before, a desk on a different build silently put rows into the wrong arrays (adding `Latency` this
  week shifted every later array's number). Breaks: the server-header packet is 4 bytes longer; deploy both ends together.
- `Mirror/RemoteMirror.cs`, `Mirror/LocalMirror.cs` — the GuiList timer, `AllocateClientId`'s 10 s deadline and the 3 s
  refused-start cache time elapsed with `Timestamp.StopwatchNow`, not the wall clock (production review S9). Before, a
  backward wall-clock step (Windows after sleep, a time-sync correction, a manual change) stopped the GuiList for the size
  of the step, so a Workspace closed meanwhile kept its stand-in and its orders working at the exchange. The Local end's
  start time stays on the wall clock: it identifies a run, it does not measure time.
- `Mirror/TcpLink.cs` — `DialTcpLink` cancels a connect after 2 s (`CancellationTokenSource`, awaited) instead of
  abandoning it with `.Wait(2000)` (production review S2). An abandoned connect task faulted unobserved and the Local
  Mirror's AlertManager alerted `UnobservedTaskException`: with the home PC off, about one Telegram alert every 3 s all
  night. The dial log now shows the real cause (refused, canceled) instead of "One or more errors occurred".
- `Mirror/LocalMirror.cs`, `Mirror/Program.cs` — the Local end queues each pong instead of writing it straight back, so it
  goes out after the publish it triggers on the same pass, and the 100 ms publish timer is deleted (each remote's ping,
  every 100 ms, now drives the publishes; with no remote connected nothing is published). Why: a pong written straight
  back proved only the link, so a Local end that answered pings but no longer published (a throw in `Publish`) showed a
  healthy latency over a frozen screen; now it reads as a stall. The latency is still a round trip, now including one
  Local pass and publish (loopback smoke: 32 ms before and after; a `Publish` made to throw now climbs to "Connection
  broken" instead of showing 32 ms). `IsPublishDue` also covers a remote not yet synced: without that, a freshly started
  Remote (which pings only once it has the server header) and the Local end each waited for the other, and the link
  dropped and redialled every 10 s forever. About −3 lines.
- `Provider/Context.cs` — `LeggedHeader.GetLegHeader` is set only by the first `ServerContext` (`??=`), never by a
  `ClientContext`, and cleared by `ServerContext.Dispose` when it is its own (production review B2). Before, every context set it to itself; in the Local Mirror a closed
  stand-in left it pointing at its disposed context: the next spread lookup threw `ObjectDisposedException`, so a remote
  spread allocation was silently dropped and a spread reject alert named `UnknownSymbol_<id>` (a lookup racing that
  `Dispose` on the AlertManager thread could read unmapped memory). Verified on the loopback harness: both fail before,
  both pass after. +3 lines, cold path.
- `Mirror/MirrorConfig.cs`, `Mirror/TcpLink.cs` — `IPWhitelist`: a listening end accepts only these IP
  addresses and closes any other connection at once; `ThrowIfInvalid` refuses a listener with the list empty or holding a
  non-IP. Why: on a Remote any new link replaced the live one, so an internet scanner touching the port made the Local end
  close that desk's stand-ins and the server cancel every remote order (production review B3). Breaks: a Remote's
  MirrorConfig.json must now list the CME box's egress address.
- `LocalMirror.ApplyMessage` — the 1 s age check is deleted, with what only it used: `MirrorMessageHeader.CopyTimestamp`,
  `MirrorHeartbeat.PublishTimestamp`, the Remote's `_copyTimestamp` and `s_maximumMessageAge`. Every call that reaches the
  Local end is now made on its stand-in, however late: a call clicked during a stall under 10 s reaches the server when
  the stall ends (Spec.md "Calls are not aged"). Breaks: the message and heartbeat packets are 8 bytes shorter, so both
  Mirror ends must be deployed together.
- No Logging on a remote desk: the Remote Mirror starts none; a RemoteClient Workspace creates no AlertManager. The Local
  Mirror's `Program.RunLocal` runs one `AlertManager` on the server's context: its loop's exceptions and every stand-in's
  rejects reach Telegram from the CME box.
- `Provider/Client.cs` — `OnOrderRejected` and `OnOrderState` back to their committed shape (the id-only client-side
  Create rule and `DeallocateOrder` existed only for remote GUIs). `InstrumentHeadersWidget` follows the server's
  allocations, so the remote `Instrument` event is gone.
- Code: net −44 lines (.cs/.axaml). Smoke run against a simulation server: 14 of 16 pass; the 2 failures are by design:
  a reject does not reach the remote Workspace itself (it reaches Telegram, as for a Workspace on the CME box).
- Breaks: both Mirror ends and the Workspaces must be deployed together (wire and ring shape changed).

## 2026-10-08 — review fixes: `PendingNew` renamed `InFlight`, an order shows in the GUI from the click, a full client disposes (`cpp_alignment_report_2026-10-07.md` §4.4, §4c)

- `Execution/Order.cs` — `PendingNew = 1` is now `InFlight = 1` (same value). New `OrderState.NewInFlight(in OrderTarget)`
  builds the state of a Create the exchange has not acked (Active, InFlight, nothing filled, Seq 0).
- `Provider/Server.cs` — `OnOrderTarget`'s Create branch builds its state with `NewInFlight` (was an inline initialiser).
- `Provider/Context.cs` — `OrderEnumerator` finds a slot by its target row and shows an order the server has not answered
  as `NewInFlight(target)`. Before: a fresh slot's order was hidden until the server answered, a reused slot's showed as
  an empty state with id 0 (two such rows merged in the grid), and a refused Create in a reused slot showed as a phantom.
- `Widget/OrdersWidget` — a `StateReason` column.
- `Execution/Order.cs` — builders replace hand-copied initialisers (behaviour-preserving): `OrderTarget.NewOrderRejected(reasons,
  source)` in `Client.Reject`, `Server.OnOrderTarget`, `ServerSimulator` and `MirrorPacket.NewConnectionBrokenReject` (was
  `CreateConnectionBrokenReject`); `OrderState.NewRejected(in OrderRejected, out OrderState)` (out, not a return: a return cost an extra 64-byte copy, +4.7 ns per refused Create, measured) in `Server.OnOrderRejected` (on the live row)
  and `MirrorSubscriber.WriteRejectToGui` (on `new OrderState()`, as before). `GetInFlight` is now `NewInFlight`.
- `Execution/Order.cs`, `Data/Instrument.cs`, `Data/Tick.cs` — hot row constructors inline (behaviour- and layout-neutral:
  sizes, offsets, constructor bytes and JSON verified identical): `[method: MethodImpl(AggressiveInlining)]` on the
  parameterless constructors of `OrderRejected`, `OrderState`, `OrderTarget`, `Fill` (the compiler zeroes every field, so
  the JIT judged them too big); `fixed byte _reserved[]` became plain `byte` fields (`Fill`: `Size = 64`; `Header<T>`: its
  `Size = 4` already reserves them), removing a stack-cookie check from every frame holding one; `OrderRejected`'s static
  constructor became a constant mask (`OrderDiscarded`), so `IsDiscarded` inlines; `Header<T>`'s static constructor (the
  one-byte enum check) moved into its constructor as a JIT-time constant, free for a byte enum.
- `Execution/Order.cs` — `OrderState.NewInFlight(in OrderTarget, out OrderState)` and `OrderTarget.NewOrderRejected(reasons,
  source, out OrderRejected)` build as constructor, then field stores, into the caller's variable (the server's InFlight
  state straight into its row); `new() { ... }` built a temporary and copied it (measured about +7 ns per Create and per
  server reject). Same shape as `NewRejected`. Output verified byte-identical on populated orders.
- `Mirror/`, `Provider/Client.cs` — link recovery is exact, and the Mirror never makes up an OrderState (design A with
  DeallocateOrder; design B, a server-side age check, was built and measured, and rejected: a re-sent Create could overwrite a live
  order's state):
  - `Client.DeallocateOrder` (target done, position no longer counts it, slot free) is used by a Done state and by the refusal of
    a Create the server never saw (source `Client`), so a `Client` ends that order itself. Before, the Remote wrote a made-up
    Done/Rejected into the copy and the GUI's channel (`WriteRejectToGui`, deleted), which needed the phantom guard in
    `ApplyRow` (deleted).
  - `MirrorSubscriber.ReconcileGui` (issue J): on each GuiReply, every order the GUI still waits on that the server has no
    row about is refused `ConnectionBroken` as a Create. Before, an order lost in a dying link stayed InFlight with its slot
    taken until the Workspace restarted.
  - `ApplyRow` skips a row whose bytes the copy already holds, so a snapshot no longer re-delivers every state to a GUI.
  - `MirrorPublisher.PublishRows`: a row skipped mid-write while a remote takes its snapshot counts as changed next pass;
    before, it never reached that remote unless it changed again.
  - The Remote closes a dead link at once, so the Local end redials about 10 s sooner.
- `Mirror/MirrorPublisher.cs` — each GUI command is sent (`ManualClient.WriteSocket`) at the end of `ApplyMessage`, where
  it was aged, instead of in `Read` step 4 (which now only reads): nothing slow in the rest of the pass can push an order
  that passed the 1 s check past it, and a GUI detached later in the same batch no longer takes its last commands with it.
- `Mirror/MirrorPublisher.cs` — the 1 s age check refuses every order target alike (`ConnectionBroken`), cancels included,
  for one simple rule (it exempted cancels since the second rerun). A late cancel is now refused like any other: its order
  keeps working, and the operator sees the reject and cancels again.
- `Provider/Context.cs` — a strategy workspace lists every order booked to its strategy, whichever client sent it
  (`Context.EnumerateOrders(instrumentId, strategyId)` walks every slot with a `StrategyId` filter;
  `WorkspaceContext.EnumerateOrders` passes `-1` for a server workspace, else the ManualClient's strategy id). Before, it
  listed the algo's slots plus this GUI's, so a sibling GUI's manual orders for the same strategy (another Workspace, a
  remote desk) were invisible and could not be cancelled. `CompositeOrderEnumerable`/`Enumerator` and the per-context
  `EnumerateOrders` overrides are deleted (about -135 lines).
- `Mirror/MirrorSubscriber.cs` — `CloseOutGui` (defect N): on the GuiReply that admits a new Workspace process, before it
  is released from `AllocateClientId`, every target row its dead predecessor left Active with no server row about it is
  marked Done in the copy, as `Server.TryCloseOutOrders` settles a dead client's rows. Before, a Workspace restarted under
  the same name showed such an order (lost with the link, or refused before the server saw it) as InFlight forever: its
  refusal was in the queue the new process skips (`Client.Recover`), and a cancel of it was dropped by the Local end.
  About +19 lines, one file.
- `Provider/Client.cs` — `OnOrderRejected` ends an order on a client-side Create refusal matched by id alone, not id and
  seq. Before, an amend or cancel sent before the refusal arrived moved the target's seq on, so the refusal looked stale and
  the order hung InFlight with its slot taken: a Create and its cancel both refused as too old by the Local end (M, slot
  leak), a cancel clicked just after `ReconcileGui` refused a lost order, or a cancel arriving fresh after its Create was
  refused as too old (both dropped silently by the Local end's `ManualClient.Amend`). Safe: such a Create never reached the
  server, so nothing sent after it can be live; ids carry a generation, so a reused slot never matches. Every other refusal
  still needs the same seq. Measured (wf10 BenchmarkDotNet): +0.37 ns per server refusal, +0.5 ns per client-side Create
  refusal, 0 allocated; a refusal only, never a send.
- `Mirror/MirrorSubscriber.cs` — `ReconcileGui` refuses only orders the Remote sent and nobody answered: a per-GUI
  `Bitset64` (`_forwardedLocalIndicesByClientId`) is set when step 4 sends an own order, cleared by its Done row
  (`ApplyRow`) or a refused Create coming down (`ApplyPackets`), and cleared by `ReconcileGui`, which no longer requires the
  target to be Active. Fixes, found by the wf10 harness and its design review: a Create clicked just before a GuiReply
  (or whose row was written but not yet its message) was refused and then sent, so the GUI showed refused while the order
  was live (L, high); a refusal a frozen Workspace had not read (Remote not-ready, Local age check or ManualClient refusal,
  or a previous `ReconcileGui`) was repeated (O); a lost Create whose cancel was refused during the outage leaked its slot
  (P). Designs without the bit were checked and rejected: nothing the Remote can read at the GuiReply separates a lost order
  from one already refused (Spec.md "Only orders sent and never answered are reconciled"). About +12 lines.
- `Provider/Context.cs` — the walk shows an order the server has not answered only for the workspace's own GUI client
  (`EnumerateOrders(..., inFlightClientId)`; `WorkspaceContext` passes `Manual.ClientId()`). Another client's order is
  listed once the server's state row is about it. Before, a GUI could cancel another client's in-flight order; that cancel
  travels a different channel, could reach the server ahead of the Create, and was dropped while the order went on working.
  Hiding it replaces a per-action guard in every widget (about +6 lines instead of +12).
- `Socket/Socket.cs` — `ReadOnlySocket` no longer latches closed: `TryRead` returns `Closed` for a close message and reads
  on after it; its `_isClosed`, `IsClosed`, `Close()` and the clears in `Recover`/`Reset` are deleted, and `Socket.Close`
  closes only the writers. Fixes Logging's audit tap going deaf to a client's orders after its first close: after any
  reconnect under the same name the audit had the server's answers but none of the operator's orders, amends or cancels.
  The `ServerSocket` already ended the session through its Open gate, so nothing else changes (see Spec.md "A reader
  never latches closed").
- `Provider/Server.cs` — `CancelAllOrders` is now `TryCloseOutOrders`, true once nothing waits on the exchange;
  `IsClientReady` is just that call, and `HasActiveOrders` / `IsOrderActive` are folded in (one walk, one read per slot).
  It closes out a Create the server never read (target Active, state row still the slot's previous order): stamped Done, its
  cancel still sent; before, that cancel was always refused and the name stayed `NotReady` for the week. It also repairs a
  target row the dead client left mid-write when the slot is not working (before, only working slots were repaired).
  A Create counts as unread only once the client is drained: a request/acknowledge handshake (`OnClientClosed` bumps a
  request with `Interlocked.Increment`; each CoreGroup thread acknowledges it at the end of a `ReadExecution` pass, writing
  only when it moved) proves no Create read just before the close is still being handled; until then its row keeps
  Active + Cancel, so the vendor's replay-on-ack can cancel it. The state row is read with `TryRead` (a torn read of a row
  the CoreGroup thread is writing could skip a live order). `Provider/Client.cs` — `ManualClient.Open`
  asks a `NotReady` name again once a second, for up to 5 s, before moving on to the next number (which took another client id for the
  week and could not see the stuck orders); only `AlreadyConnected` moves on.
- `Provider/Server.cs` — each cancel `CancelAllOrders` injects (a client closed, or a refused reconnect) is written to the
  client's server-to-client channel before it is sent, so the client's audit shows the cancel before its Done/Canceled (it
  was in no audit file). `Provider/Client.cs` ignores an `OrderTarget` on that channel instead of throwing.
- `Provider/Client.cs` — `Dispose` no longer throws when all 64 order slots are active (an unexplained guard from the first
  commit): the Mirror's `DetachGuis` threw there on every pass for a remote GUI with 64 working orders, so the Local mirror
  stopped for every remote and those orders were never cancelled (the socket never closed). Any client now closes when full.
- Breaks: audit files store the enum by name. Lines written before the rename say `"PendingNew"`, fail to parse, and are
  skipped by the Audit Trail; text searches must use the new name. Deploy with the C++ rename (it writes the name too).

## 2026-10-07 — a connect is always answered; the previous-orders check moves to the server; remote-mirror groundwork (`cpp_alignment_report_2026-10-07.md`)

Complete in C# and run (see Evidence). Deploy the server and every client together: an old client
takes a negative refusal code as its id.

- `Socket/Socket.cs` — the server answers every connect request exactly once. The reply's
  `SocketHeader.ClientId` is the id when 0 or more, otherwise a new `ConnectRefusal`
  (`NoClientIdAvailable -1, ServerError -2, AlreadyConnected -3, Closing -4, ReservedClientName -5,
  NotReady -6`); the layout is unchanged. Today's three silent returns (no id, already Open,
  Closing/Closed) left the client in `Connect` forever. `PollLetterBox` takes the request,
  `DecideConnect` decides, and the new `ReplyToClient` stores the answer (also used by `OpenClient`).
  A throw while deciding is answered `ServerError`; the listen loop's pass is wrapped in try/catch,
  so a bad request or a `ClientOpened`/`ClientClosed` handler no longer ends the thread that notices
  dead clients and cancels their orders. A request's own `ClientId` is forced to -1 before
  allocating. A first attach builds the socket before firing `ClientAllocated` (was the reverse; as
  `LoadClients` does). `ReplyToClient` empties a reply left by a client that died before reading it
  (Linux keeps the region), which used to spin the listen thread forever. New hook
  `IsClientReady(clientId)`, asked only when no live process holds the name (Detached/Disposed);
  false is answered `NotReady`. Client side: `ClientSocket.Connect` returns the id or throws with the
  refusal (`Closing` is re-asked every 100 ms under a fresh timestamp; the reply is matched on name,
  timestamp and process id). A refused socket is disposed, never closed: a second process maps the
  same rings as the live one, and `Close` would end the live session and cancel its orders. The exit
  action is kept and cancelled on `Dispose` (it closed regardless at shutdown, the same danger, and
  threw `ObjectDisposedException` after every `Client.Dispose`). `IsClosed` throws instead of
  returning -1.
- `Provider/Server.cs` — `IsClientReady`: a client whose previous process left an Active order is
  refused `NotReady`, and `CancelAllOrders` runs again (the cancel on close can fail). A name that is
  Open (connected and trading) is answered `AlreadyConnected` and its orders are never touched.
  `HasActiveOrders`/`IsOrderActive` define "still working" once, for both: the server's state row
  decides once it is about the slot's order (same `OrderId`), otherwise the client's target row
  (a Create not processed yet). Not "state Active or target Active", `CancelAllOrders`'s old test:
  `CancelAllOrders` stamps the target row Active and nothing sets it back, so a process that died
  with a working order was refused `NotReady` forever after the exchange cancelled it (found by the
  runtime harness). `CancelAllOrders` no longer re-cancels an order whose state row is Done. Behaviour change: `CancelAllOrders` now also runs on
  every refused connect attempt (each lifts the target's `Seq` by 1,000,000; accepted, not capped).
- `Provider/Client.cs` — `ThrowIfPreviousOrdersActive`, its `OrderRisk` clear and the 100 ms sleep
  are gone: the server admits a process only once every previous order is Done, and their last
  messages are in the ring long before `Recover` runs (milliseconds after admission); `Recover` stays.
  The clear was redundant: a validated Create resets its row (`RiskLayer.cs`, now commented), and
  nothing reads a slot's row before the process's own Create on it. A constructor that
  throws after `Connect` now calls `Dispose()` (base constructor and `ManualClient`'s body), so the
  server releases the name; it used to stay Open for the life of the process, and a retry in the
  same process hung. `Dispose` tolerates a half-built client (`_instrumentData ?? []`,
  `Context?.Dispose()`).
- `Provider/Context.cs` — `ServerContext.AllocateClientId` returns `ReservedClientName` (a client named
  after the server) and `NoClientIdAvailable` (no free id) instead of throwing, so the client hears the
  reason; `Server.LoadClients` throws on a negative result, keeping a broken clients file loud at
  startup. `TryGetClientId(in String128, out int)`: one name lookup for
  `ClientContext.GetClientIdFromMap` (same exception as before when absent),
  `ServerContext.AllocateClientId` (same outcome) and the mirror. `GetSharedArray(arrayId)` replaces
  `Mirror()`/`EnumerateSharedArray()`; `SharedArrayEnumerable` deleted (its seq test missed every
  field written in place: Timestamp, TradingStatus, QuantityAhead, RateLimits).
- `Socket/SharedArray.cs` — byte-level `RecoveryWrite(int, ReadOnlySpan<byte>)` beside `Write`;
  both go through `AsValue` (length check).
- `Provider/TCPServer.cs`, `Provider/Program.cs`, `Provider/Properties/launchSettings.json` deleted;
  `Provider.csproj` is a library. New `Mirror` project (in `HFT.slnx` and `Build.csproj`), a stub
  until the remote-workspace mirror lands. `Widget/SendOrderWidget.axaml.cs` comment no longer cites
  TCPServer.
- `Provider/Context.cs` — `Context.DirectoriesRoot` (static, default `S:\`, i.e. `/mnt/S/` on Linux)
  replaces the hard-coded `S:\` in `ClientContext`/`ServerContext.DirectoriesPath`; a program may set
  it at startup before any path is built. Paths and shared-memory names are unchanged without an
  override (checked: all four Realtime/Simulation directory paths equal the old strings). For a remote
  risk desk with no S: drive. `Workspace/Program.cs` — `-d <DirectoriesRoot>`, relative to the
  executable. `Mirror/MirrorConfig.cs` — `MirrorConfig.json` beside the executable (role, server name,
  clock mode, listen port, dial addresses, DirectoriesRoot); a missing file is written with defaults and
  the program stops naming it. Telegram keeps `S:\Telegram.json` (Tools cannot see Provider), so a
  remote desk sends no Telegram alerts.
- `Mirror/` — the remote-workspace mirror (Spec.md "Remote workspaces"): `TcpLink`/`TcpLinkConnector`
  (plain TCP, length-prefixed packets, reader and writer threads, 10 s silence timeout, redial every
  second; loopback-tested), `MirrorPacket` (Row, Message, Heartbeat, GuiList, GuiReply; names travel
  relative to `Context.DirectoriesRoot`), `MirrorPublisher` (Local: byte-compared rows every 100 ms,
  one ManualClient per listed remote GUI, closed when the GUI goes so the server cancels its orders;
  GUI commands replayed through it), `MirrorSubscriber` (Remote: the copy, a `ServerSocket` under the
  server's name, GUI ids from the Local end's `GuiReply`, refusals and `ConnectionBroken` for a GUI no
  ManualClient serves, Logging told about each GUI so its Audit Trail works), `Program` (config,
  startup, the two loops). `Socket.cs`: `ConnectRefusedException` carries the refusal reason.
- `Socket/Protocol.cs`, `Socket/SharedArray.cs`, `Provider/Context.cs` — every `SharedArray` row is framed at
  construction (`Protocol.Stamp`: `Magic` and `Length` where missing, never `Sequence`). The end-to-end test found the
  mirror shipped no order state: rows edited under the lock never get a frame from `Write`, and `TryRead` read them as
  Empty (the ServerStrategy allocation row too, so a remote server workspace refused its own orders). The server-header
  alias (a one-row array over the header `LetterBox`, "array 0") is deleted: the `LetterBox` reads `Length` as "posted",
  so a stamp would fake a post. The Mirror sends the header as its own packet (`MirrorPacketType.ServerHeader`) first in
  every pass; the remote posts the first into its `LetterBox` (`TryStore`) and writes later ones into that entry. The
  publisher skips a row being written (odd seq) instead of letting `TryRead` spin, forever on a row a dead client left
  mid-write (it stalled the Local Mirror in the test, and a GUI order then reached the exchange 13 s late).
- `Mirror/` — a Create refused before the server saw it (by the GUI's stand-in ManualClient, which checks 100 ms after the
  GUI did, or by the mirror) left the remote GUI's slot busy for good: no Done row follows a refusal the server never
  made. The Remote now writes the Done/Rejected state before any source-`Client` Create reject
  (`MirrorSubscriber.WriteRejectToGui`), which also replaces its own `ConnectionBroken` path; `ConnectionBroken` rejects
  are source `Client`. The Local end refuses an order that waited more than 1 s after arriving (`TcpLink` stamps arrival)
  instead of sending it late.
- `Mirror/` — order age is now measured on the Local end's own clock: each heartbeat carries its `Stopwatch`, the remote
  echoes the latest in every GUI message (`MirrorMessageHeader.CopyStopwatchTimestamp`), and an order echoing more than
  1 s ago is refused. The arrival stamp it replaces (removed from `TcpLink`) missed a stall of the whole process: the
  rerun froze the Local process 3 s and an order was acked 2.6 s after the click. `PublishRows` reads with the new
  `SharedArray.TryCopy` (never waits on a row mid-write; the odd-seq check before `TryRead` left a window). A Create the
  Remote refuses also gets its Done/Rejected written into the copy's state row, so the GUI's grid shows the refusal.
- `Mirror/` — from the second rerun: a cancel is never refused for age (a stall threw cancels away); the Remote takes the
  echoed Local clock before applying its pass (a stalled Remote stamped an old click with the newest heartbeat, and the
  order reached the server 2.5 s late); an attached GUI's state row from a snapshot no longer replaces the Remote's
  Done/Rejected for the slot's current order (a phantom order after a link drop); `MirrorPacket.RewriteName` throws a
  clear message when a name exceeds 128 characters (a long remote install folder crashed it with `FixedString<128>`).
- `Provider/Client.cs` — in simulation only an `AlgoClient` clears its audit files at startup; a GUI never touches them, so
  GUIs (and the Mirror's stand-ins after a link drop) restart within a run. `Workspace/Program.cs` — the simulation clock
  holds while the copy's header reads 1970 (a remote link down) instead of running unpaced.
- `Provider/Context.cs` — `OrderEnumerator.MoveNext` skips a slot mid-write instead of retrying: it spun forever on a row
  a dead client left mid-write, hanging the GUI's ladder, orders and send-order widgets.
- `Provider/Client.cs`, `Workspace/Workspace.axaml.cs`, `Mirror/MirrorPublisher.cs` — several workspaces per principal
  (strategy or server), on any machines. GUI names are `<principal>_GUI<n>` from 0 (was `<principal>_GUI`, so the first
  GUI's folder moves to `_GUI0`; its earlier audit stays under `_GUI`, and a mid-week restart's `LoadClients` holds the
  old name's id until Monday). `ManualClient.Open(principal, server)` takes the lowest free number, skipping
  `AlreadyConnected`/`NotReady`, at most 8; the constructor takes the GUI name and the principal explicitly instead of
  adding or stripping "_GUI". The Local Mirror opens exactly the name the remote lists (`TryGetPrincipalName`) and, within
  3 s of refusing a name, repeats that refusal at once instead of staying silent (the remote used to wait 10 s).
- `Spec.md` — new "Connect: every request is answered" and "Remote workspaces (the Mirror)"; "Client
  restart" rewritten for the server-side check; server workspaces are one at a time (the old "any
  number may be open" was wrong); the obsolete TCP-mirror item and the startup-window residual are
  marked resolved.
- Evidence: the solution builds (0 errors). Scratchpad harness (`handshake_harness`): a real
  `ServerSimulator` plus each client as a separate OS process. Second process under a live name,
  restart, Closing retry, previous order Active / Done (seeded and through the real close path),
  reserved name, throwing close handler, constructor failure in the same process: all PASS after the
  `IsOrderActive` fix (S3b failed before it). Linux leftover reply not reproducible on Windows.
  Report §6.

## 2026-10-05 — aligned with C++ (`csharp_alignment_report_2026-10-05.md`, HFT_cpp `persist-client-sockets`)

The seven "C# to implement" items of the C++ review, each agreed with the user, C++ the reference:

- `Provider/Server.cs` — `LoadInstruments` replays each line through `OnAllocateInstrument(clientId,
  ref …)` (client, ServerStrategy and poll bits, admin reply, `AllocateInstrument` callback), not the
  server-only overload. `InitDirectories` calls `ServerContext.ThrowIfInvalidServerName` first, so a
  simulation run against a live server's name throws before deleting any file.
- `Provider/Client.cs`, `Socket/Socket.cs` — the constructor checks all 64 slots once
  (`ThrowIfPreviousOrdersActive()`, no instrument filter), clears Done slots' `OrderRisk`, sleeps
  100 ms, then `_socket.Recover()` (new `ClientSocket.Recover` passthrough) skips the queued backlog;
  `OnInstrumentAllocated` only seeds `WorkingRisk`. Closes the startup double-count and the GUI
  re-allocate throw.
- `Tools/Memory.cs` — `mlockall` failure throws (locked run-once `EnsureMLocked`, retried after a
  throw like C++ `call_once`; replaces the `MLockGuard` static initialiser).
- `Tools/Application.cs` — the SIGHUP handler is registered only if SIGHUP was not inherited ignored
  (`nohup`).
- `Socket/SharedArray.cs` — a region over `int.MaxValue` bytes throws `OverflowException`.
- `Tools/Clock.cs`, `Tools/Collections/LockedPriorityQueue.cs` — `Start` clears `s_isRunning` in its
  `finally`; `ConsumeReminders` uses the new `TryDequeueIfAtMost` (check and pop under one lock).
- Not changed: the C++ erratum "Spec.md says 400 in 3 seconds" — Spec.md no longer contains that
  figure.
- Evidence: R1a/b/c (the harness applies the constructor's predicate before building the restarted
  client, since an in-process half-built client cannot be closed), G2c, G5d, G9, G14, scripted
  40/40, findings 14/14, 10 fuzz presets and the GUI fuzz PASS, 0 invariant failures, 0 clock
  exceptions. Not exercised: `mlockall` failure, SIGHUP/`nohup`, the 2 GiB limit and the Clock
  races (Windows box; no harness case). Spec.md "Process guards aligned with C++" and "Client
  restart".

## 2026-10-05 — the server's own refusals go through OnOrderRejected too

- `Provider/Server.cs` — `OnOrderTarget` always writes and publishes a Create's row as
  Active/PendingNew; a refusal calls `OnOrderRejected` instead of `Reject`, so the Done/Rejected
  state for a refused Create is built in one place for both the server's and the exchange's
  refusals. `OnOrderRejected` is unchanged apart from its comment (its same-order check still drops
  a late exchange reject for a reused slot).
- Behaviour: a server-refused Create now sends PendingNew, Done/Rejected (seq 1, was a single
  Done/Rejected at seq 0), then the reject — the same sequence as an exchange-refused Create. The
  server's `OrderState` event fires for the Done, and the server's `RiskLayer.OnOrderState` runs and
  releases 0 (the slot's row was reset by its previous order's Done).
- Not defended, by decision: a Create for a slot whose order is still live (`OrderIndexIsBusy`). The
  client's own `ValidateCreate` refuses it against the same row; if one ever reached the server it
  would overwrite the live order's row and release its reservation (before this change it overwrote
  the row and leaked the reservation). A busy-slot guard was written, tested and removed for
  simplicity: the platform relies on clients behaving.
- Evidence: G2c, G5d PASS; G1b/G2b unchanged (accepted); scripted 40/40; 10 fuzz presets PASS; GUI
  fuzz PASS with ~5,300 server-refused Creates and 0 invariant failures, reject counts identical to
  before. C++: route `Server::OnOrderTarget`'s refusals into `Server::OnOrderRejected` the same way.

## 2026-10-05 — ProcessId.IsAlive: a pid of 0 or below is dead

- `Tools/ProcessId.cs` — `IsAlive` returns false for `pid <= 0` before the platform call. On Linux
  `kill(0, 0)` and `kill(-1, 0)` succeed, so a client slot with `ClientProcessId == 0` read as alive
  and the listen thread's dead-client sweep (`Socket.cs` `PollPids`) never closed it or cancelled its
  orders; Windows already treated it as dead. Raised by the C++ side, which keeps the same guard in
  `IsProcessAlive`. Spec.md "Socket close protocol".

## 2026-10-05 — a refused Create: the server publishes Done first, then the reject

- `Provider/Server.cs` — `OnOrderRejected` (the exchange adapter's entry point for a refused target),
  for `OrderTargetAction.Create`, inside the same-order check and after the `OrderNotFound` →
  `StateIsDone` mapping, publishes a `Done`/`Rejected` `OrderState` through `OnOrderState` before the
  reject. One message now releases the reservation and hides the order; the reject only explains why.
  Before, the C++ router sent reject-then-Done, so for a tick the algo saw room released while
  `ActiveTargets` still showed the dead order.
- `Simulator/ServerSimulator.cs` — `OnExchangeOrderRejected` forwards only the reject (its own
  Done/Rejected synthesis is gone; the server does it now).
- C++: mirror in `Server::OnOrderRejected` and drop the router's post-reject Done
  (`InstrumentRouter.hpp` :338-344, :293-298). Closes the parked CME question and harness G5d.
- Evidence: G5d, G5a, G5c, G8 PASS (G8 now passes outright, reservations zero at the end); scripted
  40/40; 10 fuzz presets PASS. G1b unchanged (accepted session-close race, refused by the server).
  Spec.md "A refused Create: Done first, then the reject".

## 2026-10-04 — risk layer runs on every client; RiskLimit split into config + WorkingRisk; Reduce/Replace

All 2026-10-04 entries are one uncommitted piece of work. They change the wire and the shared-memory
array ids, so the server, every client, the GUI, the LoggingServer and the C++ side must all be
rebuilt together. cpp_alignment.md has the C++ handoff.

- `Execution/Order.cs` — **WIRE CHANGE:** `RiskLimit` 32 → 24 bytes and is config only: `Header` @0,
  `InstrumentId` @4, `Timestamp` @8, `MaxOrderQuantity` @16, `MaxPositionQuantity` @20.
  `WorstLong/ShortWorkingQuantity` are gone from it. `GetLong/ShortQuantityAllowance` now take
  `in WorkingRisk` instead of a position. The `.risklimit` JSON lines lose the two Worst* properties.
  Older lines that carry them still parse, because unknown members are skipped. Any audit reader keyed
  on the record size must use 24.
- `Execution/Order.cs` — **WIRE CHANGE:** new `OrderType.WorkingRisk = 17` and new 16-byte row
  `WorkingRisk`: `Header<OrderType>` @0, `int Position` @4, `int WorstLongWorkingQuantity` @8 (>= 0),
  `int WorstShortWorkingQuantity` @12 (<= 0). It holds what one RiskLayer has applied for an
  instrument: fills and worst-case working reservations. Never persisted. It carries its own
  `Position`, copied from the position row at allocation and moved by `RiskLayer.OnFill`, so position
  and reservations change in one row together with the order event that caused them. With two sources
  they would be out of step between a Fill and its OrderState.
- `Execution/Order.cs` — **WIRE CHANGE (shared memory):** `OrderRisk` stays 64 bytes but now stores
  the acked quantity: `ushort count` @0, `ushort worst in flight` @2, **new** `ushort
  _absAckedOrderQuantity` @4, `Array29<ushort>` @6..63. `MaxActiveTargets` 30 → 29, so `TryAdd` refuses
  the 30th in-flight target (`TooManyActiveTargets`, still discarded). `GetAbsWorstOrderQuantity()`
  takes no argument and returns max(acked, worst in flight). `Ack(q)` removes the entry, then records
  |q| as acked. `Reject(q)` only removes. New `IsFull` (29 in flight). Each RiskLayer copy is now
  self-contained: worst comes from the acks it applied itself, not from the shared OrderState row,
  which a client sees at a different time and which may still hold the slot's previous order.
  `Tools/Array.cs` gains `Array29<T>`. `Array30<T>` has no users left.
- `Execution/Order.cs` — **WIRE CHANGE:** `OrderTargetAction.Amend` renamed `Replace` (same value 1),
  new `Reduce = 3`. A Reduce is less quantity at the same price: it keeps queue priority and never adds
  risk. New `OrderProfile.IsReduceOf(in other)`: same `Ticks`, same `Sign`, strictly smaller |Quantity|.
  Every check that applied to Amend now applies to both Replace and Reduce (`isReduceOrReplace` in
  `ValidateOrder`). The JSON enum name changes from "Amend" to "Replace". The simulator and
  `Server.cs` compare only to Create/Cancel, so values 1 and 3 both take the amend path there.
- `Provider/Context.cs` — **WIRE CHANGE (array ids):** new per-context shared array
  `<directoryPath>/WorkingRisks`, one row per instrument id. It is created last among the base arrays,
  right after `LocalPositionHeaders`, and takes array id 15. The server-only `ServerPositionHeaders`
  moves from id 15 to **16**. Ids 0..14 are unchanged. The TCP mirror writes by array id, so a mixed
  old/new build breaks it. Old → new is silent: the old peer's position rows under id 15 land,
  truncated, in WorkingRisks. New → old throws on a C# receiver: a 16-byte WorkingRisk row is too short
  for the old `PositionHeader` array, and id 16 does not exist there. A C++ receiver without those
  checks corrupts memory (cpp_alignment.md §1.10). `OrderRisks` (id 12) is
  now keyed per context directory too (it was `serverName`): the server's covers every order, a
  client's only its own. New `GetWorkingRisk(instrumentId)`, which returns this context's own row.
  `GetPositionHeader(clientId, instrumentId)` moved from ServerContext to the base Context (read-only
  on a client): the client's `RiskLayer.ValidateOrder` reads it for the AlgoIsPaused check. `ServerContext.AllocateInstrument` writes
  `WorkingRisk { Position = server-wide position }` and no longer zeroes the removed RiskLimit fields.
  `PrintDebug` dumps WorkingRisks.
- `Provider/RiskLayer.cs` — built on the base `Context`. The same code runs on the server
  (`ServerContext`, source Server) and on every client (`ClientContext`, source Client), and the
  server-only early returns in the hooks are gone. The worst-case aggregates are written to each leg's
  `WorkingRisk` row with a seq bump (AcquireLock/ReleaseLock). Before, they went to RiskLimit by plain
  ref. The hooks:
  - `OnOrderState(in state)`: the `beforeAckedOrderQuantity` parameter is gone. On Acked it applies
    the worst delta around `Ack`. On Done it releases `worst − |QuantityFilled|` and zeroes the row.
    An ack that rides inside a Fill or Done no longer leaks: its target stays in flight, over-reserving
    until Done, which then releases exactly what the order holds.
  - `OnFill(in fill, isReserved = true)`: every fill moves `WorkingRisk.Position`. The release happens
    only when `isReserved` is true and the instrument is not legged. The IsLegged check moved here
    from `Server.OnFill`.
  - `OnOrderRejected`: returns early when the reject came from its own side or the rejected action is
    a Cancel (a cancel never reserves, and its profile could match an in-flight entry). It no longer
    reads the OrderState row.
- `Provider/RiskLayer.cs` — the position check is now pure, check-then-commit. The order is: per-leg
  `MaxOrderQuantity` on the working quantity, then `IsWithinRiskLimit`, then reset on Create, then
  `TryAdd`, then apply. Before, it was TryAdd, a tentative per-leg check, and `Reject` to back out.
  New `GetAbsAllowedOrderQuantity(target, isWithinLimit)`: per leg, the order's worst plus `room / |w|`,
  minimum over legs. Past the limit it allows the order to keep its worst. Two consequences:
  - A zero-delta target on an over-limit side now passes. Before, an over-limit long side refused it.
  - `PositionExceedsRiskLimit` (pauses) is now reported before `TooManyActiveTargets` (discarded).
  The client's `ValidateOrder` now runs the risk block for its own **algo** orders. Manual orders still
  return after the header checks, and the rate limit stays server-only. On the server, a Cancel or a
  **verified** Reduce (`IsReduceOf` the current OrderState profile) is counted with `SendOrder` and
  never refused. A Reduce behind an unacked Replace fails that test and is throttled like any amend.
  The unused `Exposure` struct was deleted.
- `Provider/Client.cs` — `RiskLayer = new RiskLayer(Context, OrderRejectedSource.Client)`, built over
  the client's own context (it was the server's). The hooks that feed this copy:
  - `OnOrderState` calls it once per real risk event: a Done, or an Acked with a seq above
    `_ackedSeqs[slot]`, for active algo orders only. It runs before the Done/Free handling.
    `_ackedSeqs[64]` is reset in `Create`. This gate stops an echoed Done or ack from releasing twice.
  - `OnFill` calls `RiskLayer.OnFill(fill, fill.ClientId == own)`. A manual (GUI) order booked to the
    strategy moves the position but releases nothing.
  - `OnOrderRejected` releases for the slot's current algo order **before** the IsDiscarded check, so
    discarded rejects still release.
  - `OnInstrumentAllocated` writes `WorkingRisk { Position = this strategy's own position row }` on
    every process start.
  By timing, the client is never looser than the server for this strategy's own orders: it counts its
  own sends before the server reads them, and it learns of reductions (acks, Dones, server or exchange
  rejects) after the server. It does not see other strategies, manual orders booked to the strategy,
  the ServerStrategy or the server rate limit, so "never looser" holds exactly when this strategy's own
  orders are all that is on the instrument (Spec.md "The client copy is never looser than the server —
  and where it can be").
- `Provider/Position.cs` — `Target(Ticks, WorkingQuantity, TimeInForce = Day)`.
  `ActiveTarget(..., QuantityAhead, QuantityBehind, QuantityFilled, ...)`: the positional order
  changed. `ActiveTargetsEnumerator` changes:
  - IOCs are never active targets. They never rest, and they stay reserved until Done.
  - An order whose cancel has been sent is hidden even before the server has read its Create. Until
    the state row belongs to this order, the cancel test uses filled = 0, because the row still holds
    the slot's previous order.
  - `IsPendingBuyCancel` / `IsPendingSellCancel` are removed. A cancel-pending order stays reserved in
    the client's WorkingRisk until its Done.
  - Only an explicit `Reduce` one seq ahead of the state keeps the confirmed queue position. Before, it
    was inferred from |target| <= |state|, which ignored price.
  - An unconfirmed order reports the client book's quantity at its price as `QuantityAhead` (and 0
    behind) instead of `int.MaxValue`.
  - Ahead/behind are read with one 64-bit load, matching `Server.OnQuantityAhead`'s single store
    (2026-09-26).
- Evidence (C# harness in the scratchpad, not in the repo): layout test PASS for RiskLimit 24,
  WorkingRisk 16 (offsets 4/8/12) and OrderRisk 64. For OrderRisk the check is: after TryAdd 7,
  TryAdd −9, Ack 7, the u16s are count 1, worst 9, acked 7, entry 9, and worst = 9. The sweep and
  scripted results are under the robustness entry below.

## 2026-10-04 — Algo: strict Target and best-effort TryTarget

- `Strategy/Algo.cs` — the single public `Target` is split into two entry points over one private
  `Target(ref targets, bool isBestEffort)`. Entry sets `_isBestEffort` and `_isTargetAchieved = true`.
  - `Target(ref targets)` (void), **strict**: sends exactly what was asked. `Send` skips the
    session/slot/risk checks. Anything the client, server or exchange refuses for a non-discarded
    reason comes back as a reject and pauses the algo, so a strategy bug fails loudly. The self-cross guard still applies.
  - `TryTarget(ref targets)` → bool, **best effort**: never sends anything it can see would be
    refused. While `TradingStatus` is not Open it sends nothing at all, cancels included. A Create needs
    `Client.HasFreeOrderSlot` (new). Every non-cancel goes through `RiskLayer.TryClipToRiskLimit`. It
    returns false when any target was not sent exactly as asked (dropped or clipped), or when the algo
    is paused. Policy drops under `IsOneOrderPerPrice` do not count as misses. The server rate limit
    (`TooManyOrdersPerSecond`, discarded) is invisible to it, which is accepted.
- `Provider/RiskLayer.cs` — new `TryClipToRiskLimit(ref target)`, used only by TryTarget. It lowers a
  create or amend to the largest quantity within every limit:
  - position room with `isWithinLimit: true`;
  - 65535;
  - per leg `MaxOrderQuantity / |w|` plus filled.
  It returns false when that size is <= filled, or for an amend whose OrderRisk `IsFull`. It is
  idempotent, so the Algo clips in Phase 2 and again in Send.
- `Strategy/Algo.cs` — `Send` and `CancelAllOrders` became private. `NewAmend` labels a non-cancel
  amend `Reduce` when `IsReduceOf` the active's profile, otherwise `Replace`. `NewAmend` and `NewOrder`
  both copy `TimeInForce` onto the OrderTarget.
- Phase order within one call: Phase 1 reduces, Phase 2 passive reprices, Phase 5 cancels, Phase 7
  creates, Phase 6 delayed orders, then the **new Phase 8**, which sends every IOC target as a Create.
  IOCs are not aggregated, not zippered and not clamped. They go last, so this tick's cancels and
  amends reach the exchange first.
- No caller uses `TryTarget` yet. Every strategy in the repo still calls strict `Target`
  (`Proxy/Strategy.cs` and the `Testing/` scenarios).

## 2026-10-04 — Algo fixes from the harness report (B4, B5, B7, B9, B10, B11, B12, B15)

- **B4** `CancelAllOrders` (the paused branch) now builds each cancel as
  `NewAmend(active, active ticks, 0)`. That is the Phase 5 shape: quantity = working + filled at the
  active's price (acked, or the in-flight amend's). It sends through `Send`, in the mode of the calling Target. Before, the cancel quantity
  was the filled quantity, so with nothing filled it had no side. A cancel racing the last fill came
  back `OrderNotFound|QuantityNotValid|SideNotValid` and re-paused the algo.
- **B5** TryTarget clips to the largest size **within** the limit. Past the limit (room < 0), the clip
  cuts by the overshoot rounded up to whole orders per leg (ceil(overshoot / |w|)), instead of letting the
  order keep its worst. The server accepts a size within the limit whenever the client's room is no
  larger than the server's. By timing that holds for this strategy's own orders, but not when others
  use room on the instrument, and the server rate limit or a limit lowered in flight can still refuse
  it (Spec.md "The position check, and the within-limit clip"). `ValidateOrder` (both sides)
  is unchanged: past the limit an order may keep its worst, so a cut always passes and strict Target can
  still keep. Accepted cost: when several orders are cut in one call, each is cut by the whole
  overshoot.
- **B7** Phase 2 reprices the **largest** active at one price first (new
  `GetLargestActiveKeyIndexAtPrice`; ties go to the earliest in sort order). Across prices it keeps
  price order. A reprice forfeits the old queue anyway, and the largest active carries the most within
  its own reservation. Example (F9/F10): limit 12, a 1-lot ahead of a 10-lot, target 11 at a new
  price. The Algo now Replaces the 10 to 11 and cancels the 1. Before, it moved the 1-lot, which the
  clip let grow only to 2 because the 10-lot still held its reservation. With `IsOneOrderPerPrice`
  false, the remaining 9 went to the 10-lot, repriced to 9 as a second order at the new price; with it
  true, the 10 was cancelled and the level fell from 11 to 2. Related changes:
  - The delayed buffer grew to targets + actives.
  - A target can now consume several actives, with remainder tracking when `IsOneOrderPerPrice` is
    false.
  - In best effort, an active that nothing fits is left for the Phase 5 cancel. The target then tries
    the next same-side active before it becomes a Phase 7 Create.
- **B9** see `ActiveTargetsEnumerator` in the first entry: an order whose cancel has been sent is hidden
  before its Create is read. The Phase 5/7 per-side cancel lock (`_isPendingBuyCancel` /
  `_isPendingSellCancel`) is deleted. The client's RiskLayer copy now enforces capacity exactly,
  counting a cancel-pending order until its Done. This also closes the old known limit: an amend-up
  while another order's cancel was pending used to be double-counted at the server.
  Behaviour change for strict Target, which every current caller uses: a same-side Create sent while a
  cancel is pending used to be withheld by the Phase 7 lock, so the strategy waited a tick. It is now
  sent. The client's own `ValidateOrder` (new for algo orders, see the first entry) counts the
  cancel-pending order's reservation until its Done, so it refuses the Create with
  `PositionExceedsRiskLimit` when that leaves no room. The same applies to an amend-up, and to any
  other refusal by the client copy, which counts sends earlier and releases later than the server.
  That reject has source Client and is not discarded: `Client.Reject` writes it to the server on the
  CoreGroup channel, and `Server.ReadExecution` pauses the algo. TryTarget clips or drops the order
  instead.
- **B10** With 29 targets in flight on an order (an unacked Create counts), `TryClipToRiskLimit`
  returns false for an amend. For a Phase 2 reprice, TryTarget leaves the order for the Phase 5 cancel,
  and the target tries the next unmatched same-side active. With none left it becomes a Phase 7
  Create, which `Send` clips or drops. For a Phase 1 reduce, the order is cancelled in Phase 1 instead,
  the target is not placed in that call, and TryTarget returns false. Strict Target is unchanged: the
  30th amend is refused and discarded silently. The user's decision: it must never pause on this.
- **B11** In best effort, a Phase 1 reduce that nothing workable fits becomes a cancel, so a level never
  stays above its target. A reduce that is cut further, or turned into a cancel, marks the call missed.
- **B12** `Target` reads and clears `_hasSnapshot` at entry, before the paused return and before any
  validation throw, so a stale snapshot is never zippered by a later call.
- **B15** Validation is now one pass over the targets. It drops zero quantities, moves IOC targets to a
  separate list and compacts Day targets in place. Any other `TimeInForce` throws
  `NotImplementedException` before anything is sent. The self-cross bounds cover Day and IOC targets
  together. The protected `ThrowIfSelfCrossingTargets(ref targets)` is deleted. It classified a
  zero-quantity target as a sell, which could raise a false self-cross. The caller's StackList is
  mutated: zeros and IOCs are removed.

## 2026-10-04 — server/client robustness: restart refusal, manual rejects, spread shape, seq numbering, duplicate fills, read-loop guard

- **B2** `Provider/Client.cs` — `OnInstrumentAllocated` → `ThrowIfPreviousOrdersActive` scans this
  client's 64 slots. It throws `InvalidOperationException` while any slot still holds an **Active**
  order on the instrument from a previous process. That happens when a restart beats the server's
  cancel-on-close round trip, during an iLink outage, or in a no-cancel phase. For slots whose last
  order on the instrument is Done, it zeroes the client's OrderRisk row, so the new process inherits
  nothing. Then it rewrites WorkingRisk with zero reservations, which is exact because nothing is
  Active.
  Accepted residuals:
  - A fill landing between socket connect and the check could be counted twice.
  - The check reads only the OrderState row, so a previous process's Create the server has not read
    yet is not seen.
  - It also runs for the ManualClient: a GUI restarted before the server cancels its manual orders
    throws.
  - Because ManualClient never opens an instrument data socket (`OpenInstrumentDataSocket` is a
    no-op), `GetInstrument` re-runs `OnInstrumentAllocated` on every allocate request. A GUI that
    re-allocates an instrument while one of its own manual orders is live there throws
    `InvalidOperationException`, which is reported to the AlertManager. PositionsWidget and
    RiskLimitsWidget guard with `Context.InstrumentIds`; the InstrumentHeadersWidget allocate menu does
    not. C#-only.
- **B6** `Provider/Server.cs` — a manual order's reject never pauses the algo it books to. Both pause
  sites now gate the pause on `OrderId.IsAlgoOrder()` (ClientId == StrategyId):
  - `Server.Reject` (a server or exchange refusal) always forwards the reject, returns if it is
    discarded, pauses only an algo order, then raises `OrderRejected`, for manual orders too.
  - The `ReadExecution` OrderRejected case (a reject a client wrote to the server) only pauses an algo
    order. It forwards and raises nothing: the client already raised it in `Client.Reject`, which
    writes only non-discarded rejects.
  The other half of B6 is accepted: manual orders can use room the algo's client copy cannot
  see, so the algo may be refused and paused. That is the user's responsibility.
- **B8** `Provider/Client.cs` — `GetInstrument` throws `NotImplementedException` for any spread that is
  not a two-leg +1/−1 calendar (`LegCount == 2 && |w0| == 1 && w0 == −w1`). It throws before onboarding
  legs or sending the allocate request, because `Spread` builds its risk legs as +1/−1 and would
  mis-risk a butterfly. The check was first put in `Context.CreateInstrument`, but that runs on the
  server's admin thread, and the unhandled exception killed the whole server process. The server does
  not check, so a C++ client must mirror the check. Only the comment in `Context.CreateInstrument`
  changed.
- **B13** `Provider/Client.cs` — `ManualClient.Amend` owns seq numbering:
  - A cancel of an algo order is numbered existing target seq + 1,000,000, as `Server.CancelAllOrders`
    does, so it never collides with a racing algo amend.
  - A manual order's amend is existing seq + 1.
  - The caller's seq wins only if it is larger.
  The four widget-side offsets are removed: cancels at +1,000,000 (Ladder), +10,000 + age in seconds
  (Orders) and +1000 (SendOrder), and SendOrder's amend +1. `ManualClient.Amend` throws `InvalidOperationException` for any non-cancel
  on an algo order, so an algo's orders are cancel-only from the GUI.
- **B13** `Simulator/ServerSimulator.cs` — a refused target changes nothing. The reasons
  (SeqOutOfOrder, NotInSession, StrategyIdNotValid, InstrumentIdNotValid) are evaluated before the
  cancel path, and the order's Seq is overwritten only after those checks pass. Before, a stale target
  rewound the seq, and a refused cancel deleted the order **and** was rejected. TargetIsActive and
  SideNotValid still run after the seq assignment, so such a refused amend still advances the
  simulator's stored Seq (the order itself is unchanged).
- **Duplicate fill drop** `Provider/Server.cs` — `OnFill` drops a fill event whole when
  |QuantityFilled| does not exceed the order row's, treating it as an iLink resend (PossRetransFlag).
  The drop happens before stamping, locks, position, risk, forwarding and audit, and is not counted or
  logged. Before, a resent fill moved both position rows and released risk a second time.
  - The rule rests on two assumptions, which still need CME's confirmation: the session delivers an
    order's fills in order, and the adapter always sets the cumulative quantity (CumQty).
  - If either assumption fails, the fallback is a recent-set keyed by FillId (ExecID).
  - Also in `OnFill`, `_riskLayer.OnFill` is now called for every fill, legged instruments included, so
    the spread row's `WorkingRisk.Position` moves. Only the release is skipped for legged instruments.
- `Provider/Server.cs` — `WriteOrderState` no longer captures the pre-write acked quantity. It calls
  `_riskLayer.OnOrderState(in row)`. The `OnControlRiskLimit` comment now says the working quantities
  live on WorkingRisk.
- **Read-loop guard** — `Server.ReadAdmin` and `ReadExecution` document their contract: in realtime
  the caller wraps each call in try/catch → `AlertManager.OnException`, as Scenario's `ReadSocket`
  loop does. In simulation, the Clock's exceptions go to the AlertManager. `ServerSimulator.Init`'s
  pre-clock admin loop now wraps `ReadAdmin` and reports through the new `Clock.OnException`
  (`Tools/Clock.cs`), so a failed allocation is alerted instead of the process exiting. Nothing in the
  harness makes allocation throw any more, so the guard itself was not exercised.
- `Simulator/ServerSimulator.cs` — IOCs:
  - The Create's simulator state copies `TimeInForce`. Before, every order defaulted to Day, so an IOC
    rested.
  - A marketable order or an IOC publishes queue position 0/0 through `OnQueuePosition`, replacing
    the direct write of 0 to the copy. That direct write left the server at its PendingNew seed.
  - An IOC is acked, takes what it can if marketable, and the remainder is `Eliminated` (Done) at once.
- Open with CME, pending the user's call:
  - Can the session deliver a rejected new order without a terminal state? A proposal is on hold to
    move `ServerSimulator.OnExchangeOrderRejected`'s Done/Rejected synthesis into
    `Server.OnOrderRejected`.
  - The duplicate-fill assumptions above.
  - That an amend is never acked only inside a fill.
- Declined or accepted, not fixed:
  - Session-close race: orders in flight get `NotInSession` and pause even under TryTarget (G1b/G8).
  - B16: a limit lowered between the client's check and the server's read pauses the algo.
  - Near-vs-far room priority: Phase 7 creates go before delayed aggressive reprices.
  - The multi-order over-cut from B5.
- Evidence (C# harness in the scratchpad):
  - Final 137-job sweep: **137/137 PASS**, 0 invariant failures. Known findings appear only in the 8
    manual-order jobs, which is accepted behaviour.
  - Scripted 40/40 PASS.
  - Findings F1, F3–F12 PASS. There is no F2: the harness defines no case with that number, so
    nothing failed or was dropped under it.
  - Gap cases PASS: G1a, G2a, G2c (refused manual order never pauses), G5a–c, G5e (duplicate fill
    counted once), G6a, G7a/b, G9 (butterfly refused client-side, server keeps trading), G14, G15a/b,
    R1a/b/c.
  - Accepted: G1b/G8 and G2b/G6b. Parked for CME: G5d.
  - Fuzz presets with 1.4k–3.4k fills each, and two calendar-spread runs, PASS.

## 2026-10-04 — GUI: an algo's orders are cancel-only; widgets read WorkingRisk

- `Widget/LadderWidget.axaml.cs`, `Widget/OrdersWidget.axaml.cs` — "Amend Order" is offered only for
  non-algo orders. "Cancel Order" (and Cancel All) still covers every order. A GUI amend of an algo
  order would be undone on the algo's next tick, and the algo's RiskLayer copy cannot see it.
- `Widget/SendOrderWidget.axaml(.cs)` — new `AmendOrderWrapper.IsAmendable`. The Amend button binds to
  it (`FallbackValue=False`), and `OnSendAmendClick` returns early when it is false. A GUI amend is
  labelled `Reduce` when the new profile `IsReduceOf` the order's state profile, otherwise `Replace`.
  The widget seq offsets are removed (see B13).
- `Widget/RiskLimitsWidget.axaml.cs` — allowances and the worst working quantities come from the
  server's `WorkingRisk` row (`ContextManager.ServerContext.GetWorkingRisk`), since RiskLimit is config
  only. `RiskLimitEquals` compares config only, and the new `WorkingRiskEquals` compares the live
  numbers. A C# GUI on a C++ server that publishes no WorkingRisk rows does not list the instrument at
  all: `Read()` of an Empty row throws and the widget skips it. Zeros appear only if the rows are
  written but never maintained.

## 2026-09-26 — simulator: MaskMade switches Ghost on and off

- `Simulator/ServerSimulator.cs` — `ExchangeSimulator.MaskMade` (default true), beside `MaskCrossed`
  and `MaskTaken`.
- `Simulator/OrderManager.cs` — `QueueManager.OnTrade`: with `MaskMade` on, unchanged (the whole trade
  quantity goes into `_traded`, every fill-removal is skipped, the market queue our fill displaced stays
  as Ghost). With it off, only the market quantity the simulator removed at that level goes into
  `_traded`, so the feed's remaining fill-removals take out, by PriorityId, exactly the orders that
  really filled; no Ghost is created and the queue tracks the real book. Optimistic by design: our
  fills cost no historical maker its fill. Exact for MBO data only (MBP folds `_traded` into the level
  delta). Set per scenario, e.g. `server.ExchangeSimulator.MaskMade = false;`.
  `Simulator/spec.txt` "MaskMade (Ghost on or off)". Built, not yet run.

## 2026-09-26 — OrderState carries QuantityBehind (queue behind the order, simulator only)

- `Execution/Order.cs` — **wire change:** `OrderState` gains `int QuantityBehind` @60 after
  `QuantityAhead`, 60 → 64 bytes, now full. `AheadOfOrder` gains `QuantityBehind` @16 (20 bytes; its
  stale "56 bytes" comment corrected). Every process that maps `OrderStates` or reads the audit must be
  rebuilt together, the LoggingServer included (a stale logger misreads `OrderState` the way it misread
  `OrderTarget` on 2026-09-24). cpp_alignment.md §5.
- `Simulator/OrderManager.cs` — `QueueManager.PublishQuantityAhead` totals the level first and reports
  each user order's ahead and behind (behind = total − ahead − own quantity).
- `Simulator/ServerSimulator.cs` — `InstrumentSimulator.OnQueuePosition` stores both on the simulator's
  own copy of the order state, then sends `AheadOfOrder`. The release switch passes behind on. (Not a
  bug fix: `Server.WriteOrderState` copies selected fields only and never `QuantityAhead` or
  `QuantityBehind`, so fills and acks never touched the client's queue position. A day's run with and
  without `OnQueuePosition` gave identical output for all 6,807 fills.)
- `Provider/Server.cs` — `OnQuantityAhead(clientOrderId, quantityAhead, quantityBehind)` writes both.
- `Widget/OrdersWidget.axaml(.cs)` — StateQuantityBehind column beside StateQuantityAhead.
- `ServerSimulator` (user) — `OpenConsoleForLogger` defaults to false; the per-exchange session is
  `Session.CME` for every exchange instead of `details.Sessions[0]`.
- Review fixes (same day): `PublishQuantityAhead` drops the `PriorityId >= p` filter and reports every
  user order at the level, because any change moves either ahead or behind for each of them; market
  Adds (both the MBO and the MBP path) and a user order joining now publish too, so behind tracks the
  level's growth. `InstrumentSimulator.OnQueuePosition` (restored; it had dropped out of the working
  tree) is the single path and the store for skipping: it drops a pair equal to what the simulator's
  copy already holds. That is safe only while the copy matches the server's value, because the server
  changes these two fields in exactly two places, its PendingNew seed in `Server.OnOrderTarget` (ahead
  = book quantity at our price) and `AheadOfOrder`; fills and acks do not carry them. The one gap is a
  new order: the simulator's state starts at ahead 0 while the server's starts at the book quantity, so
  a first position of 0 ahead is dropped as unchanged and the server keeps the book quantity until the
  level next changes. Closed: the simulator's new order state for a Create now starts at
  `QuantityAhead = -1`, which no real position equals, so the first position always goes out.
  `Enqueue` also sets `QuantityBehind = 0` on the ack and on a resting remainder, which is harmless but
  redundant: `EnqueueUserOrder` has already published behind 0 for a joining order, and the server
  ignores the ack's value. `Server.OnQuantityAhead` writes both as one 64-bit store (the fields are
  adjacent at 56/60 and must stay so), so a reader never sees one without the other. Every add or cancel
  at a level holding our orders now sends up to one message per order there; skipping saves little
  because each add changes behind for all of them. Not yet run: Markout Claude to rerun the day and
  compare behind with the earlier run.

## 2026-09-26 — TickHistoryWriter: day headers carry the next PriorityId to issue

- `Data/TickHistory.cs` — `TickHistoryWriter._nextPriorityId` tracks one past the highest `Add` id
  written (trades and removals never lower it). `WriteTomorrowHeader` writes it as the new day header's
  `PriorityId` (the day's delta base) instead of the last order's id, so the footer is a correct seed for
  a resumed converter; `SetHeaders` restores it from the footer. Reader and file format unchanged.
  Round-trip test (5 days, a resume at every day boundary, cancels of old orders, days ending on a
  trade): 10,005 orders decode exactly, footer = next id. Existing MBO files still carry the old
  meaning and need rebuilding. Spec.md "TickHistoryWriter crash safety"; `priorityid_report_2026-09-26.md`.
- `Widget/PositionsWidget.axaml(.cs)` — ProfitPerSide column (Profit / QuantityTraded).

## 2026-09-25 — simulator: queue position no longer collapses to zero after the first day

- Root cause of the ladder showing 0 ahead on thick books: `OrderManager.PriorityId` was a running
  maximum that never reset, but MBO PriorityIds restart at every snapshot — the parser renumbers the
  book at each daily R snapshot, and the 6E Sep26 tick-history file stitches conversion runs with
  different bases (1.26e14 on 08-21, 2.64e14 on Sunday 08-23, 1.72e14 on 08-24, 1.18e14 on 08-25; two
  snapshots per midnight). After Sunday every user order was stamped above every real id, so
  `ReduceMarketBy`'s "first blob whose id >= p" took every cancel at the level off the blob in front
  of the user, including cancels of orders queued behind it.
- `Simulator/OrderManager.cs` — `OrderManager.OnMarketByOrderSnapshot(orders, snapshotPriorityId)`
  restarts the baseline from the snapshot's highest id and re-stamps every live queue;
  `QueueManager.RestampPriorityIds` gives each market blob the id of the snapshot order where its
  cumulative quantity lands and each user order the id of the blobs in front of it.
- `Simulator/ServerSimulator.cs` — the MBO snapshot branch computes the highest id across both sides
  and calls it for `Buys` and `Sells`.
- Verified with a replay of the real 6E order-by-order book (scratchpad `QueueAheadTruth`: true
  arrival-order queue vs the simulator's rules for virtual 1-lots at the touch, 3 and 10 ticks deep):
  unfilled-at-zero-ahead at 3 ticks after 5 min was 28-30% with the old baseline vs 0-1% in reality;
  with the fix the simulator matches reality in every row, in-session and across the midnight
  snapshot. The same replay showed the id-based delete routing and the trade/skip handling are exact
  once the baseline is right. `Simulator/spec.txt` "PriorityId Baseline (MBO)".
- Data note: the tick-history PriorityIds are not continuous across days (see above). The simulator
  no longer depends on it, but anything else that assumes a global id order would.

## 2026-09-25 — simulator: sell-aggressor trades no longer drain the bid queue twice

- `Simulator/ServerSimulator.cs` — `InstrumentSimulator.OnMarketByOrder` runs an MBO update in two
  passes: every `Trade` in the bid and ask arrays first (`OnMarketByOrderTrades`), then the
  Add/Reduce/Cancel deltas of both arrays (`OnMarketByOrder`, which no longer handles trades). The
  Databento parser puts a trade in its aggressor's array and the removals of the orders it filled in
  the resting side's, and the old bids-then-asks walk ran a sell-aggressor trade after its bid-side
  removals. The bid queue then lost the traded quantity twice (once as the exact removals, once as
  `QueueManager.OnTrade` filling from the front again), user bids within that distance of the front
  were filled on volume that went to the orders ahead of them, and `_traded` swallowed the next
  genuine cancels at the level. Buy-aggressor trades were already right. Effect on earlier backtests:
  bid-side queue positions too short and bid fills too generous at every traded bid level.
  `Simulator/spec.txt` "Trade Timing Assumption" extended to the MBO path.
- `Testing/Test.cs` — test algo: when flat, one bid of 1 lot 10 ticks under the best bid, repriced
  only once it is 5 or more ticks from there.

## 2026-09-24 — simulation clock speed control in the Workspace top bar

- `Workspace/Workspace.axaml(.cs)` — a speed drop-down left of the clock: `1x (real time)`, `Max`,
  or a custom number (`10` or `10x`, Enter or Set; anything not a positive finite number turns the
  box red and changes nothing). The button shows the speed the clock thread has applied. Visible only
  in simulation when a running strategy opened the workspace (`WorkspaceRunner.IsHostedByStrategy`):
  a standalone Workspace process only follows the server's clock, so its own speed would do nothing.
- `Tools/Clock.cs` — `SimulationSpeed`'s setter raises `s_isSimulationSpeedChanging`, which breaks a
  pacing wait in progress; the reminder clears it and re-anchors as before. Without it, switching
  from 1x to Max across a data gap (CME's daily break) waited out the gap in real time first.

## 2026-09-24 — session state comes from the exchange's TradingStatus, not a timetable

- `Data/Instrument.cs` — `SessionManager`, `IsInSession` and the empty `OnSessionChanged` removed.
  `TryGetQuote` returns nothing unless `Header.TradingStatus == Open`.
- `Provider/RiskLayer.cs` — `ValidateInstrument` rejects a create with `NotInSession` unless the
  header's `TradingStatus` is `Open`. `Provider/Position.cs` — the position quote uses the same test.
- `Provider/Context.cs` — `CreateInstrument` no longer attaches `SessionManager(Session.CME)`.
  `AllocateProductGroupId` ends the message-efficiency day on `TradingStatusUpdateEvent` with
  `Closed` instead of the timetable's `Closed`, converting to local time with `Session.CME`; `Reset`
  itself is unchanged.
- `Simulator/ServerSimulator.cs` — `SessionManagerByExchange`: one `SessionManager` per exchange,
  created from the first allocated instrument's `Sessions[0]` (throws if it has none).
  `OnServerAllocateInstrument` subscribes each newly built `InstrumentSimulator` to its exchange's
  manager and sends the current state at once if the clock is already running.
  `InstrumentSimulator.OnTradingStatus` replaces its own `SessionManager`: it sets `TradingStatus`,
  on `Closed` cancels all orders and clears queues and masks as before, then sends a
  `TradingStatusUpdate` through the exchange-to-NIC latency queue; `OnTickTock` releases it to
  `Server.OnTradingStatusUpdate`. The three `IsInSession` gates read `TradingStatus != Open`.
  `ExchangeSimulator.Allocate` returns whether it built the simulator, because the server raises
  `AllocateInstrument` once per client and a second subscription would double every status.
- Behaviour: Unknown counts as closed, so nothing trades and no quote exists until the first status
  arrives; live, the CME server must publish status at startup. Auction and Halted are not open.
  Spec.md "Session state is the exchange's TradingStatus"; cpp_alignment.md §5.

## 2026-09-23 — PendingNew carries the book's quantity at its price as `QuantityAhead`

- `Provider/Server.cs` — the `Create` branch of the order-target path wrote the PendingNew
  `OrderState` with `QuantityAhead = 0`, so every fresh order showed front-of-queue in the ladder
  until its ack arrived; with the Testing algo re-quoting constantly the ladder was a wall of
  zeros. The server now seeds it from its own book: the bid or ask quantity at the order's price on
  the order's side, read from the shared `MarketByPrice64` row before the order row is locked. It
  is provisional: the exchange's ack (the simulator's `Enqeue` position) replaces it and
  `AheadOfOrder` publishes keep it current after that. No wire-shape change; the C++ server must
  seed the same way (cpp_alignment.md §5; addendum in cpp_alignment_report_2026-09-22.md).

## 2026-09-23 — simulated queue: publish only the orders whose position moved

- `Simulator/OrderManager.cs` — `QueueManager.PublishQuantityAhead(ulong priorityId)` publishes
  `AheadOfOrder` only for user orders with `PriorityId >= priorityId`: a user order is stamped with
  the highest id seen when it was enqueued, so at-or-above means it joined the queue after the order
  that just changed and its position is what moved (at-or-above, not above: the seed blob and a user
  order queued right after it share an id, as do two user orders with no MBO event between them).
  The id defaults to 0, so a bare `PublishQuantityAhead()` still publishes the whole level. Callers:
  `ReduceMarketBy(priorityId, quantity)` passes the deleted order's id, so a cancel behind you no
  longer republishes your unchanged value on every event; `ReduceUserOrderTo` and `DeleteUserOrder`
  now publish at all, with the changed order's id, where before a user order behind another of ours
  kept a stale number until the next market event at that level. `OnTrade` and the MBP-path
  `ReduceMarketBy(int)` still publish the whole level; in `OnTrade` that is exact, since fills come
  off the front and everything left has moved.

## 2026-09-23 — CoreGroups named by the server; rate limits load from `.ratelimit` files

- `Provider/Allocate.cs` — `CoreGroup` row (36 B): `String16 CoreGroupName`, `CoreGroupId`, and the
  four core ids the group's threads pin to (`ServerCoreId`, `MarketDataCoreId`, `StrategyCoreId`,
  `ReservedCoreId`, -1 when unset).
- `Provider/Context.cs` — `CoreGroups` shared array (server-written, after `RateLimits`),
  `GetCoreGroup(id)`, `GetCoreGroupId(name)` (throws if absent: a client asking for a group the
  server does not have is a setup error), `EnumerateCoreGroups()`. A `ServerContext` opened for
  write loads every `<server>/CoreGroups/*.coregroup` (static whole-file JSON `CoreGroup`; never
  amended at runtime, so not the appended-line form) into the
  row at its `CoreGroupId`, throwing if that id is not in `ServerHeader.CoreGroupIds` (channels and
  threads were built from it), then loads that group's rate limit from
  `<server>/RateLimits/<CoreGroupName>.ratelimit` (static whole-file JSON as well), else
  `RateLimit.GetMaxLimits` in simulation / `GetMinLimits` in realtime, the defaults `.risklimit` uses.
  `GetCoreGroupFilePath`, `GetRateLimitFilePath`, `CoreGroupsDirectoryPath`, `RateLimitsDirectoryPath`.
- `Execution/RateLimit.cs` — `GetMaxLimits` (1 s, int.MaxValue) and `GetMinLimits` (1 s, 0) replace
  the hard-coded `CMEOrderEntry`: New Release, Certification and Production publish different limits,
  and the server directory already is the environment. A production server with no file now refuses
  every create and amend until the operator writes the number.
- `Provider/Server.cs` — the constructor no longer writes a default rate limit per CoreGroup.
- `Simulator/ServerSimulator.cs` — seeds `CoreGroups/Simulation.coregroup` (id 1, no cores; a
  simulation never pins) before building the server if nobody has written it, so the context's file
  load names the trading group and its rate limit comes from `Simulation.ratelimit`.
- `Data/Instrument.cs` — `CoreGroupId` enum deleted. `Strategy/Scenario.cs` — `CoreGroupName` is a
  string; the strategy thread pins to the chosen group's `StrategyCoreId` from the server's row after
  `BuildRealtime` (the context exists only then); the `coreGroupId * 4 + n` core helpers are gone.
  `Testing/Scenario.cs` — keeps a CME-only `CMECoreGroupId` enum for its prompt and branches.
- `Widget/RateLimitWidget.axaml.cs` — the CoreGroup column reads the name from the `CoreGroups` row.
- `Tools/Json.cs` — `MutableResolver.GetTypeInfo` walks the contexts by index instead of `foreach`.
  The simulator's `.coregroup` seed was the first JSON call of the run; walking the chain for
  `CoreGroup` triggered a not-yet-initialised module's `[ModuleInitializer]`, which registered its
  own context on the same thread mid-walk (the lock is re-entrant) and the `foreach` threw
  "Collection was modified" (8 contexts registered, a 9th arriving). The index walk survives that
  and visits the newcomer in the same call.
- Spec.md "Order rate limit" rewritten around the file, new "CoreGroups are named by the server, not
  by an enum"; cpp_alignment.md §5 (new region, C++ server must allocate its groups by name).

## 2026-09-23 — cancels are counted by the rate limit but never refused

- `Execution/RateLimit.cs` — `RollingRateLimit.SendOrder`: rolls the ring and counts the send like
  `TrySendOrder`, but skips the Limit check; the byte still stops at 255 rather than wrapping.
- `Provider/RiskLayer.cs` — `ValidateOrder` calls `SendOrder` for a `Cancel` and `TrySendOrder`
  for everything else. Found on the first test on a new CME release: the limit had been set to 10
  and a pause could not cancel the algo's orders, so they sat in the book. Spec.md "Order rate
  limit" paragraph updated: the combined window now costs create/amend throughput while cancels
  fly, not cancel throughput.

## 2026-09-22 — order-state reconcile before release (risk aggregate leak)

- Root cause of the leaked `WorstLong/ShortWorkingQuantity` (10 long / 20 short reserved with
  nothing working after one simulated day of `Make`): the simulator acknowledged a marketable amend
  or create only for the remainder, so an order that filled on arrival delivered a `Fill` carrying
  a quantity the server had never seen acked. `RiskLayer.OnOrderState` releases the old-to-new
  change only on `Acked`, so the difference leaked for good. Ledger replay of the 2026-09-22 sim
  audit: 1,316 such orders, 12 leaking. Fixed in the simulator (below); `OnOrderState` keeps its
  two-branch form with a comment stating the acceptance-before-trade contract it depends on. A
  reconcile-on-any-quantity-change variant went in as 1eef81a and is reverted here: correct, but
  it hid the sequence violation and made the code say something other than the rule.
  Spec.md "Acceptance before trade: OrderRisk depends on it"; cpp_alignment.md §5.
- `Simulator/ServerSimulator.cs` — `Enqueue` now acks before it trades, as CME does: the `Acked`
  state goes out first (queue position 0 if marketable, else the book position), then `Take` sends
  the fills, and a remainder rests at the limit with no second ack. Before, a marketable new order
  or replace produced fills with no ack at all, and a partial fill produced fills then the ack; the
  2026-09-22 MYM audit had 1,316 such orders. `IsMarketable` probes the opposite best rather than
  enqueueing first, because a crossing order in our own book flips `IsCrossed` and `Take` would
  never trade. Create, reprice and amend-up all funnel through `Enqueue`; `Reduce` was already right.
- Spec.md — "In-Flight Mitigation is always on": tag 9768 = 1 on every session; `QuantityFilled`
  is cumulative across every replace; an adapter that cannot get IFM must normalise `CumQty` before
  the server sees it.
- `cpp_alignment_report_2026-09-22.md` (new) — the two contracts for the C++ session and adapter:
  acceptance before trade (the two-branch `OnOrderState`, why it is not defensive, the leak
  evidence, the audit check) and IFM always on (`CumQty` = `QuantityFilled`, cumulative).

## Unreleased (working tree, 2026-09-14)

### One strategy run per `ReadSocket` pass (see Spec.md "One strategy run per pass")

- `Provider/Client.cs` — two-phase pass: fold everything queued, then raise once per dirty book
  (`Instrument.RaiseChanged`) and position (`Position.RaiseChanged`). Each instrument ring is read
  at most 64 times per pass. Strategies keep their `QuoteChanged` / `PositionChanged` subscriptions.
- `Data/Instrument.cs` — `OnMarketByPriceDelta` split into `ApplyMarketByPriceDelta` (per delta:
  image + `MarketByPriceDelta`) and `RaiseChanged` (per pass: `QuoteChanged` only if the quote
  differs from the start of the pass, then `MarketByPriceChanged`).
- `Provider/Position.cs` — `OnPositionHeader` → `ApplyPositionHeader` (keeps the latest header) +
  `RaiseChanged`.
- `cpp_alignment_report_2026-09-14.md` (new) — port note: the two phases, the 64-read bound and
  why the execution channels are unbounded, the net-change `QuoteChanged` rule, event ordering,
  verification.
- `Workspace/Workspace.axaml(.cs)`, `Workspace/WorkspaceRunner.cs` — File → Save Screenshot...:
  save picker, PNG of this workspace window via `CaptureScreenshotAsync(path, window)`.

## 2026-09-10 — single-writer server rows, server-wide RiskLimit, audit-trail fixes

### `TradingStatus`: the runtime path (header byte + ring tick)

- `Data/Tick.cs` — `TickType.TradingStatus = 20` (outside the audit's OrderType byte range),
  `TradingStatusUpdate` (TickHeader + fold byte, padded to 64 like Trade), `Tick.AsTradingStatusUpdate()`;
  the `TradingStatus` enum moves here from Instrument.cs, values unchanged.
- `Provider/Server.cs` — `OnTradingStatusUpdate(in tick)`: stores the byte at `InstrumentHeader`
  offset 7 and broadcasts the tick on the instrument's data ring. Call it on the thread that owns
  that ring.
- `Provider/Client.cs`, `Data/Instrument.cs` — ring case → `Instrument.OnTradingStatusUpdate`,
  which raises `TradingStatusUpdateEvent` on change against a private mirror (the header row is
  already updated by the time the tick arrives, so it cannot be the guard).
- Not yet: `IsInSession` still follows `SessionManager`; no `HaltReason`, no audit, no simulator
  emission. C++ note: `cpp_alignment_report_2026-09-10.md`, amendment T1–T5.

### Audit-trail fixes from the 2026-09-08 live run (see Spec.md "Cancel-pending orders")

- `Provider/Position.cs`, `Strategy/Algo.cs` — a side with an unconfirmed cancel takes no new
  orders: the actives enumerator reports `IsPendingBuyCancel` / `IsPendingSellCancel`,
  `SnapshotActives()` captures them under the era rule, Phase 5's per-tick lock is seeded from
  them. RTY, NQ and NKD each hit `PositionExceedsRiskLimit` ~400 µs after a cancel-all on
  2026-09-08 because the replacement was counted alongside the still-reserved cancel.
- `Provider/RiskLayer.cs` — the server's `TargetIsActive` no-op check is Amend-only. A Cancel
  always equals the acked profile, so with the check applied every first cancel was refused (69 of
  69 on 2026-09-08) and only the Seq+2 retry got through a round trip later.
- `Execution/Order.cs`, `Provider/Client.cs`, `Provider/Server.cs` — one clock for the audit:
  `OrderTarget` gains `TriggerTimestamp` (NIC arrival of the message the target reacted to; 44 →
  52 bytes, wire), `OrderHeader.NicTimestamp` on a target is the client's send time, the server
  stamps `NicTimestamp = now` on every state it applies (fills share their state's stamp) and on
  its own rejects (so a reject sorts after the target it copies).
- `Logging/LoggingServer.cs`, `Widget/AuditTrailWidget.axaml.cs` — the logging server orders
  execution records by `NicTimestamp` (`RiskLimit` by its own `Timestamp`, control requests at the
  watermark); the audit widget uses the same key, stable-sorted, and reverses the live tail so ties
  sort as in history.
- `Provider/AlertManager.cs` — alert wire is `Header | [OrderRejected | String64 Symbol] | ASCII
  message`; the symbol is resolved and an exception rendered on the alert thread, never the
  caller's. `AlertWriter` decodes through the same `Alert.FromBytes`.
- `Strategy/Scenario.cs`, `Testing/*` — `GetFuture` only registers a product search in
  simulation; the Testing scenario pairs micro/full contracts (MYM/YM, M2K/RTY, MNQ/NQ, MNK/NKD);
  profit series per root/total via before/after tick hooks.
- `cpp_alignment_report_2026-09-10.md` (new) — amends the 2026-09-08 report for everything in this
  entry: `OrderTarget` 52 B, `RiskLimit` 32 B, `ControlRiskLimit`, `OrderRisk` layout, threading
  model, `NicTimestamp` stamping, verification checklist.

### `OrderRisk` quantity ceiling 55 → 65535 (see Spec.md)

- `Execution/Order.cs` — `OrderRisk` is a count + cached max + 30 × `ushort` compact array, still
  64 bytes, same API and multiset semantics. The 55 cap was the `Bitset64` + 56-counter byte
  budget. Benchmarked equal to the bitset over 1M order lifecycles; every SIMD layout was 2× slower
  (store forwarding). `Algo.NewAmend`'s clamp is unchanged and now clamps at 65535.
- `Tools/Array.cs` — `Array30<T>` (+ converter, mirrors `Array32`). `Array56<T>` is now unused.
- `cpp_alignment_report_2026-09-10_orderrisk.md` — port note for the C++ side (layout, semantics,
  reference implementation, and the differential test that validated the C# struct — 400k random
  ops against a plain list; the C# test itself is not in the repo).

### Risk-limit edits are requests: `ControlRiskLimit` on the execution channel (see Spec.md)

- `Provider/Allocate.cs` — `ControlRiskLimit` (`ControlType.RiskLimit = 201`): config fields only.
- `Provider/Server.cs` — `ReadExecution` applies it on the CoreGroup thread (`OnControlRiskLimit`:
  fields in place under the row's seq bump, aggregates untouched, the row posted to the server's
  audit socket — the request itself is not audited, the client tap already logs it). `OnRiskLimit`
  and `SaveRiskLimit` deleted: the server no longer accepts a `RiskLimit` row from a client and no
  longer writes `.risklimit` files.
- `Logging/LoggingServer.cs` — the `AuditWriter` appends a posted `RiskLimit` row to
  `RiskLimits/<symbol>.risklimit` (`_riskLimitWriters`, same path helper the server reads back at
  allocation; the reader flushes every writer per batch, like fills and positions). Only the
  server's audit socket ever carries a row now. `ControlRiskLimit` gets a serializer case so the
  tapped request appears in the client's audit.
- `Provider/Client.cs`, `Provider/TCPServer.cs`, `Widget/RiskLimitEditDialog.axaml.cs`,
  `Widget/RiskLimitsWidget.axaml.cs` — send the request on the instrument's execution channel
  instead of the row on the admin channel.
- `ControlAlgoStatus` moved the same way: `Client.OnControlAlgoStatus` writes it on the instrument's
  execution channel, `ReadExecution` audits and applies it, `ReadAdmin` no longer accepts it. The
  admin thread now touches no instrument row after allocation.
- `Widget/RiskLimitsWidget.axaml.cs`, `Widget/PositionsWidget.axaml.cs` — the server polls a
  client's execution channel only for CoreGroups it has allocated in, so the GUI allocates the
  instrument to its manual client first when it has not (queued ahead of the control).
- `cpp_alignment.md` §5 and the 2026-09-08 report C3/C4 — the copy-the-live-`Worst*` item replaced;
  the queue-routing prescription amended to channel routing.
- `Provider/Context.cs` — client-level `AllocateInstrument(clientId, instrumentId)` returns early
  when the client's bit is already set. It used to rewrite the live local position row from file
  (forcing Paused) and RMW the bitsets on every call from the admin thread — the strategy-0 union
  rule re-ran it on every other client's allocation of the same instrument, against a row the
  CoreGroup thread may be filling. Rows are now initialised exactly once, like the instrument-level
  half; the admin thread no longer writes any row a client is trading.
- `Provider/Server.cs` — threading comments rewritten: there is no RX thread. One CoreGroup thread
  per segment runs `ReadFromIlink()` then `ReadFromClients()`, so exchange events and client
  targets/controls apply on one thread; the injection queue's only producers are off-thread cancels
  (client close on the listen thread, hub); the return-channel spinlock is uncontended insurance.
- **`StrategyId` removed from `RiskLimit` and `ControlRiskLimit`** — risk limits are server-wide,
  one row per instrument; the field was never enforced or restored per strategy and only decided
  where an echo went. `RiskLimit` is 32 bytes (was 36; `sizeof` assert amended in the C++ note),
  `ControlRiskLimit` 20. The strategy echo is gone (no client consumed it); the row is posted to
  the server audit only. RiskLimits widget drops its StrategyId column.
- `cpp_alignment.md` §3 and the 2026-09-08 report — layout paragraph amended; `sizeof == 64` and
  the reject reasons are unchanged, so only the field list moves for the C++ port.

---

## Unreleased (working tree, 2026-08-11)

### Strategy 0 / ServerStrategy (see Spec.md)

- `Spec.md` (new) — normative model: strategies, strategy 0, workspaces, allocation union.
- `Provider/Server.cs` — every allocation also provisions strategy 0 (the union rule), which is
  what lets a server workspace create orders without a validator special-case.
- `Provider/Context.cs` — `ServerStrategyName` (ServerStrategy directory = Strategies tree under the
  server's leaf name), used for strategy 0's position files; `AllocateClientId` throws if a client
  takes the server's name.
- `cpp_alignment.md` (new) — full handoff list to bring HFT_cpp in line (wire structs, renames,
  RiskLayer port, strategy 0, guards).

### GUI: allocate instruments from the grid

- `Provider/Client.cs` — `ManualClient.OnAllocateInstrument` (any-thread, drains on owner thread).
- `Widget/InstrumentHeadersWidget.axaml.cs` — right-click → Allocate <symbol>; row refreshes alone
  via the client's `Instrument` event (the subs-diff timer never fires for GUI allocations in a
  strategy workspace).

### Fixes

- `Strategy/Scenario.cs` — type-guard before `AsFuture()` in the three lookup loops; a realtime
  context contains spreads/empty slots and the blind cast crashed live startup with
  NotSupportedException.
- `Provider/RiskLayer.cs` — reserve path applied the order sign three times (cancels for sells:
  WorstShortWorkingQuantity climbed positive, the +13 in the widget); now magnitude deltas with
  the direction applied once at the aggregate. Exchange-reject release direction fixed the same
  way.

---

## Unreleased (working tree)

### `Header<T>.Type` is no longer `readonly` — JSON round-trip was silently zeroing the message type

`Json.Options` sets `IncludeFields = true`. System.Text.Json will *serialise* a readonly field but
cannot *deserialise into* one, so it skips it. For any struct whose outer `Header` field is writable
(`RiskLimit`, `OrderState`), STJ built a fresh zeroed `Header<T>`, failed to populate `Type`, and
assigned that over the value the field initializer had put there. `PositionHeader` and
`AllocateInstrument` escaped only because their outer `Header` field is `readonly`, so STJ never
touched them.

Every dispatcher switches on the first byte, so the effect was: `ServerContext.AllocateInstrument`
restores a limit from `<symbol>.risklimit` with `Header = 0`; the GUI reads that struct, an operator
edits it, and `Server.ReadAdmin`'s `switch (rdst[0])` hits `default: break`. **Editing a risk limit
did nothing for any instrument whose limit had been restored from file** — no reject, no log line.

`[StructLayout(Size = 4)]` and `fixed byte _reserved[3]` unchanged, so no wire-layout consequence.

- `Data/Instrument.cs` — drop `readonly` from `Header<T>.Type`

### Risk limit working quantities were only ever growing

Three independent causes:

1. **Cancel never released.** `InstrumentSimulator.Delete` called `Update` with `Quantity` rewritten
   to `QuantityFilled`, so `Quantity == QuantityFilled` was always true and every cancel came back
   labelled `Filled` — which `RiskLayer.OnOrderState` explicitly excluded. The whole reservation
   leaked, permanently, on every cancelled order.
2. **Sign convention was inconsistent.** `GetWorstOrderQuantity` returns a magnitude, but
   `GetShortQuantityAllowance` and `OnFill` treat `WorstShortWorkingQuantity` as signed-negative. The
   reserve and ack paths added the unsigned magnitude, driving the short aggregate positive — so
   shorts grew on reserve, and `OnFill`'s `-= Quantity` (negative for a sell) grew them again.
3. **The short position limit could never trip.** Falls out of (2): with the short aggregate positive,
   `worstShortQuantity = position + worstShortWorkingQuantity` was compared against
   `< -MaxPositionQuantity` and never satisfied it, however much was working.

Fixes:

- `Simulator/ServerSimulator.cs` — `Update` takes an `OrderStateReason`; the caller states the
  terminal reason (`Canceled` from `Delete`, `Filled` from the fill/amend sites) instead of `Update`
  inferring it. `Delete` now follows the FIX shape: `OrderQty` survives a cancel, `CumQty` reports
  what filled, `LeavesQty` goes to zero via `OrdStatus`. That also preserves the order's **side**,
  which was being destroyed when nothing had filled.
- `Provider/RiskLayer.cs` — `OnOrderState` releases on `OrderStateStatus.Done` rather than on a
  reason match, so a cancel/reject/expiry cannot leak by carrying a label the switch doesn't know.
  Reserve and ack deltas now carry `OrderProfile.Sign`.

### Server startup

- `Provider/Server.cs` — `InitDirectories()` creates `Alerts`, `Audit`, `Fills`, `Positions`,
  `Series`, `Clients`, `Instruments` under the server directory, and clears them outside Realtime so
  a backtest starts from a clean slate.
- `Provider/Context.cs` — `AllocateInstrument` stamps `riskLimit.InstrumentId`, so a limit restored
  from file carries the id of the instrument it was loaded for rather than the one it was saved under.

---

## `01830c1` — ServerSimulator wraps Server; delete the duplicated server implementation

`ServerSimulator` now holds one `Server` and supplies only the timing around it:

```
exchange -> _byClientTimestamp -> ServerSimulator -> Server -> socket -> client
client   -> socket -> Server -> ServerSimulator -> _byExchangeTimestamp -> exchange
```

`OnInterject` calls `Server.ReadExecution`/`ReadAdmin` directly, so the client→server leg has no
delay; only the exchange→client leg is queued. Latency is unchanged — same enqueue timestamps, same
`<= now` release condition; only the handler on the far side of the queue moved.

Removed from `ServerSimulator` (−314 lines): its own `ServerSocket`, audit and logging sockets,
`ServerContext`, `RiskLayer`, instrument rings, `OnClientAllocated`, `OnClientDeallocated`,
`AllocateInstrument`, `OnControlAlgoStatus`, `OnRiskLimit`, `SaveRiskLimit`, `OnOrderTarget`,
`OpenInstrumentData`, and the whole `FromNicToClient_*` family.

Also:

- `Provider/Server.cs` — `Timestamp.UtcNow` → `Clock.Now` throughout. Wall-clock is correct for the
  C++ realtime server but wrong the moment a backtest drives the same code.
- `Provider/Server.cs` — `OnRiskLimit` carries the live working quantities across an operator edit,
  since the sender read-modify-writes the whole struct.
- `Provider/Context.cs` — `AllocateInstrument` sets `AlgoStatus` explicitly: `Live` in simulation (no
  operator to un-pause a backtest), `Paused` in realtime rather than inheriting whatever the restored
  row said, so a persisted `Live` cannot re-arm a strategy at startup.

**Consequence:** risk validation is now live in backtests. The simulator previously constructed a
`RiskLayer` and never called it.

---

## `ef0f733` — Mirror C++ persistence protocol, port Server, add risk limit editing

### Socket layer — byte-for-byte with the C++ `persist-client-sockets` branch

- `ServerHeader.Persistance` wire field (`sizeof` 173, offset 172)
- Shared-memory region names **path-joined** via a new `FileSystemPath operator/`, so they sanitize to
  the same string the C++ `std::filesystem` join produces. Concatenation named a different, empty
  region — `CreateOrOpen` creates it happily, so the symptom was a hang or a permanently empty read,
  never an error. The `.server`/`.audit`/`.alert` suffixes stay concatenated: they are extensions,
  and `LoggingServer` parses them with `Path.GetExtension`.
- `ClientStatus.Detached` — client sockets outlive their client process, so the server keeps writing
  into the ring (an iLink3 retransmit lands somewhere) and the audit tap keeps reading. Write gate
  accepts `Open || Detached`; reads stay `Open`-only; reconnect reuses the existing socket.
- `Protocol.SkipRing` + `Recover()` on both socket halves. Nothing clears shared memory any more:
  `Reset()` cannot work as a synchronisation mechanism because it clears one side's cursors while the
  peer's live in another process. Both sides recover instead.
- `GetReadStatus`/`GetReadStatusFromRing` check `Magic` and resolve the cursor the way the read path
  does, so probe and read cannot disagree permanently.
- `LoggingServer` — resubscribe hardened against the deferred-removal race, identity-checked
  `TryRemove`, and `RiskLimit` recorded in the audit.

### `Provider/Server.cs` — port of `Server.hpp`

Method-for-method, latency-free. Divergences, all forced: `NewSeries`/`LoggableManager` omitted
(they live in Strategy, which references Provider); `WriteToExecution`'s one-arg template takes the
header explicitly (C# generics can't read a field off an unconstrained `T`); `ExecutionLock` replaces
`RAIISpinLock`; `CancelAllOrders` builds a probe `OrderId` per slot because Context keys order rows by
`OrderId` rather than a raw global index.

### Risk limit editing

Right-click a row → dialog → admin channel → server applies, appends to `<symbol>.risklimit`, grid
picks it up. `RiskLimit` gained `Timestamp` and `StrategyId`.

---

## Open / known incomplete

- ~~**`RiskLayer` reservation throws client-side.**~~ — resolved 2026-10-04: the client's RiskLayer
  runs over the client's own writable context and reserves for its algo orders (see the top entry).
- ~~**Acked amend-down releases nothing.**~~ — resolved 2026-10-04: `OrderRisk` records the acked
  quantity, so an acked amend-down releases at the ack.
- ~~**Rate limits are enforced nowhere.**~~ — resolved: order entry is rate-limited per CoreGroup by
  `RollingRateLimit` (`TooManyOrdersPerSecond`), server-side only.
- ~~**`OrderRisk` caps order quantity at 55**~~ — resolved 2026-09-09: ceiling is 65535 (compact
  array layout, see the top entry and Spec.md).
- **Order.hpp is not yet mirrored** for `RiskLimit`'s new fields. C++ `RiskLimit` is 40 bytes; C# has
  moved on. See `RiskLayerRefactorPlan.md` §5 Step 0.
- **Simulation defaults limits to `int.MaxValue`** (`GetMaxLimits`), so no backtest has ever exercised
  a quantity limit. `Scenario.SetRiskLimit(instrument, maxOrderQuantity, maxPositionQuantity)` is the
  hook for the certification harness.
- **Unknown message types are dropped silently** — `default: break` in `Server.ReadAdmin`/
  `ReadExecution`, `default: return ""` in `AuditWriter.SerializeToLine`. The `Header<T>` bug above
  was invisible for exactly this reason; counting or logging them would have surfaced it immediately.

See `RiskLayerRefactorPlan.md` for the full risk-layer design and the certification evidence plan.
