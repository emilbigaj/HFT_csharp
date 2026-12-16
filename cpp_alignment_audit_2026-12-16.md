# C# / C++ line-by-line alignment audit, 2026-12-16

C# working tree at 72565c1 against HFT_cpp main 5617900. 43 file pairs plus the unpaired files; 9 reviewers, each finding re-checked by a second agent. 228 findings: 0 critical, 17 major, 159 minor, 52 comment (213 confirmed, 14 partly, 1 unverified, 0 refuted).

## Application

- **APP-1** [major, confirmed] C# Tools/Application.cs:73-77,148-155,179 | C++ Tools/Application.hpp:105-108 (no ProcessExit/atexit hook anywhere)
  - Difference: C# runs the exit chain on every process exit, including a normal return from Main (the ProcessExit hook). A second caller blocks until the first caller's chain finishes. C++ registers no atexit or equivalent, so a C++ program that returns from main without calling OnExit skips every exit action. A second caller returns at once with false instead of waiting: C++ Scenario works around this by sleeping forever when IsExiting (Strategy/Scenario.hpp:126-128).
  - Fix: Add a completion flag set at the end of OnExit. Make a second caller wait on it (for example std::atomic<bool>::wait) before returning, as C# s_exited does. Register OnExit with std::atexit, or call it at the end of each main, to match ProcessExit.
- **APP-2** [major, confirmed] C# Tools/Application.cs:160-161 | C++ Tools/Application.hpp:119-122
  - Difference: OrderByDescending is stable, so exit actions of equal priority (most use the default 0) run in the order they were added. std::sort is not stable, so C++ may run them in any order, for example closing a socket before the writer that flushes through it.
  - Fix: Use std::stable_sort with the same comparator.
- **APP-3** [major, confirmed] C# Tools/Application.cs:70-112 | C++ Tools/Application.hpp:42-71
  - Difference: In .NET, signal callbacks run on the runtime's signal-handling thread, so the exit actions run in normal thread context. C++ runs the whole OnExit chain, which takes s_mutex, uses iostream and allocates, inside the asynchronous signal handler. If the signal lands on a thread holding s_mutex or the malloc lock, the process deadlocks. Further differences: CancelKeyPress also handles SIGQUIT (ControlBreak), which C++ leaves at its default core dump; C++ ends with std::exit(signal), so the exit code is 2 or 15 where .NET uses default-signal termination; C# handles SIGTERM through ProcessExit; and C# installs its handlers on first use of Application, while C++ installs them at static initialisation in every binary.
  - Fix: Block SIGINT/SIGTERM/SIGHUP/SIGQUIT in the main thread before other threads start. Run a dedicated thread that sigwait()s and calls OnExit, then re-raises with the default action. This runs the chain off signal context, as .NET does. Include SIGQUIT.
- **APP-4** [minor, confirmed] C# Tools/Application.cs:17-19,28-31,165-167 | C++ Tools/Application.hpp:24,29-31,38
  - Difference: C# Cancel nulls the delegate, so a short-lived owner such as a per-day writer is not kept alive by the process-wide queue. C++ only sets a flag and keeps the std::function, with its captures, in s_actions for the life of the process. The comments say different things too.
  - Fix: In Cancel, also clear Action under s_mutex (or swap it out atomically), and carry over C#'s comment about why the closure is dropped.
- **APP-5** [minor, confirmed] C# Tools/Application.cs:34,116-123,134,157,170,175 | C++ Tools/Application.hpp:38,92,110,124-141
  - Difference: The start line differs, and C++ does not print the per-action 'Executing exit action' line. C# prints the whole exception, where C++ prints what(). The whitespace test covers fewer characters in C++ (no \v or \f). Actions is public in C# and private in C++. DetachConsole, used by C# Mirror only, is absent. ExitAction members are ordered Name/Action/Priority in C++ and Name/Priority/Action in C#.
  - Fix: Print the C# start line and the per-action line. Test whitespace with std::isspace. Order the ExitAction members as in C#.

## AtomicEnum

- **ENUM-1** [minor, confirmed] C# Tools/AtomicEnum.cs:54 | C++ Tools/AtomicEnum.hpp:29-32
  - Difference: C# reinterprets the state as an unsigned byte. C++ converts it straight to uint64_t, so a negative value of a signed one-byte enum sign-extends and sets every epoch bit.
  - Fix: Write static_cast<uint64_t>(static_cast<uint8_t>(state)).
- **ENUM-2** [minor, confirmed] C# Tools/AtomicEnum.cs:19-24,46-51 | C++ Tools/AtomicEnum.hpp:50
  - Difference: A default C# AtomicEnum holds word 0 (state 0, epoch 0). C++ has no default constructor, so a field must be initialised explicitly.
  - Fix: Add AtomicEnum() : _word(0) {} so a default member matches C#.
- **ENUM-3** [comment, confirmed] C# Tools/AtomicEnum.cs:11,14,18,75 | C++ Tools/AtomicEnum.hpp:12,15,18,74
  - Difference: The C# comments contain mojibake ('Ã¢â‚¬â€', an em dash decoded as cp1252). The C++ text is clean. The wording is otherwise identical.
  - Fix: None for C++. Re-save the C# file as UTF-8 with a plain '-'.

## Bitset

- **BIT-1** [minor, confirmed] C# Tools/Bitset.cs:59-69 | C++ Tools/Bitset.hpp:67-70
  - Difference: The C# indexer can also set or clear a bit. C++ has only the read operator[].
  - Fix: Add a setter, for example void Set(int32_t index, bool value) using Bit(index) and the same expression, if any ported caller assigns through the indexer.
- **BIT-2** [minor, confirmed] C# Tools/Bitset.cs:82-93 | C++ Tools/Bitset.hpp:81-91
  - Difference: Interlocked.Or/And are full fences. C++ uses release, which lets the compiler move later loads above the RMW. The emitted lock or/and instruction is the same on x86, so only compiler ordering differs.
  - Fix: Use std::memory_order_seq_cst (or acq_rel) on fetch_or/fetch_and, to match Interlocked's full fence.
- **BIT-3** [comment, confirmed] C# Tools/Bitset.cs:154,161 | C++ Tools/Bitset.hpp:177,183
  - Difference: The C++ comment reads 'Bitset64::-1', left over from an earlier rename. The code returns -1. Member order also differs: GetNthSetBit, LowestSet and HighestSet are in different positions.
  - Fix: Write 'or -1 if empty' and order the members as in C#.

## C#-only Data/InstrumentManager.cs (SessionManager)

- **C1** [minor, confirmed] C# Data/InstrumentManager.cs:8-64; Execution/RateLimit.cs:12-13 | C++ Execution/RateLimit.hpp:49-57
  - Difference: C++ has no SessionManager. Its one shared-code use, the RTH flag for message efficiency, is replaced by asking Session.Contains at the clock's current time, and the comment says so. The answers match at any time once the C# clock has started. Before Clock.Started fires, C# IsInSession is false, while C++ answers from the time. The 0.1 weight only matters for messages sent, which happens after the clock starts, so the result is the same. SessionManager's Changed, Opened and Closed events and IsClosedForWeekend are used only by the C# simulator (ServerSimulator.SessionManagerByExchange).
  - Fix: None. The replacement is documented.

## C#-only Tools files (Array, Error, FileStreamer, FileSystemPath, GCMonitor, LogMediary, ObjectPool, TickTocker, Timer, UnsafeStackList)

- **C4** [minor, confirmed] C# Tools/Array.cs:12-296; Tools/Error.cs:1-7; Tools/FileStreamer.cs:14,396,527; Tools/FileSystemPath.cs:9,15; Tools/GCMonitor.cs:9; Tools/LogMediary.cs:14,127,194; Tools/ObjectPool.cs:12; Tools/TickTocker.cs:66; Tools/Timer.cs:7; Tools/UnsafeStackList.cs:6 | C++ absent (ArrayN<T> -> std::array; FileSystemPath -> std::filesystem::path)
  - Difference: ArrayN<T> and FileSystemPath map to C++ std::array and std::filesystem::path (idioms). GCMonitor has no meaning without a GC (C30). FileStreamer, LogMediary, ObjectPool, TickTocker and UnsafeStackList serve the C# LoggingServer, GUI and strategy only; nothing in the shared C# Provider, Execution or Socket code uses them. Two C# files are dead: Tools/Error.cs declares no type (only a comment), and Tools/Timer.cs is an empty internal class that nothing uses.
  - Fix: None for C++. On the C# side, Tools/Error.cs and Tools/Timer.cs could be deleted (C# change, not a port item).

## C#-only Tools/ProcessId.cs (Process, ProcessId)

- **C2** [minor, confirmed] C# Tools/ProcessId.cs:9-67 (Process), 69-143 (ProcessId.IsAlive) | C++ Tools/Tools.hpp:153-161 (Tools::IsProcessAlive)
  - Difference: ProcessId.IsAlive's counterpart is Tools::IsProcessAlive in Tools.hpp. C++ lacks the own-pid shortcut. On Linux, kill(self, 0) returns 0, so the result is identical; the shortcut exists in C# for Android and Windows. Process.Exists (a named-mutex instance lock) and Process.Start have no C++ counterpart, and nothing in the shared C# projects uses them.
  - Fix: None. Optionally add the own-pid line to keep the two sides in step.

## C#-only types with no C++ need (client, strategy, simulator, backtest, GUI and .NET runtime)

- **C3** [minor, confirmed] C# Provider/InstrumentFeed.cs:15; Provider/RemoteClient.cs:9,29; Execution/Markout.cs:10,18,28; Data/Factor.cs:14,39,68,91,136,199,245,292,371,397,466; Data/InstrumentDetails.cs:20,40,56,140,156; Data/OwnOrderFilter.cs:11,22,31; Data/TickHistory.cs:14,33,52,161,422,500,997; Data/TickHistoryLock.cs:13; Data/TickQueue.cs:14,50,64,144,198 | C++ absent
  - Difference: None of these has a C++ counterpart, and C++ needs none. InstrumentFeed is the client-side book feed (Do not port, P55). RemoteClient and IManualClient are the Mirror pass-through (C2; their shared value ConnectRefusal::RemoteDesk = -7 is P1). Markout and Factor.cs are strategy statistics written by C# strategies to the C# LoggingServer. InstrumentDetails and MatchRule are the Databento catalog and simulator input; MatchRule lives in no shared row. OwnOrderFilter is backtest reconciliation; C++ Data/Tick.hpp only names it in comments. TickHistory, TickHistoryLock and TickQueue are backtest file I/O. Frequency, also in TickHistory.cs, does have a counterpart (C++ Data/Series.hpp, values identical). Format (zstd=0, csv=1) has none, and C++ needs none.
  - Fix: None.

## C++-only test files (Tools/TelegramTests.hpp, */Main.cpp)

- **T9** [minor, confirmed] C# absent (C# tests live in Data/MarketByOrderBookTest.cs, Data/MarketByPrice64Test.cs, Tools/Program.cs) | C++ Tools/TelegramTests.hpp:40-104; Data/Main.cpp:144 MarketByOrderFuzz, :440 RecordingReceiver; Execution/Main.cpp:362 Row; Socket/Main.cpp:21 DataPacket; Tools/Main.cpp:301 CaseRow
  - Difference: These are test-only types and functions with no C# counterpart. None crosses a process boundary.
  - Fix: None.

## C++-only Tools/BlockingQueue.hpp, Tools/Event.hpp, Tools/DateTime.hpp

- **T8** [minor, confirmed] C# .NET BlockingCollection<T> (Tools/Logger.cs:72, Tools/Telegram.cs:33, Provider/AlertManager.cs:100); C# events; System.DateTime/TimeSpan with TimeSpanJsonConverter (Tools/Json.cs:252-267) | C++ Tools/BlockingQueue.hpp:12-71; Tools/Event.hpp:15-61; Tools/DateTime.hpp:17-182
  - Difference: These are C++ stand-ins for .NET library types, and their counterparts are BCL types, not HFT files. One small difference: BlockingQueue::Add returns false after CompleteAdding where BlockingCollection.Add throws. Every caller on both sides (AlertManager.OnException/OnOrderRejected, Telegram.Send, Logger.Log) swallows or reports the refusal, so the result is the same. TimeSpan writes and parses the hh:mm:ss form exactly as the C# converter does. DateTime parse strictness is covered by accepted items B4 and B7.
  - Fix: None.

## C++-only Tools/ObjectQueue.hpp

- **T6** [minor, confirmed] C# absent | C++ Tools/ObjectQueue.hpp:34-183
  - Difference: ObjectQueue (an SPSC ring of fixed-size objects) is C++-only and nothing includes it. It crosses no boundary.
  - Fix: Delete it, since nothing uses it.

## C++-only Tools/Types.hpp

- **T7** [minor, partly] C# absent | C++ Tools/Types.hpp:1-26
  - Difference: The whole file is commented out and has #pragma once twice. It defines nothing.
  - Fix: Delete Tools/Types.hpp.
  - Verifier: The file is commented out and defines nothing, but it has '#pragma once' only once (line 1). It ends at '*/' plus blank lines; grep -c counts one. It is also not unused: Tools/Empty.cpp includes it with an IWYU keep pragma, and Tools/CMakeLists.txt:42 lists it. Deleting it means removing those two references too.

## Data/GenericTick.cs <-> Data/GenericTick.hpp

- **GEN-1** [minor, confirmed] C# Data/GenericTick.cs:278-359 | C++ Data/GenericTick.hpp:318-374
  - Difference: C# has eight distinct record structs. C++ has three templates and eight aliases. Bytes and JSON fields match, but the C++ type names are PriceAndQuantityStatistic<1> and so on, so anything that uses Tools::GetTypeName (log text, a region or file name) gets a different name than C#'s "OpeningPriceUpdate".
  - Fix: Declare eight named structs like C#'s, or make sure no type-name-based output ever uses these types.
- **GEN-2** [minor, confirmed] C# Data/GenericTick.cs:15-33, 96 | C++ Data/Tick.hpp:95-112; Data/GenericTick.hpp:102
  - Difference: GenericTickType numbers match but the enum lives in Tick.hpp, not GenericTick.hpp. s_tradingRulesByVenue is a namespace-level constant in C++ but a static member of TradingRules in C# (TradingRules.s_tradingRulesByVenue). C++ also adds TradingStatusBit and TradingStatuses::Bit helpers.
  - Fix: Move GenericTickType into GenericTick.hpp, make s_tradingRulesByVenue a static member of TradingRules, and fold the Bit helpers into one.
- **CMT-4** [comment, partly] C# Data/GenericTick.cs:32, 240-242 | C++ Data/Tick.hpp:111; Data/GenericTick.hpp:260-261
  - Difference: C# describes TickSizeUpdate as a live, restated-daily record that the server applies. C++ calls it reserved and says the server refuses it on an instrument with tick bands, a rule the C# comment does not state.
  - Fix: Use the C# text. If the refusal on tick-band instruments is real server behaviour, confirm C# does the same, or record it as a C++ deviation in the handoff.
  - Verifier: The refusal on tick-band instruments is not a C++-only rule: C# Server.cs:931-933 throws InvalidDataException when TickRuleType != None, the same as C++ Server.hpp:1058-1064. That half of the C++ comment is accurate C# behaviour, and the C# record comment just leaves it out. The real contradiction is 'reserved, live sends none' in C++ (Tick.hpp:111, GenericTick.hpp:260) against C#'s 'on a change and restated each day' and 'Restated in each day's 00:00 UTC block' (GenericTick.cs:32, :240-242). Align the C++ text with C#.
- **CMT-5** [comment, confirmed] C# Data/GenericTick.cs:187-189, 195 | C++ Data/GenericTick.hpp:198-204
  - Difference: C++ leaves out the C# rule that a 'no change' source row keeps the previous status and reason, and the note that old records hold reason None. Instead it documents the deleted bytes 33-37.
  - Fix: Add the C# notes on the @32 field and in the struct comment; keep the reserved-bytes note if wanted.

## Data/Instrument.cs <-> Data/Instrument.hpp

- **INS-1** [minor, partly] C# Data/Instrument.cs:509-517, 587-595 | C++ Data/Instrument.hpp:974, 981-986, 1118-1131, 1240-1297
  - Difference: In C#, the instrument's own book is a plain private field: filled only by a feed process and left empty in a process with no feed. TryGetQuote(out) falls back to TryGetQuote(in _marketByPrice), with no sequence and no loop. In C++, the book is a SharedArrayEntry passed in at construction. In a client it is a private replica, but in any context without client books (Context.hpp:760) it is the server's shared row. C++ adds MarketByPriceCopy, MarketByPriceSeq and MarketByPriceRef, and has no MarketByPrice ref accessor. TryGetQuote(Quote&) is a seqlock loop that spins on _mm_pause for as long as the sequence is odd. If the writer died mid-write, the row stays odd and the loop never ends. Bound to the server's row, it also reads data C# never reads.
  - Fix: Make the C++ instrument's book match C#'s: a process-private MarketByPrice64 owned by the instrument (or the client-book entry only), with no server-row fallback in Instrument. Make TryGetQuote(Quote&) the C# two-step: return _quote if _isQuoteValid && Open, else TryGetQuote(book, quote). Remove the spin loop; if a seqlocked read of a shared row has to stay, return false on an odd or changed sequence instead of spinning.
  - Verifier: The structural difference is real. C# Instrument.cs:511 keeps a private MarketByPrice64 _marketByPrice, and TryGetQuote(out) at :587-595 has no sequence and no loop. C++ Instrument.hpp:974 holds a SharedArrayEntry, Context.hpp:760 binds it to the server's row when _clientBooks is empty, and TryGetQuote(Quote&) at :1240-1297 spins with _mm_pause while the sequence is odd. The extra MarketByPriceCopy/Seq/Ref members are real too (Copy and Seq have no callers). The claimed effect does not happen in this tree, though. Instrument::TryGetQuote(Quote&) has one caller, Context::TryGetQuote (Context.hpp:624), and only when ClientAccess == Write. That is always a ClientContext, which allocates private books in its constructor (Context.hpp:1343). A ServerContext passes ClientAccess Read (Context.hpp:867), so it takes the non-spinning seqlock path at :625-632, which matches C# Context.cs:667-679. Instruments are created lazily, after the books exist. The book being read is therefore private memory written by the same feed thread, so a dead writer cannot leave it odd. The only way to hang is an exception thrown in the middle of the client's own write. Both results otherwise match C#: not Open gives false, a valid cached quote is returned, else the quote is read from the book. To match C#: drop the server-row fallback in CreateInstrument and the spin loop, and keep C#'s two-step body. This is latent and structural, not a reachable behaviour change, so minor.
- **INS-2** [minor, confirmed] C# Data/Instrument.cs:612, 640 | C++ Data/Instrument.hpp:981, 985, 988, 1088
  - Difference: C# reads InstrumentId live from the row (State.InstrumentId), and the self-leg uses that value. C++ copies a constructor argument 'id' into a const member, and every constructor (Future, Option, Stock, Index, Forex, Perpetual, Spread) takes that extra int32_t id. The two agree only while the caller passes the row's own id.
  - Fix: Drop the id parameter and make InstrumentId() return Header().State.InstrumentId. Build the self-leg from it, as C# does.
- **INS-3** [minor, confirmed] C# Data/Instrument.cs:707-726 | C++ absent
  - Difference: C# has FutureChain (used by Strategy.GetFutureChain). C++ has no counterpart.
  - Fix: Port FutureChain (Active, Futures, Count, Rolled, constructor, Roll) when the strategy API that uses it is ported, or record it as intentionally absent in the handoff.
- **INS-4** [minor, confirmed] C# Data/Instrument.cs:520, 619, 636, 664 | C++ absent
  - Difference: C++ Instrument has no public Quote accessor, no PriceFormat, and no TicksToPriceString.
  - Fix: Add Quote() returning _quote. Add PriceFormat/TicksToPriceString only if a C++ display needs them; otherwise list them as C#-only GUI members.
- **INS-5** [minor, confirmed] C# Data/Instrument.cs:328, 362, 483; Data/Symbology.cs:130-132, 168 | C++ Data/Instrument.hpp:905, 936, 947-948; Data/Symbology.hpp:222-229, 644
  - Difference: C# throws NotSupportedException in both places. C++ maps one to invalid_argument and the other to logic_error, so the mapping is inconsistent. C++ adds an explicit null-hook check with its own message, where C# throws a NullReferenceException. C#'s ArgumentException message ends with " (Parameter 'exchange')"; C++'s does not.
  - Fix: Map C#'s NotSupportedException to one C++ type in both places. Keep the messages identical to C#, including the ArgumentException parameter suffix if logs are compared.
- **INS-6** [minor, confirmed] C# Data/Instrument.cs:382, 395, 408, 424, 475 | C++ Data/Instrument.hpp:640, 679, 718, 760, 827
  - Difference: A row whose Symbology getter throws (for example an empty Exchange or Root) makes C# Json.Serialize throw. C++ writes "Symbology": null and carries on, so the same row gives different JSON and different error behaviour. This is documented in Tools/Json.hpp as a glaze constraint.
  - Fix: Accept and record it in the handoff as a deliberate deviation, or make the C++ ToString catch and rethrow so it fails as C# does.
- **INS-7** [minor, confirmed] C# Data/Instrument.cs:43-66 | C++ Data/Instrument.hpp:55-76
  - Difference: Declaration order of AssetClass and SettlementType is swapped. Numbers are identical.
  - Fix: Declare SettlementType before AssetClass, as C# does.
- **INS-8** [minor, confirmed] C# absent (C# InstrumentState/FutureHeader/OptionHeader/StockHeader/PerpetualHeader/LeggedHeader have no ToString override) | C++ Data/Instrument.hpp:367-370, 631-634, 670-673, 709-712, 751-754, 818-821
  - Difference: C++ gives these structs a JSON ToString. In C#, ToString on them returns the type name (e.g. "Data.InstrumentState").
  - Fix: Remove the extra ToString members, or add the same overrides to C# if they are wanted on both sides.
- **CMT-1** [comment, confirmed] C# absent | C++ Data/Instrument.hpp:53
  - Difference: The comment is stale: C++ TradingStatus is declared in Data/GenericTick.hpp:25, not Tick.hpp.
  - Fix: Delete the line, or say GenericTick.hpp.
- **CMT-2** [comment, confirmed] C# Data/Instrument.cs:557, 574-583 | C++ Data/Instrument.hpp:1005-1009, 1017
  - Difference: The C++ 'Raised on TRANSITIONS only ... private mirror' paragraph describes TradingStatusUpdateEvent and _tradingStatus, but it sits above TradeChanged. The TradingStatusUpdateEvent line below it (1017) is mis-indented. C# has no such paragraph.
  - Fix: Move the transition paragraph to TradingStatusUpdateEvent (or drop it to match C#) and fix the indentation.
- **CMT-3** [comment, confirmed] C# Data/Instrument.cs:585-586 | C++ Data/Instrument.hpp:1240
  - Difference: The C++ TryGetQuote(Quote&) has no comment explaining the fallback and that it runs on the feed thread only.
  - Fix: Copy the C# comment once the body matches C# (see INS-1).

## Data/MarketByOrder.cs <-> Data/MarketByOrder.hpp

- **DB-21** [minor, confirmed] C# Data/MarketByOrder.cs:63-64 (Tools/Tools.cs:295-308) | C++ Data/MarketByOrder.hpp:74, 76
  - Difference: C# NextPowerOfTwo returns 1 for 0 or less and caps at 2^30. std::bit_ceil on a negative value cast to uint32 is undefined or huge, and it does not cap above 2^30. The results differ only for out-of-contract sizes.
  - Fix: Use a Tools::NextPowerOfTwo with C#'s semantics (value <= 1 gives 1, capped at 0x40000000), if one exists in C++ Tools. Otherwise leave this as is and note it as out of contract.

## Data/MarketByPrice.cs <-> Data/MarketByPrice.hpp

- **DB-1** [minor, partly] C# Data/MarketByPrice.cs:680-688 | C++ Data/MarketByPrice.hpp:567-578
  - Difference: In MarketByPrice64.OnTrade, C# writes into a span sized from deltaSpan. If more traded levels rest in the book than the span holds, the write overruns the span and C# throws IndexOutOfRangeException. This happens when a trade has more than 64 levels and repeats a price, because the caller sizes deltaSpan with SizeOfDelta = min(LevelsCount, 64). C++ silently stops at capacity and applies a truncated delta, so the book changes where C# would have thrown.
  - Fix: Remove the levelsCapacity break and fail as C# does: before the write, if levelsCount == levelsCapacity, throw std::out_of_range("Index was outside the bounds of the array."). Alternatively, if silent truncation is the behaviour you want, change C# first and record it in Spec.md.
  - Verifier: The difference is real: C# MarketByPrice.cs:680-687 writes into a span sized min(LevelsCount,64) and would throw IndexOutOfRangeException; C++ MarketByPrice.hpp:568-576 stops at capacity. It is reachable only when a trade lists more than 64 levels and repeats a price, so that more than 64 of its levels are found in a 64-level side. That breaks the Trade contract of 'one level per price' (Tick.cs:166). With LevelsCount <= 64 no overrun is possible even with repeats, because levelsCount <= LevelsCount <= span length. So this is a difference only for out-of-contract input. Without the guard, C++ would write past a fixed stack buffer (s_maxSizeOfDelta), so the guard is defensible. Align by adding the same guard in C# (C# first), or have C++ throw; it is not a major behaviour difference.
- **DB-2** [minor, confirmed] C# Data/MarketByPrice.cs:476 (IsCrossed); :55-64 (WorstTicks); :418-454 (SideByPrice64PtrEnumerator); :76-80 (ActiveMask) | C++ absent
  - Difference: C++ is missing MarketByPrice64.IsCrossed, SideByPrice64.WorstTicks, SideByPrice64PtrEnumerator and the private ActiveMask. In C#, IsCrossed is used only by Simulator/ServerSimulator.cs:130 and WorstTicks only by Simulator/OrderManager.cs:501, and C++ has no Simulator. PtrEnumerator and ActiveMask are not used anywhere in C#.
  - Fix: Add IsCrossed() and WorstTicks() with the same bodies (WorstTicks returns 0 on an empty side, otherwise MapBestOffsetToTicks(_bitset.RotateRight(_bestIndex).HighestSet())). Alternatively, record them as C#-only (simulator) in the handoff. Unused C# ActiveMask and PtrEnumerator could instead be deleted in C#.
- **DB-3** [minor, confirmed] C# Data/MarketByPrice.cs:488-534 | C++ Data/MarketByPrice.hpp:419-448
  - Difference: MarketByPrice64.ToString text differs (diagnostic only). C++ adds SendingTimestamp to the header line, which C# does not print. C++ also ends the last bid line with a newline, where C# breaks before it. C# uses Environment.NewLine, which is \r\n on Windows.
  - Fix: Print only ExchangeTimestamp and NicTimestamp in the header, and leave out the newline after the last bid (append "\n" only between bids).
- **DB-4** [minor, confirmed] C# Data/MarketByPrice.cs:554, 580 | C++ Data/MarketByPrice.hpp:460, 488
  - Difference: C# takes dst by value, so its Slice line is dead and its comment is false: the caller's span is never shrunk. C++ takes dst by reference and really shrinks the caller's span, and C++ callers rely on that (Provider/Server.hpp:1132-1137, Provider/Client.hpp:393-394). The result is the same, because SnapshotAsUpdate reads only as far as the header counts say. The signatures and the meaning of that line differ.
  - Fix: No behaviour change is needed. To align: either take dst by value in C++ and let callers slice by mbp.SizeOf(), as C# Server.cs:1016-1017 does, or make C# take `ref Span<byte> dst`. In C#, delete the dead line or fix its comment.
- **DB-5** [minor, confirmed] C# absent | C++ Data/MarketByPrice.hpp:66-69
  - Difference: C++ adds SideByPrice64::Clear(), which has no C# counterpart. C# and C++ MarketByPrice64::Clear both reassign the sides directly.
  - Fix: Remove SideByPrice64::Clear(), or add it to C# if it is used.
- **DB-6** [comment, confirmed] C# Data/MarketByPrice.cs:259, 266, 274-275, 278, 281, 284, 346 | C++ Data/MarketByPrice.hpp:177, 184-200, 244
  - Difference: In SideByPrice64.TrySetQuantity, C++ drops the comments that explain non-obvious invariants: far-worse is ignored; far-better re-anchors without aliasing; stale quantities are safe because reads gate on the bitset; the quantity is written before the bit is set; levels cleared out of the window keep their stored quantity. C++ also drops the '(see Spec.md)' pointer.
  - Fix: Copy these comments into C++ TrySetQuantity at the matching lines, and append '(see Spec.md)' to the Why line.

## Data/MarketByPriceFromOrders.cs <-> Data/MarketByPriceFromOrders.hpp

- **DB-22** [comment, confirmed] C# Data/MarketByPriceFromOrders.cs:318, 209 | C++ Data/MarketByPriceFromOrders.hpp:395-396, 243
  - Difference: Refill's Why comment gives a different reason (an endless walk in C#, a level passing as inside the window in C++). C++ also drops C#'s note on clamping the start. The class comment in C++ leaves out the measured 15 to 19 ns per event.
  - Fix: Use C#'s Refill Why line verbatim, and add '(15 to 19 ns an event measured)' to the class comment, or note that it is a C# measurement.

## Data/Series.cs <-> Data/Series.hpp

- **SER-1** [minor, confirmed] C# Data/Series.cs:34-35 | C++ Data/Series.hpp:26 (absent)
  - Difference: C++ FileType stops at StdDev = 13 and lacks Markout = 14 and Correl = 15. FileType is not used anywhere in C++ today, so nothing misreads, but the wire enum is incomplete.
  - Fix: Add Markout = 14 and Correl = 15 to Data::FileType.
- **SER-2** [minor, confirmed] C# Data/Series.cs:62-123 | C++ absent (FillType is in Execution/Order.hpp:229)
  - Difference: C# Series.cs defines FillType, Filld, Histogram and Candle (Candle with OnTrade/OnClose). C++ Series.hpp has none of them: FillType lives in Execution/Order.hpp with matching values (0..3), and Filld, Histogram and Candle do not exist in C++.
  - Fix: Port Filld, Histogram and Candle if any C++ consumer needs them, or record them as C#-only. Moving FillType into Data (as in C#) is optional; its values already match.
- **SER-3** [minor, confirmed] C# Data/Series.cs:39-60 | C++ Data/Series.hpp:51-58, 77-85
  - Difference: A default-built C# Point or Pair is all zeros. A default-built C++ Point or Pair leaves Value, First and Second uninitialized.
  - Fix: Give the doubles = 0 initializers (Value = 0, First = 0, Second = 0).
- **SER-4** [minor, partly] C# Data/TickHistory.cs:21-29 | C++ Data/Series.hpp:29-44
  - Difference: Values match, but C++ declares Frequency in Series.hpp while C# declares it in TickHistory.cs.
  - Fix: Move Frequency (and its EnumEntries specialization) to Data/TickHistory.hpp to mirror C#.
  - Verifier: The placement difference is real: C# TickHistory.cs:21-29 vs C++ Series.hpp:29-44, with matching values. The proposed fix does not work as written, though: C++ has no Data/TickHistory.hpp (the Data dir holds Currency, Fees, GenericTick, Instrument, MarketByOrder, MarketByPrice, MarketByPriceFromOrders, Series, Symbology, Tick, Venue). Either create TickHistory.hpp with Frequency in it, or record the placement as deliberate until TickHistory is ported.

## Data/Symbology.cs <-> Data/Symbology.hpp

- **SYM-1** [minor, confirmed] C# Data/Symbology.cs:222, 366 | C++ Data/Symbology.hpp:367-369, 592
  - Difference: C# NumberStyles.Float accepts surrounding whitespace, a leading '+' and "Infinity"/"NaN" in any case. int.Parse accepts whitespace and a sign. C++ from_chars rejects whitespace and '+', but accepts "inf"/"nan"/"infinity" in lowercase. So a hand-written symbol can parse on one side and fail on the other. This is in the same family as the accepted B4, but the strike and the spread weight are not on the B4 list.
  - Fix: Add the strike and spread-weight parsing to B4 as accepted, or make C++ accept the same inputs as NumberStyles.Float and NumberStyles.Integer.
- **SYM-2** [minor, confirmed] C# Data/Symbology.cs:295, 326 | C++ Data/Symbology.hpp:496, 505-506
  - Difference: C# SymbolLeg is a public top-level type and GetLegsTicker is public static. In C++ both are protected members of LeggedSymbology. C++ also adds a ToLegs helper that C# does not have.
  - Fix: Make SymbolLeg a public namespace-level struct and GetLegsTicker public, as C# has them.

## Data/Tick.cs <-> Data/Tick.hpp

- **DB-10** [minor, confirmed] C# Data/Tick.cs:143-148, 152-161 | C++ absent (Data/Tick.hpp:177-221)
  - Difference: C++ Quote has no ClampedMicroPrice and no (bid, ask, tickSize) constructor. Because C# serialises public properties (IncludeFields = true, properties by default), C#'s Quote JSON has a ClampedMicroPrice field that C++ JSON lacks. Nothing in C# calls ClampedMicroPrice.
  - Fix: Add ClampedMicroPrice() with the same arithmetic, add it to the glaze write-only list, and add the Quote(Level bid, Level ask, double tickSize) constructor.
- **DB-11** [minor, confirmed] C# Data/Tick.cs:93-108 | C++ absent (Data/Tick.hpp:115-135)
  - Difference: C++ Level has no ==/!= operators and no constructor. It is an aggregate, and parenthesised init works in C++20. C# uses Level == only in Simulator/ServerSimulator.cs:747, which C++ does not have.
  - Fix: Add `bool operator==(const Level&) const = default;`, which also gives !=, to match C#.
- **DB-12** [minor, confirmed] C# Data/Tick.cs:508-509 | C++ Data/Tick.hpp:376-377
  - Difference: The SnapshotAsUpdate exception message leaves out the sizes that C# includes.
  - Fix: Throw std::invalid_argument("Destination span too small: " + std::to_string(dst.size()) + " < " + std::to_string(maxSize)).
- **DB-13** [minor, confirmed] C# Data/Tick.cs:499, 538 | C++ Data/Tick.hpp:367, 411
  - Difference: C++ takes dst by reference and shrinks it to the update. C# takes it by value, and its callers slice with update.SizeOf() (Server.cs:1017, InstrumentFeed.cs:215). The result is the same, but the signature and the side effect differ. C++ callers rely on the shrink (Server.hpp:1137, Client.hpp:394).
  - Fix: To mirror C#: take dst by value, and have the C++ callers slice with update.SizeOf(). Alternatively, record the by-reference shrink as an accepted idiom.
- **DB-14** [minor, confirmed] C# Data/Tick.cs:542-555 | C++ Data/Tick.hpp:415-488
  - Difference: C# Diff, DiffBids and DiffAsks are public, and Diff takes a runtime bool isAsk. C++ makes them private, with a template bool. The logic is identical.
  - Fix: Make them public. Optionally keep the template, or take a bool to mirror C#'s signature.
- **DB-15** [minor, confirmed] C# Data/Tick.cs:193 | C++ Data/Tick.hpp:502-503, 527
  - Difference: C++ adds Trade::s_deltaLevelsCapacity, a copy of SideByPrice64::Capacity guarded by a static_assert in MarketByPrice.hpp:669, and s_maxSizeOfDelta. Its callers use s_maxSizeOfDelta as a fixed stack buffer (Server.hpp:984, Client.hpp:333), where C# stackallocs trade.SizeOfDelta(). The value is the same and the members are extra.
  - Fix: Accept this as needed for the include order, or use SideByPrice64::Capacity directly once it is visible. No behaviour change is needed.
- **DB-16** [minor, confirmed] C# absent (Data/Tick.cs:137-164, 222-262, 271-333) | C++ Data/Tick.hpp:203-206, 618-621, 691-694
  - Difference: C++ adds JSON ToString to Quote, Order and MarketByOrder. In C# these structs return the type name.
  - Fix: Either drop them in C++, or add the same overrides in C#. C++ may need them for its logging.
- **DB-17** [minor, confirmed] C# Data/Tick.cs:121-122 | C++ Data/Tick.hpp:143
  - Difference: The TickHeader pad byte @3 has a different name (_reserved2 vs Reserved) and form (a byte vs a one-element array). The layout is identical, and C++ lacks the C# Why comment.
  - Fix: Rename it to _reserved2 as a plain uint8_t initialised to 0, and update NewGenericTick's designated init.
- **DB-7** [minor, confirmed] C# Data/Tick.cs:348-355 | C++ absent (Data/Tick.hpp:228-232)
  - Difference: C# MarketByPrice has a validating constructor, used in OnTrade and in the simulator. C++ has none and builds the header by aggregate assignment (MarketByPrice.hpp:584), so a bad TickType is never refused. The C# check itself has a bug: it tests MarketByPricePartialUpdate twice and never accepts MarketByPriceDelta, which C++ cannot reproduce.
  - Fix: Add a MarketByPrice(TickType, instrumentId, exchangeTimestamp, sendingTimestamp, nicTimestamp, bidsCount, asksCount) constructor that throws std::invalid_argument("Invalid mbpType: " + EnumName(mbpType)), mirroring MarketByOrder's, and use it in OnTrade. Fix the duplicated PartialUpdate in C# first: it should probably be MarketByPriceDelta.
- **DB-8** [minor, confirmed] C# Data/Tick.cs:12-19, 466-495 | C++ Data/Tick.hpp:233-261
  - Difference: MarketByPrice.ToString gives different JSON. C# prints {"Header":{...},"BidsCount":n,"AsksCount":n,"Bids":[{"Ticks":..,"Quantity":..}],"Asks":[...]}. C++ prints {"BidsAsString":"[(t, q)]","AsksAsString":"...","TickHeader":{...},"BidsCount":n,"AsksCount":n}. C++ also has no MarketByPriceDump type.
  - Fix: Add a MarketByPriceDump (Header, BidsCount, AsksCount, Bids vector, Asks vector) and make MarketByPrice::ToString serialise it, as C# does.
- **DB-9** [minor, confirmed] C# Data/Tick.cs:110 | C++ Data/Tick.hpp:120-125
  - Difference: Level.ToString differs: C# prints JSON {"Ticks":t,"Quantity":q}, while C++ prints "(t, q)". C++ MarketByPrice::ToString(span) calls it and happens to match C#'s inline formatting, but Level.ToString on its own does not match.
  - Fix: Make Level::ToString return Tools::Json::Serialize(*this). Then format "(" << Ticks << ", " << Quantity << ")" inline in MarketByPrice::ToString(span), as C# does.
- **DB-18** [comment, confirmed] C# Data/GenericTick.cs:29, 31 (GenericTickType, declared outside Tick.cs in C#) | C++ Data/Tick.hpp:109, 111
  - Difference: The GenericTickType comments for ShortSaleStatus and TickSize say different things. C++ calls TickSize 'reserved', but C# says it is written from Databento min_price_increment on each change and restated daily. The rest of the enum comment is also reworded (C# 'so a converter casts', 'moved from 200 ... before any file or live message held one'). Also, C# declares the enum in Data/GenericTick.cs while C++ declares it in Tick.hpp. The values all match.
  - Fix: Copy the C# comments for ShortSaleStatus and TickSize, and the enum header comment, verbatim into Tick.hpp:90-111.
- **DB-19** [comment, confirmed] C# Data/Tick.cs:124-126 | C++ Data/Tick.hpp:145-147
  - Difference: C++ TickHeader lacks the comments that define what each of the three timestamps means.
  - Fix: Add the three trailing comments from C#.
- **DB-20** [comment, confirmed] C# Data/Tick.cs:71, 82-88 | C++ Data/Tick.hpp:67, 77-78, 84-87
  - Difference: C++ TickType does not carry C#'s 'never edit: TickHistory will break' warning. C++ has an explanation that C# lacks: the MBO values and 20 avoid colliding with OrderType 10..16 in the audit's first-byte switch.
  - Fix: Add the 'never edit this! TickHistory will break.' warning in C++. Port the audit-collision explanation to C# Tick.cs, or drop it from C++, so both sides carry the same reasoning.

## Execution/Order.cs <-> Execution/Order.hpp

- **OR-1** [minor, confirmed] C# Execution/Order.cs:632-665, 713-756 | C++ Execution/Order.hpp:804 (absent)
  - Difference: C# has the Target record struct and PositionOrderTarget.NewTargets/NewPeggedTargets, the position-order ladder used by Algo and the widget preview, and per C# 'later the server'. C++ has neither and says why in a comment.
  - Fix: None while C++ has no algo. If the C++ server ever builds the ladder (as the C# comment anticipates), port Target and NewTargets/NewPeggedTargets verbatim.
- **OR-2** [minor, confirmed] C# Execution/Order.cs:101-108 | C++ absent
  - Difference: C# declares OrderStateDoneReason with JSON registration but never uses it; C++ does not have it.
  - Fix: Nothing to port. Better: propose deleting the unused C# enum.
- **OR-3** [minor, confirmed] C# Data/Series.cs:63-69 (namespace Data) | C++ Execution/Order.hpp:229-235 (namespace Execution)
  - Difference: The values are identical, but C# declares FillType in Data (Series.cs) and C++ declares it in Execution (Order.hpp).
  - Fix: Move FillType to Data (Series.hpp equivalent) as Data::FillType so it sits in the same place as in C#.
- **OR-4** [minor, confirmed] C# Execution/Order.cs:321-324 | C++ Execution/Order.hpp:360-363
  - Difference: OrderRisk's four fields are private with _camelCase names in C# but public with PascalCase names in C++. The layout (0/2/4/6, 64 bytes) and the logic are identical.
  - Fix: Make the fields private and name them _activeTargetsCount, _worstOrderQuantity, _absAckedOrderQuantity and _absOrderQuantities. Keep the offset static_asserts through a friend or offsetof-on-public-mirror, or drop that one assert.
- **OR-5** [comment, confirmed] C# Execution/Order.cs:117-128 | C++ Execution/Order.hpp:120-130
  - Difference: The C++ enum comment says 'Filled onwards is terminal'. That contradicts its own member comments: Fill (3) can be Active for a partial fill, and terminal starts at Canceled (4). C# makes no such claim.
  - Fix: Use C#'s header comment: '// why are we pushing a new orderstate?'. Drop 'Filled onwards is terminal'.
- **OR-6** [comment, confirmed] C# Execution/Order.cs:824 | C++ Execution/Order.hpp:941-963
  - Difference: The C# comment is stale: C++ has ported P67 (AlgoStatus::Stopped, and EnumJsonConverter reads 'Paused'), so the C++ server no longer writes 'Paused'.
  - Fix: Nothing in C++. The C# comment should drop 'and the C++ server until it ports P67'.

## Execution/OrderIdAllocator.cs <-> Execution/OrderIdAllocator.hpp

- **OI-2** [minor, confirmed] C# Execution/OrderIdAllocator.cs:103-119 | C++ Execution/OrderIdAllocator.hpp:89-108
  - Difference: The message text matches, but C#'s ArgumentOutOfRangeException(paramName, message) produces a Message ending in " (Parameter 'instrumentId')" (likewise clientId and strategyId). The C++ what() lacks that suffix, so logged text differs. ServerStrategyId is also declared before MaxClientId in C++ but after MaxInstrumentId in C#.
  - Fix: Append " (Parameter 'instrumentId')" (or 'clientId' / 'strategyId') to the three C++ messages if the logged text must match. Move ServerStrategyId below MaxInstrumentId.
- **OI-1** [comment, confirmed] C# Execution/OrderIdAllocator.cs:28 | C++ Execution/OrderIdAllocator.hpp:36-41
  - Difference: The value is the same but the reasons differ. C# says it is reserved as CME iLink 3's mass-cancel OrderRequestId sentinel (see Spec.md); C++ gives a generic 'names no instrument' rationale that does not mention CME's mass cancel.
  - Fix: Replace the C++ comment with C#'s one-liner: '// 16 383, reserved: CME iLink 3's mass-cancel OrderRequestId sentinel (see Spec.md)'.

## Execution/RateLimit.cs <-> Execution/RateLimit.hpp

- **RL-1** [minor, confirmed] C# Execution/RateLimit.cs:10-21; Data/InstrumentManager.cs:15-60 | C++ Execution/RateLimit.hpp:49-68
  - Difference: C# reads a SessionManager flag. The flag is false until Clock.Started runs Init, then flips at open and close by clock reminders. C++ asks Session.Contains(now) on every call. The C++ comment says this gives 'the same answer at every call'. That is not true before the clock starts, where C# gives false (every message weighted Ã—0.1) and C++ may give true. It can also differ at the exact open/close instant, before the reminder fires. The member is named SessionManager in C# and RegularTradingHours in C++.
  - Fix: Either port SessionManager (Init on Clock::Started, reminders at open and close) and read its IsInSession, or return false when the clock is not running, to match C#. Correct the 'same answer at every call' comment.
- **RL-2** [minor, confirmed] C# Execution/RateLimit.cs:101-102, 135-142 | C++ absent
  - Difference: C# has MessageEfficiency.GetMEPWarningRatio and MessageEfficiencyTier.GetWarningRatio (display: how near an MEP breach, Infinity when Benchmark <= 0 once applied). C++ has neither. They are display-only today.
  - Fix: Port both verbatim if any C++ consumer (e.g. a CME display or alert) needs them; otherwise record the omission.
- **RL-3** [minor, confirmed] C# Execution/RateLimit.cs:159-178 | C++ Execution/RateLimit.hpp:211-242
  - Difference: C# builds a RateLimit through its primary constructor (Duration, Limit) and gets RateLimitId -1. Only the parameterless new RateLimit() and JSON reads get 0. C++ has no two-argument constructor; any brace-init that leaves the id out gives 0. C++ also lacks the record struct's value equality (==, !=, Equals). Today GetMax/MinLimits set the id explicitly, so nothing differs yet.
  - Fix: Add `RateLimit(Tools::Duration duration, int32_t limit) : Duration(duration), Limit(limit), RateLimitId(-1) {}` next to the defaulted constructor. Add `bool operator==(const RateLimit&) const = default;`.
- **RL-4** [minor, confirmed] C# Execution/RateLimit.cs:212 | C++ Execution/RateLimit.hpp:269-274
  - Difference: BucketNanoseconds is private in C# and public in C++.
  - Fix: Move BucketNanoseconds into the private section beside Advance.

## Latency

- **LAT-1** [minor, confirmed] C# absent | C++ Tools/Latency.hpp:103-111,149-168
  - Difference: C++ has a static Record/Flush that sends one pre-measured duration straight to OnFlush. C# has no such member, and no C++ caller uses it.
  - Fix: Delete Record and Flush, or port them to C# if a caller is planned.
- **LAT-2** [minor, partly] C# Tools/Latency.cs:7-76 | C++ Tools/Latency.hpp:42-43
  - Difference: This is part of the known ClientCallStack/ServerCallStack vs CallId item, but it adds a detail: two ServerCallStack names share value 12, so their records cannot be told apart, and the later values are shifted.
  - Fix: Resolve it together with the known CallId alignment: move to C#'s CallId with distinct explicit values.
  - Verifier: The detail is real: ExchangeToNicMBP and ExchangeToNicOrderState are both 12 (C++ :42-43). It sits inside the known open item 'ClientCallStack/ServerCallStack vs CallId' and should be fixed with it, not reported as a separate finding.

## LetterBox.cs <-> LetterBox.hpp

- **S-LB-1** [minor, confirmed] C# Socket/LetterBox.cs:76-77, 83, 89, 98, 129-130, 159 | C++ Socket/LetterBox.hpp:104-105, 111, 117, 127, 158-161, 183
  - Difference: C++ messages leave out the box name for disposed boxes. The read-only text differs between methods and from C#, and GetRef throws invalid_argument where TryStore throws runtime_error.
  - Fix: Use "LetterBox '" + Name + "' is ReadOnly." in both GetRef and TryStore, with one exception type, and put Name in the disposed messages.
- **S-LB-2** [minor, confirmed] C# absent | C++ Socket/LetterBox.hpp:69-82, 205-215
  - Difference: C++ adds a move constructor and move assignment. The move assignment only disposes the target and takes nothing from the source, so after a = std::move(b), a is disposed and b still owns the mapping.
  - Fix: Delete the move assignment (= delete), as the comment already says it cannot keep strict semantics. Keep the move constructor only if a caller needs it.

## LowLatency

- **LL-1** [major, confirmed] C# Tools/LowLatency.cs:212-240,255-281,283-303 | C++ Tools/LowLatency.hpp:103-106,139-142,204-207,215-218
  - Difference: C# treats affinity and priority failures as warnings: it prints them (the SCHED_FIFO text adds 'Ensure you are running as root or have CAP_SYS_NICE.') and the thread runs on, and SetThreadPriorityNormal ignores its result entirely. C++ throws. A C++ process without CAP_SYS_NICE, or with a refused affinity, fails out of PinCurrentThreadToCore. Inside StartBackgroundThread's lambda the throw happens before set_value, so std::terminate kills the process, where the C# process keeps running.
  - Fix: Wrap the affinity and priority calls as C# does: print 'LowLatency::ApplyAffinityMask(<mask>) Failed to set thread affinity\n<reason>' and 'LowLatency::SetThreadPriorityCritical() Failed to set thread priority to critical\n<reason>' and return. In SetThreadPriorityNormal, ignore the result.
- **LL-2** [minor, confirmed] C# Tools/LowLatency.cs:171-189 | C++ Tools/LowLatency.hpp:87-100
  - Difference: C# rejects any core outside 0..CoreCount-1 with 'Invalid core index: N'. C++ passes it straight to CPU_SET, which is undefined for a negative core and silently ignored past CPU_SETSIZE. The empty-list messages also differ.
  - Fix: Before CPU_SET, check core < 0 || core >= CoreCount and throw std::out_of_range("Invalid core index: N"). Use the C# empty-list text.
- **LL-3** [minor, confirmed] C# Tools/LowLatency.cs:13,51-59,111-134,242-253 | C++ Tools/LowLatency.hpp:61,127,155-196,221-237
  - Difference: The core list is HouseKeepingCores in C# and BackgroundCores in C++. RaiseTimerResolution (a no-op on Linux) and the unused DecodeMask are C#-only. CurrentCoreId, GetCoresSharingLastLevelCache, GetCurrentCoreId and GetCurrentThreadName (used by Logger) are C++-only. C# marks the thread IsBackground, so it never holds the process open. C++ returns a joinable std::thread that its owner must join or detach.
  - Fix: Rename BackgroundCores to HouseKeepingCores. Record the C++-only helpers and the background-thread lifetime rule in the handoff document.
- **LL-4** [comment, confirmed] C# Tools/LowLatency.cs:113,129-131 | C++ Tools/LowLatency.hpp:67-69,82
  - Difference: C# no longer uses ManualResetEventSlim: it spins on a volatile flag with Thread.Yield, and a Why comment explains the choice. The C++ comment still names ManualResetEventSlim. The C++ promise/future wait itself is fine, since C++ has no STA GUI.
  - Fix: Change the comment to say the starter waits until the new thread has pinned itself. Optionally note that C# spins because of an STA GUI that C++ does not have.

## Memory

- **MEM-1** [minor, confirmed] C# Tools/Memory.cs:116,143-145,151,183,455-461 | C++ Tools/Memory.hpp:85,96,117,358-367
  - Difference: C# region lengths are 64-bit and the page-align guard allows up to long.MaxValue minus the alignment. It also has a long GetAlignedLength overload. C++ uses int32 throughout and throws for lengths above INT32_MAX minus the alignment. The results differ only for regions of 2 GiB or more.
  - Fix: Make Memory::Length, the factory parameters and AlignLength int64_t. Add the int64 GetAlignedLength overload with the C# bound (INT64_MAX - alignment). Alternatively, record in Spec.md that C++ regions are capped below 2 GiB.
- **MEM-2** [minor, confirmed] C# Tools/Memory.cs:185-187,205,207-208 | C++ Tools/Memory.hpp:119-128
  - Difference: C# validates the name (reserved Lock_ prefix) first, then mlocks, then aligns the length. C++ mlocks and aligns first, then validates the name. Given both a bad name and a bad length, the two sides throw different exceptions, and C++ runs mlockall before refusing a bad name.
  - Fix: Move Sanitize and the LockInfix check to the top of CreateOrOpenShared, before MLock() and AlignLength, as C# does.
- **MEM-3** [minor, confirmed] C# Tools/Memory.cs:480-482 | C++ Tools/Memory.hpp:316-317
  - Difference: C# prints 'Tools.Memory: mlockall success.' the first time mlockall succeeds, and its failure text includes 'Check ulimits.'. C++ prints nothing on success, and its failure text is 'mlockall failed: <strerror>'.
  - Fix: After mlockall succeeds, print 'Tools.Memory: mlockall success.'. On failure, throw 'mlockall failed (errno=N). Check ulimits.'.
- **MEM-4** [minor, confirmed] C# Tools/Memory.cs:75,80,165,459 | C++ Tools/Memory.hpp:107,365,414,422
  - Difference: The exception texts differ: the C++ mmap error leaves out the region size, MutexFLock words its messages differently, and the AlignLength message differs. The open/lock failure conditions themselves are the same.
  - Fix: Use the C# wording: name the path and errno, and give the region size in the CreateAnonymous mmap failure.
- **MEM-5** [minor, confirmed] C# Tools/Memory.cs:126-131,189-203,332 | C++ absent
  - Difference: C# has an in-process mode, used by the phone, in which a named region is a zeroed block in this process looked up by name and never freed. C++ has no such mode.
  - Fix: None is needed while no C++ process runs mirror and GUI in one process. Record it in the handoff document as a C#-only mode.
- **MEM-6** [minor, partly] C# Tools/Memory.cs:399-417 | C++ Tools/Memory.hpp:374-403
  - Difference: C# sweeps regular files only. C++ visits every directory entry, including subdirectories, sockets and symlinks named HFT_*. For each one it takes a MutexFLock, which creates /dev/shm/HFT_Lock_<name>, and attempts open(O_RDWR).
  - Fix: Skip any entry that is not a regular file, for example with d_type == DT_REG, or with fstatat/S_ISREG when d_type is DT_UNKNOWN.
  - Verifier: C# :404 Directory.EnumerateFiles skips only directories: on Linux it still returns sockets, FIFOs and symlinks. So the real difference is that C++ :382-401 also visits subdirectories named HFT_* (it does skip . and ..). For a directory, C++ creates /dev/shm/HFT_Lock_<name> through MutexFLock, and then open(O_RDWR) fails with EISDIR. Matching C# means skipping directories only (d_type == DT_DIR, or S_ISDIR), not keeping regular files only.
- **MEM-7** [minor, confirmed] C# Tools/Memory.cs:17,109-113,123,426,455 | C++ Tools/Memory.hpp:30,65-70,83,327,358
  - Difference: Names, visibility and order differ. MutexFLock has a capital L, AlignLength corresponds to AlignLengthForPage, TryUnlinkIfOrphan is public in C++ and private in C#, the fd is a public field where C# has a private FileStream, and the constants are in a different order.
  - Fix: Rename to MutexFlock and AlignLengthForPage, make TryUnlinkIfOrphan private, make the descriptor a private _backingFileDescriptor, and order the constants as in C#.

## Protocol.cs <-> Protocol.hpp

- **S-PROTO-1** [minor, confirmed] C# Socket/Protocol.cs:27-28 | C++ Socket/Protocol.hpp:28 (absent)
  - Difference: C# Protocol defines CacheLine and InProcessSocket uses it. C++ Protocol has no CacheLine and points straight at Tools::Memory::CacheLine. The value is 64 on both sides.
  - Fix: Add static constexpr int32_t CacheLine = 64; (or = Tools::Memory::CacheLine) and set HeaderLength = CacheLine, ready for the P87 port.
- **S-PROTO-2** [minor, confirmed] C# Socket/Protocol.cs:192 | C++ Socket/Protocol.hpp:185
  - Difference: The C++ message leaves out the type and both sizes.
  - Fix: "Size mismatch: " + type name + " (" + std::to_string(sizeOfT) + "b) > data (" + std::to_string(srcObjLen) + "b)."
- **S-PROTO-3** [minor, confirmed] C# Socket/Protocol.cs:87-97, 161 | C++ Socket/Protocol.hpp:79-89, 158
  - Difference: In C++, Stamp sits under the 'Lock primitives' header, before AcquireLock. In C# it has its own 'Frame stamp' section after ReadSequence. The RecoveryWrite local is named base in C++ and evenBase in C#.
  - Fix: Move Stamp after ReadSequence under a '-------- Frame stamp (slot path) --------' header, and rename base to evenBase.
- **S-PROTO-C1** [comment, confirmed] C# Socket/Protocol.cs:17-21, 53-54 | C++ Socket/Protocol.hpp:23, 65-66
  - Difference: C++ is missing the Protocol class summary, and the ReadRingSeq sentence explaining why srcHdr is passed by reference.
  - Fix: Copy both C# comments.
- **S-PROTO-C2** [comment, confirmed] C# Socket/Protocol.cs:145-149 | C++ Socket/Protocol.hpp:146-147
  - Difference: The C++ RecoveryWrite comment drops the caller reference and the correctness argument: the copy window is odd, and the published value is even and strictly greater.
  - Fix: Copy the full C# comment.
- **S-PROTO-C3** [comment, confirmed] C# Socket/Protocol.cs:448-452, 468-470, 484-485, 497-498, 511-513 | C++ Socket/Protocol.hpp:408, 421, 431, 439, 450-451
  - Difference: C++ SkipRing has no function comment: it does not say the walk never writes, why it exists, or that writers resume sequence space. Its step comments drop the crash-recovery hang reason, the torn-header bound and the termination argument. GetReadStatus drops why disagreement between probe and read is permanent.
  - Fix: Copy the C# SkipRing summary, the step 2, 4 and 5 rationale, and the full GetReadStatus comment.

## Provider/AlertManager.cs <-> Provider/AlertManager.hpp

- **A1** [minor, confirmed] C# AlertManager.cs:83-85, 132-142 | C++ AlertManager.hpp:147-150, 159-173, 368-383
  - Difference: The exception alert text differs. C# writes '<Type>: <message>' plus the stack trace (and inner exceptions). C++ writes '<file>:<line> in <function>\n<Type>: <what>' plus 'Caused by:' lines, with no stack trace. Also, when OnException is not called from inside the catch handler, C++ formats the text on the caller's thread, which allocates there. C# always formats on the alert thread. The missing stack trace is forced by the language. The caller-thread formatting goes against the rule C# states in its comment.
  - Fix: Keep it if the text format is accepted, but record the format difference in the handoff. For the caller-thread case, capture the exception as std::make_exception_ptr of a copy (or require callers to be inside the handler), so formatting always happens on the alert thread.
- **A2** [minor, confirmed] C# AlertManager.cs:31-33, 43 | C++ AlertManager.hpp:87-97
  - Difference: Alert.ToString differs from C# in two cases. For an Exception alert C# omits Message (it is null) and writes the Exception object under "Object". C++ writes "Message":"" and no Object. For a message-only alert with an empty Message, C++ writes "Message":"" where C# would have "" or null depending on the caller.
  - Fix: Wrap Message in Tools::OmitEmpty as Symbol is. If any reader depends on "Object" for exception alerts, write the rendered text there.
- **A3** [minor, confirmed] C# AlertManager.cs:158-175 | C++ AlertManager.hpp:458-472
  - Difference: C# catches every exception per alert and again around the loop. C++ catches only std::exception. A non-std throw (for example one rethrown from a foreign library) escapes the thread function and calls std::terminate, which kills the trading process. In C# the thread survives.
  - Fix: Add catch (...) at both levels, printing 'unknown exception', as RiskLayer::ValidateOrder already does.
- **A4** [minor, confirmed] C# AlertManager.cs:200-212 | C++ AlertManager.hpp:398-423, 337-352
  - Difference: When the 5-second join times out, C# disposes the logger at once and the stuck thread's next write fails. C++ detaches the thread and leaves the logger open until that thread finishes. The C++ comment explains why (memory safety), but the logger's connection can outlive Dispose.
  - Fix: No change needed if the C++ comment's reason is accepted. Record it as an accepted divergence in the handoff.

## Provider/Allocate.cs <-> Provider/Allocate.hpp

- **ALL-1** [minor, confirmed] C# Provider/Allocate.cs:112-118 (ControlRiskLimit.NewRiskLimitRequest), 149 (RiskLimitRequest.NewAnswer) | C++ absent (Allocate.hpp:139-177, 192-216)
  - Difference: C++ lacks both builders. In C# they are used only by the GUI side, not by Provider/Server.cs.
  - Fix: Add NewRiskLimitRequest (ClientId, StrategyId, State=Requested, RiskLimit=NewRiskLimit()) and NewAnswer (a copy with State and ClientId replaced), or record them as GUI-only.
- **ALL-2** [minor, confirmed] C# Provider/Allocate.cs:75-88 | C++ Provider/Allocate.hpp:125-133
  - Difference: ControlAlgoStatus has no ToString or glaze metadata in C++, so it cannot be JSON-serialised (e.g. for logs or the audit). Its siblings can.
  - Fix: Add ToString() and a glaze object (Header, ClientId, StrategyId, InstrumentId, AlgoStatus).
- **ALL-3** [minor, confirmed] C# Provider/Allocate.cs:209-215 (CalendarHeader before ServerHeader, no [RegisterJson]) | C++ Provider/Allocate.hpp:365-378 (after ServerHeader, with glaze)
  - Difference: CalendarHeader is declared after ServerHeader in C++ and before it in C#. C++ also adds JSON metadata that C# does not register.
  - Fix: Move CalendarHeader above ServerHeader. Dropping the glaze is optional.
- **ALL-4** [comment, confirmed] C# Provider/Allocate.cs:222 | C++ Provider/Allocate.hpp:311
  - Difference: C++ leaves out the note that this wire field is unused and kept only for the layout.
  - Fix: Add the C# trailing comment.

## Provider/Client.cs <-> Provider/Client.hpp

- **CL-2** [major, confirmed] C# Provider/Client.cs:321-324, 370 | C++ absent (constructor Provider/Client.hpp:103-121)
  - Difference: C# records the server's process id at connect. IsServerAlive then reports false once that server has stopped or been replaced, and Scenario.PollServerProcessId uses it to alert and end the strategy (Spec.md 'A strategy ends when its server goes'). The C++ Client has neither the field nor the property, and nothing in the C++ Strategy tree checks ServerProcessId. A C++ strategy keeps running against a dead or restarted server.
  - Fix: Add `int32_t _serverProcessId` set from ClientContext.ServerHeader().GetReadonlyRef().ServerProcessId in the constructor, and `bool IsServerAlive() const { return Tools::IsProcessAlive(_serverProcessId) && ClientContext.ServerHeader().GetReadonlyRef().ServerProcessId == _serverProcessId; }`. Wire it into the C++ Scenario's once-a-second poll as C# does.
- **CL-3** [major, confirmed] C# Provider/Client.cs:350-359 | C++ absent (Provider/Client.hpp:103-121)
  - Difference: In Simulation, C# empties an algo client's audit directory before connecting, so each simulation run starts with an empty audit. The C++ constructor never does this, so a C++ algo in Simulation appends to the previous run's audit files.
  - Fix: Before constructing _socket (do it in the member-initialiser chain or a helper called first), when Tools::Clock::Mode() == Simulation, delete every file in Provider::Context::GetAuditDirectoryPath(ClientName) if the directory exists.
- **CL-1** [minor, partly] C# Provider/Client.cs:329-331, 480-501, 503-537; Provider/InstrumentFeed.cs:1-227 | C++ Provider/Client.hpp:94-95, 123-154, 246-407
  - Difference: C# has one InstrumentFeed per process: one ring reader and one book per instrument, shared by every algo client. Each update is read and applied once, and it stamps NicTimestamp/ExchangeTimestamp on every subscribed client. Client exposes ReadExecution and RaisePositionsChanged as separate public phases so that Scenario.ReadSockets can run the feed once for all clients. C++ keeps a private ring reader and a private book (_clientBooks) in each Client and walks ClientContext.InstrumentIds(). There are no separate ReadExecution/RaisePositionsChanged, and no Subscribe/Unsubscribe. Smaller differences: C++ writes its own book under AcquireLock/ReleaseLock, where C# says 'no sequence bumps: this is the process's own book'. C++ has an extra `if (bytes.empty()) return;` guard. C++ has no Latency probe (C# ClientReadData). With one client per process the results match; with several, C++ reads and applies every ring once per client, and a tick stamps only the client that read it. HFT_cpp's report Â§25 records this as 'Not ported: Provider/InstrumentFeed.cs ... (C# only, as asked)', but it is not on the accepted list for this audit.
  - Fix: Port Provider/InstrumentFeed.cs as its own class: per-process readers and books, a subscriber list per instrument, StampClients, ReadInstrumentData capped at 64 reads, RaiseChanged, Subscribe with the drain-and-copy loop, and Unsubscribe. Split Client::ReadSocket into ReadExecution and RaisePositionsChanged as C# does, and have Client subscribe and unsubscribe through the feed. Alternatively, record the single-client simplification as accepted in the handoff.
  - Verifier: The difference is real and the reviewer describes it correctly. C# keeps one InstrumentFeed per process. Its book is the process-local Instrument.MarketByPrice, written without seqlock bumps. It stamps every subscriber, and ReadExecution and RaisePositionsChanged are separate public phases. C++ Client.hpp:94-95 and 246-407 gives each client its own reader and book. That book is the shared-memory row ClientContext.GetClientMarketByPrice64, which no C# file references any more, and C++ writes it under AcquireLock/ReleaseLock. This was not ported on purpose: the C# handoff cpp_alignment_report_2026-10-12.md:1614 says 'Do not port: the client library's side (C# Provider/InstrumentFeed.cs, Provider/Client.cs, Strategy/): one ring reader and one book per process, a client per strategy. It changes no layout, framing or enum.' So the fix is to record it as accepted in this audit, not to port InstrumentFeed. With one client per process the behaviour is the same. C++ has a leftover extra shared array (ClientMarketByPrice64). It belongs in the Context pair, but someone should check it does not feed a layout hash that a C# reader compares.
- **CL-4** [minor, confirmed] C# Provider/Client.cs:305-312, 442, 668 | C++ Provider/Client.hpp:98-101, 198-203, 426-433
  - Difference: C++ has no OrderTarget event, which C# raises after every sent target, and no Instrument event, which C# raises in OnInstrumentAllocated. C# names the position event PositionHeader; C++ calls it Position.
  - Fix: Add `std::function<void(const Execution::OrderTarget&)> OrderTarget` and invoke it at the end of the `if (sent)` block in OnOrderTarget. Add `std::function<void(Data::Instrument&)> Instrument` and invoke it in OnInstrumentAllocated. Rename Position to PositionHeader.
- **CL-5** [minor, confirmed] C# Provider/Client.cs:585-591 | C++ Provider/Client.hpp:583-588
  - Difference: C# passes every fill to its Position (Position.OnFill raises the per-position Fill event) before raising the client's Fill event. C++ never calls the position, and C++ Position has no Fill event, so a per-position fill subscriber cannot exist in C++.
  - Fix: Add a Fill callback and an OnFill(const Fill&) to Provider::Position, as in C# Position.cs:94-98. Call position.OnFill(fill) in Client::OnFill just before raising Fill.
- **CL-6** [minor, confirmed] C# Provider/Client.cs:642-643 | C++ absent
  - Difference: C# exposes whether a Create can still get one of the 64 order slots; Algo.cs:675 uses it. C++ has no such member.
  - Fix: Add `bool HasFreeOrderSlot() const { return !_isOrderActive.IsFull(); }`.
- **CL-7** [minor, confirmed] C# Provider/Client.cs:15-262, 264-291 | C++ absent (Provider/Client.hpp:26 single concrete Client)
  - Difference: C# has an abstract Client with two subclasses. ManualClient brings the GUI Open/name parsing, the write queue, the Control*/RiskLimitRequest/PositionOrderTarget senders, the algo-order amend refusal, s_foreignCancelSeqJump on foreign cancels and the foreign-row Send. AlgoClient brings StrategyId() == ClientId. C++ folds AlgoClient into Client and has no ManualClient; C++'s own report says IsGuiName lives on Server for this reason. StrategyId() is a hard-coded ClientId in C++ Create.
  - Fix: None needed while C++ has no GUI client. Record the omission in the handoff as accepted.
- **CL-8** [minor, confirmed] C# Provider/Client.cs:515-525 | C++ Provider/Client.hpp:135-139
  - Difference: C# times each execution-channel read with an active (not commented-out) Latency probe and cancels the sample on an empty read. C++ has no probe. The ClientCallStack/CallId enum naming is a known open item, but the missing probe call is separate.
  - Fix: Wrap the C++ TryRead in the C++ Latency probe for ClientReadExecution and cancel it on a non-New read, as C# does.
- **CL-10** [comment, confirmed] C# Provider/Client.cs:365-366 | C++ Provider/Client.hpp:71-72
  - Difference: The two comments give different consequences for the same unclosed socket: C# says the retry hangs, C++ says it is refused AlreadyConnected. At least one is stale.
  - Fix: Use C#'s statement (hangs), or check which is true and change both sides together.
- **CL-11** [comment, confirmed] C# Provider/Client.cs:384-392 (no comment) | C++ Provider/Client.hpp:51-52
  - Difference: The C++ comment is stale. The client never uses ReadAdmin for an AllocateClient handshake (Connect is in the socket). It also omits the AllocatePosition echo, which GetPosition (C++ :228) waits for through ReadAdmin.
  - Fix: Change it to: 'Blocking read of the admin channel until a message arrives: the AllocateInstrument reply and the AllocatePosition echo.'
- **CL-9** [comment, confirmed] C# Provider/Client.cs:332-333 | C++ Provider/Client.hpp:44-45
  - Difference: In C++ the _positionIds comment is attached to the _cmeGetWeightedMessage line, so it describes the wrong member.
  - Fix: Move the comment onto `Tools::Bitset64 _positionIds;` and use C#'s wording ('the positions GetPosition has set up in this process; a position id is its instrument's id').

## Provider/Context.cs <-> Provider/Context.hpp

- **CTX-2** [major, confirmed] C# Provider/Context.cs:1584-1593 (GetInstrumentHeaderIdBySymbol), 1574-1580 (GetSymbolStrings), 1603-1614 (NewSymbolStrings) | C++ Provider/Context.hpp:844-853
  - Difference: C# looks up each header's symbol through the cached GetSymbolStrings. That path reads the row with the seqlocked Read() and turns any exception (an unwritten row, or a type with no Symbology) into "?", so the search always finishes and returns -1 when nothing matches. C++ calls Symbology() on an unsynchronised GetReadonlyRef with no catch: a header of an unhandled InstrumentType throws std::invalid_argument out of Server::LoadPositions. C# also caches the strings per header id; C++ rebuilds them on every call.
  - Fix: Wrap the per-header symbol lookup so that a failure reads as "?" (the same as C#'s s_unknownSymbolStrings) and the loop goes on. Read the header with Read() as C# does. Optionally add the same per-header-id cache.
- **CTX-1** [minor, partly] C# Provider/Context.cs:801-808 (CreateInstrument), 17-43 (ContextManager.InstrumentFeed), 338 (comment) | C++ Provider/Context.hpp:245-248 (_clientBooks), 759-760 (CreateInstrument), 1342-1381 (AllocateClientBooks, GetClientMarketByPrice64)
  - Difference: C# keeps one Instrument per process ("one feed per process"). A ClientContext never builds its own: it hands out ContextManager.ServerContext's Instrument, whose book is a field of that Instrument and is fed by the process's InstrumentFeed. C++ builds a new Instrument in every ClientContext, each backed by a private per-context book array (_clientBooks), and has no InstrumentFeed. Two C++ client contexts in one process therefore get separate Instrument objects and separate books, where C# gives them one shared Instrument and book.
  - Fix: Port the C# model. ContextManager should own the process's InstrumentFeed, and ClientContext::CreateInstrument should return ContextManager's ServerContext instrument. The per-instrument book should live in the Instrument (or the feed), not in per-context _clientBooks; then delete AllocateClientBooks and GetClientMarketByPrice64 so the C++ Client reads the shared feed.
  - Verifier: The difference is real. C# Context.cs:801-808 hands a ClientContext the ServerContext's Instrument, and ContextManager owns an InstrumentFeed (Context.cs:25,39). C++ Context.hpp:759-760 builds a new Instrument for each context on top of _clientBooks (ClientContext::AllocateClientBooks, GetClientMarketByPrice64), and Client.hpp and Strategy.hpp read those books. But the handoff records this as a deliberate gap. cpp_alignment_report_2026-10-12.md P55 (line 1614) says: "Do not port: the client library's side (C# Provider/InstrumentFeed.cs, Provider/Client.cs, Strategy/): one ring reader and one book per process". The C++ csharp_alignment_report_2026-10-12.md:469 says the same: "Not ported: Provider/InstrumentFeed.cs and the client library's one-feed-per-process (C# only, as asked)". No layout, framing or enum changes. A C++ process with one client behaves the same as C#. It only differs with several client contexts in one process, which C++ does not run. This is a recorded structural gap, so minor, not major. The fix proposed (port InstrumentFeed) goes against the recorded decision.
- **CTX-3** [minor, confirmed] C# Provider/Context.cs:375-396 (SharedArraysCount, _sharedArrays, NewSharedArray, GetSharedArray, GetLayoutHash) | C++ absent (arrays built directly in the initialiser list, Context.hpp:286-317)
  - Difference: C# NewSharedArray opens every array a second time with Access.Write and registers it by creation index, which feeds GetSharedArray and the FNV-1a GetLayoutHash the Mirror uses. So every C# context, including read-only ones, holds a write mapping of each region. C++ opens each array once, with the requested access only, and has no registry or layout hash.
  - Fix: If a C++ process ever needs to serve the Mirror or check layout agreement, add NewSharedArray with the write-mode registry, GetSharedArray and GetLayoutHash (same FNV-1a constants: 2166136261, *16777619, TypeSize ^ Capacity<<16). Otherwise record the gap as intentional in the handoff.
- **CTX-4** [minor, confirmed] C# Provider/Context.cs:21,25,62-78 (s_retiredContexts, InstrumentFeed, Renew, Retire); 92-94 (Dispose of retired contexts) | C++ Provider/Context.hpp:1458-1506
  - Difference: C++ ContextManager has no InstrumentFeed, no Renew or Retire, and no retired-context list. Its server-context member is called ServerContextInstance where C# uses ServerContext.
  - Fix: Add InstrumentFeed together with CTX-1. Add Renew and Retire if a C++ process can outlive a server restart. Otherwise note them as GUI/remote-only.
- **CTX-5** [minor, confirmed] C# Provider/Context.cs:106,285 (ServerStrategyName on Context), 110 (DirectoryName), 116 (settable DirectoriesRoot), 144-153 (GetMarkoutsFilePath/GetMarkoutsDirectoryPath), 528 (StrategyId), 541 (GetRiskLimitRequest(instrumentId)), 554-578 (NewPositionOrderStatusText), 655-661 (TryReadMarketByPrice64), 745-748 + 877-902 (EnumerateInstrumentHeaders/Orders/Positions/Instruments/MessageEfficiency/RateLimits/CoreGroups), 912 (ClientContext.GetMarkoutsFilePath), 1025-1031 + 1573-1614 (SymbolStrings, GetSymbolStrings, WarmSymbolStrings), 1492-1571 (PrintDebug), 1625-2064 (enumerable structs), 2066-2090 (WorkspaceContext) | C++ absent; ServerStrategyName only on ServerContext (Context.hpp:981); RootDirectoryPath is a const "/mnt/S" (Context.hpp:46)
  - Difference: Many C# members used by the GUI, Mirror and remote desk are missing in C++. ServerStrategyName exists only on ServerContext in C++ (on every Context in C#). The root directory is a constant in C++ but settable in C# (the Mirror, Workspace and Phone override it).
  - Fix: No action while no C++ process needs them. List them in the handoff as intentionally unported. Move ServerStrategyName and StrategyId onto Context if a C++ client ever needs them.
- **CTX-6** [minor, confirmed] C# Provider/Context.cs:692-701 (GetInstrumentHeaderIdByExchangeInstrumentId on Context, public), 777-798 (ThrowIfInstrumentHeaderIdOutOfRange/ThrowIfClientIdOutOfRange public) | C++ Provider/Context.hpp:831-840 (on ServerContext), 717-734 (protected)
  - Difference: C++ places GetInstrumentHeaderIdByExchangeInstrumentId on ServerContext (C# has it on Context), and makes ThrowIfInstrumentHeaderIdOutOfRange and ThrowIfClientIdOutOfRange protected (public in C#). C++ also orders members differently: GetOrderState/GetOrderTarget come after the position helpers.
  - Fix: Move GetInstrumentHeaderIdByExchangeInstrumentId to Context, make both Throw helpers public, and follow C#'s member order.
- **CTX-7** [minor, confirmed] C# Provider/Context.cs:521 | C++ Provider/Context.hpp:439
  - Difference: The base declaration names the parameter instrumentIndex; C#, and the C++ overrides, call it instrumentHeaderId.
  - Fix: Rename the parameter to instrumentHeaderId.
- **CTX-8** [minor, confirmed] C# Provider/Context.cs:418 (EnsureConnected), 787, 798, 1016, 1289 (GetType() in ArgumentOutOfRangeException), 839, 958, 1073, 1347 | C++ Provider/Context.hpp:353, 713, 724, 732, 787, 902, 1180, 1407
  - Difference: The EnsureConnected console line is worded differently: it drops "::EnsureConnected(...)", and operator<< on a path prints it in quotes. Most C++ exception messages use the raw mangled typeid(*this).name() (e.g. N8Provider13ServerContextE) where C# prints "Provider.ServerContext". GetCoreGroupId alone uses Tools::GetTypeName.
  - Fix: Print "Context::EnsureConnected(" + ServerName.string() + ") failed to connect to server " + ServerName.string() + " ... will try again." Use the demangled Tools::GetTypeName(typeid(*this)) with a "Provider." prefix in every message, as GetCoreGroupId already does.
- **CTX-9** [minor, confirmed] C# Provider/Context.cs:1113, 1123 | C++ Provider/Context.hpp:948, 960
  - Difference: std::to_string prints a double as "nan" or "0.000000", where C# prints "NaN" or "0". The operator sees different text for the same failure. ThrowIfNotPriceable also throws a NotSupportedException for an inverse perpetual in C#, but std::runtime_error in C++.
  - Fix: Format these doubles the way C# does (shortest round-trip, "NaN"), e.g. with the Tools JSON number formatter.
- **CTX-10** [comment, confirmed] C# Provider/Context.cs:1930-1931 | C++ Provider/Context.hpp:495-497
  - Difference: C++ leaves out the Why comment that explains the inFlightClientId condition, which is not obvious from the code.
  - Fix: Add the C# Why comment above isDone in EnumerateOrders.
- **CTX-11** [comment, confirmed] C# Provider/Context.cs:277-279 | C++ Provider/Context.hpp:263-264
  - Difference: C++ has the same comment twice: an older version and a newer one.
  - Fix: Delete the first (older) line.
- **CTX-12** [comment, confirmed] C# Provider/Context.cs:398 (TryGetClientId), 590 (GetRateLimit comment) | C++ Provider/Context.hpp:572-573, 588
  - Difference: In C++ the GetRateLimit comment has drifted above TryGetClientId, and GetRateLimit itself (line 588) has no comment.
  - Fix: Move the comment to GetRateLimit and use C#'s wording.
- **CTX-13** [comment, confirmed] C# Provider/Context.cs:597 | C++ Provider/Context.hpp:593
  - Difference: The C# comment is stale: no AllocateCoreGroup exists in the C# tree, and the rows are written in ServerContext's constructor from the .coregroup files. The C++ wording is the accurate one.
  - Fix: Nothing to change in C++. Fix the C# comment to match (the C# side is the one to change).
- **CTX-14** [comment, confirmed] C# Provider/Context.cs:530 | C++ Provider/Context.hpp:522
  - Difference: The two sides cite different Spec.md section names for GetRiskLimit(instrumentId); at most one of them is current.
  - Fix: Cite the same section as C# ("Two levels of risk limit").
- **CTX-15** [comment, partly] C# Provider/Context.cs:803, 338 | C++ Provider/Context.hpp:204, 245-246, 759, 1346, 1366
  - Difference: The C++ comments cite "One feed per process" and say they mirror C#, yet they describe a per-context book. C# says the opposite: one Instrument and book per process, shared by its client contexts. The C++ comments are stale against the C# model (see CTX-1).
  - Fix: Reword these comments once CTX-1 is resolved.
  - Verifier: The C++ comments (Context.hpp:204, 245-246, 759, ClientContext's AllocateClientBooks and GetClientMarketByPrice64) do not misstate C#: the C# book really is a field of the Instrument. But they cite "One feed per process" without saying that C++ deliberately keeps one book per client context instead, which is the do-not-port decision in P55. The fix is to say that, not to wait for CTX-1, which should not be ported. Comment severity.

## Provider/Position.cs <-> Provider/Position.hpp

- **POS-1** [minor, confirmed] C# Provider/Position.cs:11-18 (ActiveTarget), 217-353 (ActiveTargets, ActiveTargetsEnumerable, ActiveTargetsEnumerator.MoveNext) | C++ absent
  - Difference: C++ lacks the algo-side view of active targets: the IOC skip, the cancel/done test, the reduce-only queue-position rule, the one-load read of QuantityAhead/QuantityBehind and the in-flight seed from the book.
  - Fix: Port ActiveTarget and the enumerator, line for line, if a C++ strategy needs queue-aware targets. Otherwise record it in the handoff as not ported.
- **POS-2** [minor, confirmed] C# Provider/Position.cs:41 (AlgoStatus), 44 (CanAlgoTrade), 49-52 (s_profitSeriesName, s_positionSeriesName, ProfitSeriesName, PositionSeriesName), 94-98 (Fill event, OnFill), 31-34 (Profit.ToString, [RegisterJson]) | C++ absent; Profit at Position.hpp:15-27 has no ToString/glaze
  - Difference: These Position members are missing in C++, and Profit cannot be serialised to JSON.
  - Fix: Add them if C++ code needs them, e.g. series names for Server::NewSeries or a per-position fill callback. Otherwise list them as unported.
- **POS-3** [minor, confirmed] C# Provider/Position.cs:80 | C++ Provider/Position.hpp:76
  - Difference: In C#, the field is default(PositionHeader): all zeros, so AvgPrice is 0, AlgoStatus is 0 and the header type is 0, because default skips the field initialisers. C++ value-initialises it, which runs the default member initialisers (AvgPrice NaN, AlgoStatus Stopped, the Position header). The difference only shows if RaiseChanged runs before any ApplyPositionHeader.
  - Fix: Zero-fill it to match C# (e.g. memset, or a zeroed static), or accept this and note it.
- **POS-4** [minor, confirmed] C# Provider/Position.cs:56 (PositionHeader property), 127-133 (constructor) | C++ Provider/Position.hpp:43-46, 54; Context.hpp:1519
  - Difference: In C# the Position looks up its own header entry; in C++ the caller passes it in. C# exposes the entry as PositionHeader; C++ exposes the row as Header(). Behaviour is the same.
  - Fix: Use C#'s constructor signature and the name PositionHeader for the accessor.
- **POS-5** [minor, confirmed] C# Provider/Position.cs:144 | C++ Provider/Context.hpp:1541-1543
  - Difference: C++ has no Latency probe in Position::TryGetQuote. This ties to the known open CallId vs ClientCallStack/ServerCallStack gap in Tools/Latency.hpp.
  - Fix: Add the probe once Latency CallId is aligned.

## Provider/RiskLayer.cs <-> Provider/RiskLayer.hpp

- **R1** [minor, confirmed] C# RiskLayer.cs:82 | C++ RiskLayer.hpp:92
  - Difference: The two sides read the bound from different places: the context's InstrumentIds (on a client, its own allocation row) versus the server header. Bitset64.Length is the constant 64 in both, so the result is the same today. The C# local serverHeader in ValidateInstrument is unused.
  - Fix: Use _context.InstrumentIds().Length(), as C# does.
- **R2** [minor, confirmed] C# RiskLayer.cs:187, 322 | C++ RiskLayer.hpp:202, 333
  - Difference: ApplyWorstQuantityDelta and IsReduceOnly are private in C# and public in C++. In C++ an outside caller could change the WorkingRisk aggregates directly.
  - Fix: Make both private.
- **R3** [minor, confirmed] C# RiskLayer.cs:339-340 | C++ RiskLayer.hpp:350-351
  - Difference: C# adds a handler to a multicast event; strategies add their own (Markouts.cs:89, TemplateStrategy0/1), and Client.cs:785 removes the risk layer's. C++ assigns one std::function, so a later subscriber replaces the risk layer's handler (fills-per-session would then never reset at the close), or the risk layer replaces theirs. Nothing else in C++ assigns this callback today, so it is latent. The instructions treat C# events vs C++ callbacks as an idiom; this is flagged only because replacing a handler is not the same as adding one.
  - Fix: Make TradingStatusUpdateEvent a small multicast list, or document in the handoff that only RiskLayer may set it.
- **R4** [comment, confirmed] C# RiskLayer.cs:196 | C++ RiskLayer.hpp:211
  - Difference: The C++ comment calls the seq bumps 'plain' stores. C++ Protocol::AcquireLock/ReleaseLock (Socket/Protocol.hpp:91-101) actually use memory_order_release stores, which match C#'s 'volatile'.
  - Fix: Change the comment to 'two release stores' (or C#'s 'two volatile stores').
- **R5** [comment, confirmed] C# RiskLayer.cs:330-332, 242 | C++ RiskLayer.hpp:341-342, 255
  - Difference: C++ drops two non-obvious reasons. On OnPosition it omits that a GUI hosted in a strategy's process must not be called on its thread. On OnFill it omits that only an algo order's fills count toward the session's fills.
  - Fix: Restore both clauses from C#.
- **R6** [comment, confirmed] C# RiskLayer.cs:1 (and no END_FILE) | C++ RiskLayer.hpp:1
  - Difference: The C# file marker gives an old path and name (Execution/RiskManager.cs) and has no //END_FILE line. The C++ marker is correct. This is a C#-side fix, listed so the two stay diffable.
  - Fix: None in C++. On the C# side, change the marker to '//BEGIN_FILE HFT/Provider/RiskLayer.cs' and add '//END_FILE HFT/Provider/RiskLayer.cs'.

## Provider/Server.cs <-> Provider/Server.hpp

- **S1** [major, confirmed] C# Server.cs:60-62, 140-145, 194-200, 213-219, 1093-1095 | C++ Server.hpp:20, 60-66, 156-159, 239-252, 264-276, 1205-1225
  - Difference: PENDING (P87, being ported), reported once. C# replaced the ByteQueue injection queue with one InProcessSocket<OrderTarget> per execution CoreGroup. C# has no producer spinlock, the capacity is serverHeader.OrdersCapacity, Write waits when the socket is full, the drain is TryRead(out OrderTarget), and Dispose frees the sockets after the server socket. C++ still has _sendToExchangeLocks with a ByteQueue sized SmallPageLength, a TryEnqueue/_mm_pause/Commit loop, a TryPeek/Dequeue drain, and no dispose step for the queues. The C++ comments for this path also still say 'hub + listen-thread cancels' and 'hub cancels + RX replays'. C# says the producer is the listen thread's close-out cancels only, and there is no RX thread.
  - Fix: Land P87. Port InProcessSocket and use it for _orderTargetSockets: capacity OrdersCapacity, name '<server>.OrderTargets<cg>', and delete _sendToExchangeLocks and the ByteQueue include. EnqueueOrderTarget becomes socket.Write(orderTarget). The ReadExecution drain becomes while (socket && socket->TryRead(orderTarget)) SendServerOrderTarget(orderTarget). Dispose frees the sockets right after the instrument data. Copy C#'s comments, which drop the 'hub' and 'RX replays' wording.
- **S2** [minor, confirmed] C# Server.cs:688, 714, 799, 811, 1142, 1192, 1230 | C++ Server.hpp:784, 812, 906, 920, 1265, 1330, 1437
  - Difference: Seven messages (exceptions and the LoadInstruments console line) begin 'Server::' in C++ where C# writes 'Server.'. Other messages in the same file use 'Server.' in both: LoadClients, OnTickSizeUpdate and C++ GetServerName. C#'s ArgumentOutOfRangeException also appends ' (Parameter 'x')', which C++'s out_of_range does not.
  - Fix: Use the 'Server.<Method>:' prefix C# uses in all seven messages.
- **S3** [minor, confirmed] C# Server.cs:382, 445, 480, 499, 546, 549, 584, 971, 983 | C++ Server.hpp:415-420, 483, 518, 537, 585, 591, 669, 1068-1083
  - Difference: These nine members are private in C# and public in C++: WriteToRecord, WriteTransferFill, CancelAlgoOrders, SendServerOrderTarget, IsClientReady, IsClientDrained, WriteOrderState, EndMessageEfficiencyDay and PostMessageEfficiencies. Any caller can then bypass the single-owner rules, for example sending a server order target from another thread or posting message efficiencies twice.
  - Fix: Move these nine members under private:, as in C#.
- **S4** [minor, confirmed] C# Server.cs:167-185, 295-324, 884-900 | C++ Server.hpp:601-635, 1096-1113, 1462-1492
  - Difference: The member order differs from C#, which makes a line-by-line diff harder. The sub-directory list is a static named SubDirectories in C++ and an instance field named _subDirectories in C#. C++ also puts the calendar check into a helper, ThrowIfCalendarRequiredAndNotRunning, which C# does inline in the constructor. That split is forced by the constructor's initializer list.
  - Fix: Reorder to C#'s order: InitDirectories after the ctor, ReadAdmin after ReadExecution, and OpenInstrumentData/WriteToInstrumentData after OnTrade.
- **S5** [minor, confirmed] C# Server.cs:1176 (calls ManualClient.IsGuiName, defined in Client.cs:87-99) | C++ Server.hpp:1334-1382
  - Difference: C++ defines IsGuiName, GetGuiSuffixIndex and a .NET int.TryParse emulation as public statics on Server. In C# they belong to ManualClient (GetGuiSuffixIndex is private there), and TryParseRemoteGuiName shares them. The logic matches C#: the whole '_GUI' must lie before nameEnd, the index must be > 0, and white space, sign and trailing NULs are allowed. The owner is wrong, and these are three extra public members on Server.
  - Fix: Move IsGuiName/GetGuiSuffixIndex (private) and the parse helper onto the C++ client type that mirrors ManualClient, or onto Tools, and call it from LoadPositions as C# does.
- **S6** [minor, confirmed] C# Server.cs:1173-1178 | C++ Server.hpp:1301-1308
  - Difference: C# compares the strings ordinally. C++ compares std::filesystem::path values, which compare component by component, so 'a//b' equals 'a/b' and separator differences are normalised. C# also requires the Positions entry to be a directory (Directory.Exists), while C++ exists() is also true for a file named 'Positions', and GetPositionFilePaths then throws on it. C++ also skips non-directory entries explicitly, which matches EnumerateDirectories.
  - Fix: Compare clientName.string() != _serverContext.ServerStrategyName.string() and use std::filesystem::is_directory(positionsDirectoryPath).
- **S7** [minor, partly] C# Server.cs:1214-1219 | C++ Server.hpp:1415-1425
  - Difference: When a position line has "ServerName": null, C#'s GetString() returns null, which becomes "" (the line names no server and is skipped). C++ glaze fails to read null into std::string and throws, so LoadPositions aborts. Duplicate keys also resolve differently: JsonDocument's GetProperty takes the last, glaze overwrites in order. B11 covers this only for StringN; this field is a plain std::string.
  - Fix: Read ServerName as std::optional<std::string> (or glz::raw) and return "" when it is null or absent.
  - Verifier: The null case is real. C# GetString() on a JSON null returns null, which becomes "" (Server.cs:1218). Glaze reading null into std::string fails, and C++ throws at 1422-1423. The duplicate-key claim is wrong: JsonElement.GetProperty matches the last definition of a repeated property, and glaze overwrites in order, so last wins on both sides. Logging never writes a null ServerName today, so this is latent.
- **S8** [minor, confirmed] C# Server.cs:1114, 1135 | C++ Server.hpp:1236, 1258
  - Difference: C#'s IsNullOrWhiteSpace also skips lines made only of \v, \f or Unicode white space (for example U+00A0). C++ tries to deserialize such a line and throws, which stops LoadClients/LoadInstruments at startup.
  - Fix: Use the same white-space set as .NET char.IsWhiteSpace, at least " \t\n\v\f\r", through a shared Tools::IsNullOrWhiteSpace helper.
- **S9** [minor, confirmed] C# Server.cs:235-277, 309, 315 | C++ Server.hpp:293-335, 616, 622
  - Difference: C#'s MemoryMarshal.AsRef/Read throw ArgumentOutOfRangeException when the message is shorter than the struct. The caller turns that into an alert, and the bad message is not acted on. C++ reinterprets without a length check, so a short message is read past its end and acted on with garbage fields: an order target, a risk limit or a transfer.
  - Fix: Before each reinterpret_cast, check rdst.size() >= sizeof(T) and throw std::out_of_range as C# does. A shared AsRef<T>(span) helper would do this check once.
- **S10** [comment, confirmed] C# Server.cs:741 | C++ Server.hpp:841-843
  - Difference: The C++ comment is stale and contradicts its own code. The ServerStrategy now has a Detached socket (ctor, Server.hpp:203-206) and gets the admin reply (OnAllocateInstrument, Server.hpp:802, 'WriteToAdmin(ServerStrategyId, ...)'). C# dropped these sentences.
  - Fix: Replace it with C#'s one line: 'Strategy 0 is the ServerStrategy: it holds the union of every client's allocations (see Spec.md).'
- **S11** [comment, confirmed] C# Server.cs:788-793, 829-832 | C++ Server.hpp:894-899, 939
  - Difference: The two OnFill comments describe the fills span differently. C# says a spread's span holds one fill per leg only. C++ says fills[0] is the spread's own fill, followed by the legs. C++ also lacks C#'s note on where the risk release happens, the requirement that legs share the order's CoreGroup thread, and the 'A leg fill IS an outright fill ...' step comment before the position loop. C++ moved that text to RiskLayer::OnFill.
  - Fix: Use C#'s OnFill comments. If the CME adapter really sends a spread-level fill first, raise it on the C# side (Spec.md) so both comments state the same contract.
- **S12** [comment, confirmed] C# Server.cs:1259-1261 | C++ Server.hpp:1504 (absent)
  - Difference: C++ is missing the comment on OnClientClosed. It explains a non-obvious decision: the close is handled on the listen thread, exactly once per close, and that is why the cross-segment close-out lives here.
  - Fix: Add C#'s comment above OnClientClosed.
- **S13** [comment, confirmed] C# Server.cs:15-34, 202-207 | C++ Server.hpp:37 (absent), 254-258
  - Difference: C++ is missing C#'s class-level comment on the threading model: Server owns no latency, ServerSimulator wraps it, and in realtime one CoreGroup loop runs ReadFromIlink then ReadFromClients with no RX thread. The C++ ReadExecution comment describes a busy-poll thread that runs only this method and omits that the same thread applies exchange fills, states and rejects ('every row the segment owns has exactly one writer'). The 'RX replays' wording covered in S1 is also stale under this model.
  - Fix: Add a class comment on the threading model, minus the C#-only 'Divergences from the C++' list, and use C#'s ReadExecution comment.

## SeqLock

- **SEQ-1** [minor, confirmed] C# Tools/SeqLock.cs:94-110,128-157,176-185 | C++ Tools/SeqLock.hpp:87-116,133-141,145-166,182-187
  - Difference: In C#, the single writer's static and instance methods are BeginWrite/EndWrite, and the multi writer's instance methods are BeginWrite/EndWrite over static AcquireLock/ReleaseLock. C++ names all of them AcquireLock/ReleaseLock, drops ISeqLockWriter, and adds the SeqLockStrategy concept, RAIILock<T> and SeqPtr(), none of which exist in C#.
  - Fix: Rename SingleSeqLockWriter::AcquireLock/ReleaseLock to BeginWrite/EndWrite and the multi writer's instance methods to BeginWrite/EndWrite. Alternatively, record the C++-only RAIILock/concept in the handoff document.
- **SEQ-2** [minor, confirmed] C# Tools/SeqLock.cs:45,55-61,83-88 | C++ absent (SeqLock.hpp:28-81)
  - Difference: C++ SeqLockReader has no Validate(before, after) overload taking two values, and no CurrentEven, which reads the sequence and masks off the low bit.
  - Fix: Add Validate(uint64_t, uint64_t) and CurrentEven (reference and pointer forms) if any ported caller needs them. Otherwise list them as C#-only.
- **SEQ-3** [minor, confirmed] C# Tools/SeqLock.cs:193-202 | C++ Tools/SeqLock.hpp:196-220
  - Difference: C# pauses after every failed attempt, including a lost CAS on an even value, and re-reads with a volatile load. C++ retries a lost CAS at once with no pause and pauses only while the value is odd. Contended CAS traffic therefore differs.
  - Fix: Pause after a failed compare_exchange as well, so that every failed iteration pauses, matching C#.
- **SEQ-4** [minor, confirmed] C# Tools/SeqLock.cs:117,165 | C++ Tools/SeqLock.hpp:125,179
  - Difference: C++ aligns the writer object's sequence to 64 bytes, making the object 64 bytes. C# keeps a plain 8-byte field. These are in-process objects, not shared rows.
  - Fix: Drop alignas(64) to mirror C#, or add the same padding to C# and record why.

## Session

- **SES-1** [major, confirmed] C# Tools/Session.cs:53-60 | C++ Tools/Session.hpp:21-25
  - Difference: C++ Session::CME() leaves Open=0, Close=0 and DoesCloseForWeekend=false, where C# has 17:00, 16:00 and true. Session::CME().Contains(t) therefore gives a different answer from C#. Today C++ uses only CME().TimeZone/ConvertToLocal (Context.hpp:1228, Server.hpp:1075, RateLimit.hpp:54), so the error is latent.
  - Fix: Construct s_cme with TimeSpan::FromHours(17), TimeSpan::FromHours(16) and true, as C# does.
- **SES-2** [minor, confirmed] C# Tools/Session.cs:11-29,29-142,153-156,214-249,258-352 | C++ absent (Session.hpp:11-12 documents the subset)
  - Difference: C++ ports only the CME time zone, ConvertToLocal and Contains, with the private next-open/close helpers. Every other session, the public time queries and JSON are C#-only. The member order also differs: C# puts DoesCloseForWeekend first. The header comment documents the subset.
  - Fix: None required while unused. Keep the header comment, and port members when a C++ caller needs them.

## SharedArray.cs <-> SharedArray.hpp

- **S-SA-1** [minor, confirmed] C# Socket/SharedArray.cs:95-113 | C++ absent (would sit near Socket/SharedArray.hpp:96)
  - Difference: C++ SharedArrayEntry lacks TryCopy, the no-wait copy that refuses a row being written so a dead writer cannot hang the reader. C# uses it in Algo.Target, Context.NewPositionOrderStatusText and Calendar. None of these is ported to C++ yet, so nothing in C++ calls it today. C++ code reading rows another process writes uses GetReadonlyRef or Read, the latter spinning on an odd sequence.
  - Fix: Add bool TryCopy(T& value) const: seq = GetSeq(); return false if seq == 0 or odd; memcpy sizeof(T) from GetPtr(); std::atomic_thread_fence(std::memory_order_acquire); return GetSeq() == seq.
- **S-SA-2** [minor, confirmed] C# Socket/SharedArray.cs:84-93, 115-121, 187-209, 289-322 | C++ absent
  - Difference: C++ has no non-generic SharedArray base, no byte-level SharedArrayEntry TryRead and Read over a span, and no byte-level SharedArray<T> overrides (TryRead, Read, TryCopy, Write, RecoveryWrite, Clear, IsEmpty, GetSeq by index, AsValue). In C# these serve the Mirror (Local and Remote), Calendar rings and Context layout hashing, none of which exist in C++.
  - Fix: No change needed while those components are C#-only. Record the gap in the handoff as intentional, so a later port of Mirror or Calendar adds them with the same semantics. In particular, Clear writes sequence 0 before zeroing the bytes and keeps the frame.
- **S-SA-3** [minor, confirmed] C# Socket/SharedArray.cs:45, 236, 242 | C++ Socket/SharedArray.hpp:46, 172, 180
  - Difference: The C++ messages leave out the types, the array name and the total length.
  - Fix: Include the array name and total length in the overflow message ("SharedArray(" + name + "): total length " + std::to_string(total) + " exceeds int.MaxValue, the limit shared with C#."), and the type names in the cast message.

## SharedMemory.cs <-> SharedMemory.hpp

- **S-SM-1** [minor, confirmed] C# Socket/SharedMemory.cs:14, 56, 65-70 | C++ Socket/SharedMemory.hpp:18, 54, 73-79
  - Difference: Lengths and offsets are long in C# and int32 in C++. C++ does not reject negatives: offset=-64, length=64 wraps to 0 in size_t, passes the check, and returns _memory.Ptr - 64. C# throws. The C++ message also leaves out offset, length and region.
  - Fix: Add 'offset < 0 || length < 0 ||' before the size_t sum, and use the C# message with the three values.
- **S-SM-2** [minor, confirmed] C# Socket/SharedMemory.cs:47-49 | C++ absent
  - Difference: C# SharedMemory forwards HugePageLength and SmallPageLength; C++ does not. Nothing in the C# tree uses SharedMemory.HugePageLength or SmallPageLength, so the C# forwarders are dead code.
  - Fix: No C++ change. Propose deleting the unused forwarders in C#, which is the authority, so the two sides match.
- **S-SM-C1** [comment, none] C# Socket/SharedMemory.cs:7-10 | C++ Socket/SharedMemory.hpp:14
  - Difference: C++ SharedMemoryView has neither the class comment nor the Dispose comment saying a view owns no mapping.
  - Fix: Copy both C# comments.

## Socket (InProcessSocket, outside this batch's pairs)

- **S-PENDING-1** [major, confirmed] C# Socket/InProcessSocket.cs (whole file); Provider/Server.cs _orderTargetSockets, EnqueueOrderTarget, the ReadExecution drain | C++ absent (Provider/Server.hpp:159 still builds _orderTargetQueues as Tools::ByteQueue)
  - Difference: Already known and pending (P87), reported once as asked. C# moved the cancel-injection queue to an InProcessSocket, a seqlocked ring over private memory. C++ main still uses the ByteQueue.
  - Fix: Port Socket/InProcessSocket.cs and its use in Server (P87, already in progress). It needs Protocol::CacheLine (see S-PROTO-1).

## Socket.cs <-> Socket.hpp

- **S-SOCK-1** [minor, confirmed] C# Socket/Socket.cs:1282-1296 | C++ absent (ServerSocket ends at Socket/Socket.hpp:1525)
  - Difference: C# ServerSocket has TryReadToEnd: a read with no status check, for a reader that records everything (Logging's audit tap). If it reads a close message while the client is Open, it still requests Closing through TryTransition. C++ does not have it. Nothing in C++ calls it, because only the C# LoggingServer does.
  - Fix: Add TryReadToEnd(clientId, channelId, rdst) as in C#: load the snapshot; if ClientSocket is null return Closed; otherwise result = ClientSocket->TryRead(channelId, rdst); if result == Closed and snapshot.State() == Open, call TryTransition(snapshot, Closing); return result. Alternatively, record it as intentionally not ported.
- **S-SOCK-10** [minor, confirmed] C# Socket/Socket.cs:748-815 (Connect, RequestClientId, Close, Dispose, Recover); 942-997 (allocators, DisposeClient, then CreateDetatchedClient) | C++ Socket/Socket.hpp:870-947 (Connect, Close, Recover, Dispose, RequestClientId); 1096 (CreateDetatchedClient before the allocators)
  - Difference: Members are ordered differently in ClientSocket (RequestClientId, Close, Dispose, Recover) and in ServerSocket (CreateDetatchedClient).
  - Fix: Reorder to match C#: ClientSocket as Connect, RequestClientId, Close, Dispose, Recover; ServerSocket as Listen, DefaultClientIdAllocator, DefaultClientDeallocator, DisposeClient, CreateDetatchedClient, CreateClient.
- **S-SOCK-2** [minor, confirmed] C# Socket/Socket.cs:1043 | C++ Socket/Socket.hpp:1202
  - Difference: In OpenClient, C# skips Recover when the client has no socket. C++ dereferences the pointer unconditionally. With the default flow the socket always exists by this point: a Disposed client gets CreateClient, and a Detached client keeps its socket. If it were ever null, though, C# carries on and C++ crashes.
  - Fix: if (clientHeader.ClientSocket) clientHeader.ClientSocket->Recover();
- **S-SOCK-3** [minor, partly] C# Socket/Socket.cs:1253-1259 | C++ Socket/Socket.hpp:1424-1431
  - Difference: In ServerSocket.TryRead, C# copies the socket reference into a local before it loads the status snapshot, then uses that local throughout. C++ loads the snapshot first and then reads the unique_ptr again on every use. The order of the two reads is reversed, and C++ re-reads a pointer that the listen thread can reset in DisposeClient.
  - Fix: Read the socket once into a local (Socket* clientSocket = clientHeader.ClientSocket.get();) before Status.Load(), then use the local, as C# does. Apply the same single-read pattern in GetReadStatus and both Write overloads.
  - Verifier: Only ServerSocket.TryRead differs. C# (1253-1259) copies ClientSocket into a local before Status.Load(); C++ (1424-1431) loads the snapshot first and then reads the unique_ptr on each use. The fix is wrong to extend this to GetReadStatus and the Write overloads: C# reads the socket after the snapshot or status there too (Socket.cs:1234-1237, 1311-1312, 1333-1334), the same order as C++. Neither order changes behaviour. The socket is published before Open is stored, and it is reset only from Closed, so a reader holding an Open snapshot finds the same pointer either way. C#'s held reference to a socket that has since been disposed has the same unmapped-memory hazard.
- **S-SOCK-4** [minor, confirmed] C# Socket/Socket.cs:1080 | C++ Socket/Socket.hpp:1237
  - Difference: C++ prints "<server>:  Closed id N" with two spaces. C# prints one space.
  - Fix: std::cout << ServerName << ": Closed id " << clientId << std::endl;
- **S-SOCK-5** [minor, confirmed] C# Socket/Socket.cs:989-993 | C++ Socket/Socket.hpp:1098-1102
  - Difference: The C++ messages leave out where they come from and the offending id. They also use a stale flag name, PersistClients, where the field is Persistance.
  - Fix: Use "ServerSocket.CreateDetatchedClient: Persistance is disabled." and "ServerSocket.CreateDetatchedClient: invalid clientId " + std::to_string(socketHeader.ClientId) + "."
- **S-SOCK-6** [minor, confirmed] C# Socket/Socket.cs:699, 706 | C++ Socket/Socket.hpp:811, 817
  - Difference: The C++ messages for both directions leave out the offending length.
  - Fix: Include the length: "ClientSocket ClientToServer length " + std::to_string(len) + " must be multiple of 64", and the same for ServerToClient.
- **S-SOCK-7** [minor, confirmed] C# Socket/Socket.cs:53-58 | C++ Socket/Socket.hpp:58-62
  - Difference: The underlying type differs: C# defaults to int, C++ uses uint8_t. The enum only appears by name, in channel names, so nothing is misread today.
  - Fix: Declare it as int32_t, or leave it unspecified, so it stays the same if it is ever stored.
- **S-SOCK-8** [minor, confirmed] C# Socket/Socket.cs:81-91 (inline in the constructor) | C++ Socket/Socket.hpp:107-121
  - Difference: C++ has an extra public method, SocketHeader::SetChannelLengths. C# has no such method; it fills the lengths inside the constructor. Nothing else in the C++ tree calls it.
  - Fix: Inline it into the constructor as C# does, or make it private.
- **S-SOCK-9** [minor, confirmed] C# Socket/Socket.cs:566 | C++ Socket/Socket.hpp:666
  - Difference: The SocketListener member is named SocketHeader in C# and Header in C++.
  - Fix: Rename it to SocketHeader, qualifying the type as ::Socket::SocketHeader where the member name shadows it.
- **S-SOCK-C1** [comment, confirmed] C# Socket/Socket.cs:116-131 | C++ Socket/Socket.hpp:177 (absent)
  - Difference: C++ is missing the ClientStatus explanation: why the values were renumbered (not a wire change), what Detached and Closing mean, the transition diagram for each Persistance mode, and why the audit tap survives under Persistance.
  - Fix: Copy the C# comment block onto the C++ enum.
- **S-SOCK-C2** [comment, confirmed] C# Socket/Socket.cs:216-221 | C++ Socket/Socket.hpp:261
  - Difference: C++ ReadOnlySocket::Recover keeps only the first line. It drops the reason the backlog is discarded: state lives in the SharedArray, and replaying would double-count fills.
  - Fix: Copy the full C# comment.
- **S-SOCK-C3** [comment, confirmed] C# Socket/Socket.cs:356-358 | C++ Socket/Socket.hpp:352, 359
  - Difference: The C++ WriteOnlySocket::Recover comment stops mid-sentence at "Restarting at 0", so the reason is lost. The latch reason appears only as a trailing comment on line 359.
  - Fix: Replace it with the full three-line C# comment.
- **S-SOCK-C4** [comment, confirmed] C# Socket/Socket.cs:440-444 | C++ Socket/Socket.hpp:411 (absent)
  - Difference: The Socket constructor in C++ is missing the comment explaining why every sub-socket recovers on attach.
  - Fix: Copy the C# comment above the loops.
- **S-SOCK-C5** [comment, confirmed] C# Socket/Socket.cs:872, 878-880 | C++ Socket/Socket.hpp:1027, 1030
  - Difference: C++ has no comment on Persistance (what it means, and that it must be set before Listen). The event comment also drops the rule that anything needing a live socket must hang off ClientOpened.
  - Fix: Copy both C# comments.
- **S-SOCK-C6** [comment, confirmed] C# Socket/Socket.cs:985-986, 1068-1070, 1175 | C++ Socket/Socket.hpp:1096, 1226, 1336 (absent)
  - Difference: Three rationale comments are missing in C++: the CreateDetatchedClient summary, why CloseClient goes to Detached under Persistance (retransmitted fills still land in the ring and the audit tap sees them), and the PollPids rule about who owns transitions.
  - Fix: Copy the three C# comments.
- **S-SOCK-C7** [comment, confirmed] C# Socket/Socket.cs:1304-1309 | C++ Socket/Socket.hpp:1467 (absent)
  - Difference: ServerSocket::Write<T> in C++ is missing the reason Detached, and Closing under Persistance, are writable while reads are Open-only.
  - Fix: Copy the C# comment above canWrite.

## Strategy/Scenario.cs <-> Strategy/Scenario.hpp

- **S1** [minor, confirmed] C# Strategy/Scenario.cs:21-224 | C++ Strategy/Scenario.hpp:16-147
  - Difference: The C++ Scenario is not a port of the C# Scenario. C# hosts every strategy client of the process. It handles CalendarFeed, AlertManager (Clock.Exception, OnOrderRejected), realtime pinning to the CoreGroup's StrategyCoreId, the NoGC region, the once-a-second PollServerProcessId, CopyTemplateServer, AddProductSearch, NewClient, GetProfitSeries, and the virtual BuildStrategies/BuildSimulation/BuildRealtime. C++ is a single-client test harness: GetInstrumentHeader, BuildStrategy, Start and Stop, with none of those members. The 2026-10-12 handoff already lists Strategy/ as Do not port (P55, section 8), so nothing is shared across the boundary.
  - Fix: Nothing needs to match C#. To end the false appearance of a port, rename the C++ harness (for example Strategy/TestHarness.hpp), or add a header comment saying it is a test harness and not a port of C# Strategy/Scenario.cs (Do not port, P55).
- **S3** [minor, confirmed] C# Strategy/Scenario.cs:58-64, 78-112 | C++ Strategy/Scenario.hpp:31, 78-89, 137-138
  - Difference: Where the two shapes overlap, they still differ. In simulation, C# starts the clock at SimulationBegin, ends it at SimulationEnd and copies the template server first. C++ starts the clock at the newest NIC timestamp in the live books, ends it at MaxValue and skips the template copy. In realtime, C# loops until Application.IsExiting or the server is gone, catches each pass's exception into the AlertManager and pauses. The C++ realtime loop (dead, because the constructor forces Simulation) has no server-alive check, no exception handling and no pause, and Start does not pin the thread to a core.
  - Fix: None required while the harness stays Do not port. If it is ever used live, mirror C#: pin to the CoreGroup's StrategyCoreId, stop on the server-alive check (Client.IsServerAlive, C26) and on Application::IsExiting, and catch each pass's exception at the loop boundary.
- **S2** [comment, confirmed] C# Strategy/Strategy.cs:258-281 (private GetFutureHeaderIds on Strategy) | C++ Strategy/Scenario.hpp:50-53
  - Difference: The comment names C#'s Scenario.GetFutureHeaderIds, but no such method exists: GetFutureHeaderIds is a private method on Strategy. The C++ code also does not do what C# does. C# picks the nearest contract at or after a ContractPeriod: it filters on PeriodType and Contract.CompareTo, then sorts by contract. C++ returns the first monthly in row order whose LastTradeTimestamp is at or after a hard-coded date (2024-03-10). With rows out of contract order, C++ can return a later contract than C# would.
  - Fix: Fix the comment to name Strategy.GetFutureHeaderIds and say the C++ code only borrows the period rule. If the harness is meant to pick as C# does, keep the lowest Contract among the matching rows instead of the first row.

## Strategy/Strategy.cs <-> Strategy/Strategy.hpp

- **S4** [minor, confirmed] C# Strategy/Strategy.cs:69-360 | C++ Strategy/Strategy.hpp:15-149
  - Difference: The C++ Strategy is a hard-coded test quoter (best bid -1 and best ask +1, quantity 1) with its own create/amend/reduce logic. It ports none of the C# base-class members: OpenWorkspace, SetRiskLimit, GetFactorFilePath, LoggableManager, Positions, MarkoutsByPosition, MarkoutDurations, the directories, InitDirectories, Build, NewSeries, NewMarkouts, GetFuture, GetNextMonth, GetFutureChain, GetSpread, GetFutureHeaderIds, GetPosition, GetMarkouts, NewFactor, NewMean, NewStdDev, NewCorrel, NewRegression and AttachSeries. The C++ Strategy.hpp also lacks #pragma once and the BEGIN_FILE/END_FILE markers its siblings carry. Strategy/ is Do not port (P55).
  - Fix: Nothing needs to match C#. Add #pragma once. Rename the class or say in its header that it is a test strategy, not a port of C# Strategy.

## String

- **STR-1** [minor, confirmed] C# Tools/String.cs:15-27 | C++ Tools/String.hpp:60-70
  - Difference: C# throws before touching the buffer, so a too-long Set leaves the old text in place. C++ Set(const char*) zeroes the buffer and then throws, so a failed Set wipes the field. Set(const std::string&) checks first, which is correct.
  - Fix: In Set(const char*), compute strlen and throw before the memset, as Set(const std::string&) and C# do.
- **STR-2** [minor, confirmed] C# Tools/String.cs:18,76-101,156-162 | C++ Tools/String.hpp:46,67
  - Difference: The exception text starts 'FixedString<N>' in C# and 'String<N>' in C++. C++ also has no hash: C# defines an FNV-1a hash (offset 2166136261, prime 16777619, stopping at the first zero byte).
  - Fix: Use the prefix 'FixedString<N>.Set can not fit '. Add a std::hash<StringN<N>> specialisation with the same FNV-1a if StringN is used as a key.
- **STR-3** [comment, confirmed] C# Tools/String.cs:15-28 | C++ Tools/String.hpp:49-57
  - Difference: The C++ comment quotes a C# clamp that does not exist: C# throws on overflow. It also refers to a previous C++ implementation. The std::min it explains can never clamp, because the throw happens first.
  - Fix: Delete the comment block and the std::min, and copy s.length() bytes.

## Tools

- **TLS-1** [major, confirmed] C# Tools/Tools.cs:196-214 | C++ Tools/Tools.hpp:48-58
  - Difference: C# replaces each UTF-16 char. C++ replaces each UTF-8 byte, so a non-ASCII name gives a different sanitised name: 'CafÃ©' is 'Caf_' in C# and 'Caf__' in C++, and an emoji gives '__' against '____'. Sanitize keys shared-memory region files and their locks (Memory.CreateOrOpenShared), so a C# and a C++ process given the same non-ASCII name would map different regions. ASCII names are identical on both sides.
  - Fix: Decode UTF-8 and write one '_' per UTF-16 code unit: one per BMP code point, two per supplementary code point. Alternatively, refuse non-ASCII names on both sides and record the rule in Spec.md.
- **TLS-4** [major, partly] C# Tools/Tools.cs:505-509 | C++ Tools/Tools.hpp:241-243
  - Difference: C# returns null only for a missing file and throws for a file that exists but cannot be opened (permissions, sharing). C++ returns nullopt for any open failure, so an unreadable .risklimit or positions file reads as 'no record' instead of failing loudly.
  - Fix: Return nullopt only when !std::filesystem::exists(filePath). Throw (naming the path) when an existing file cannot be opened.
  - Verifier: The difference is real and correctly described. C# :505-509 returns null only when File.Exists is false; an existing file that cannot be opened throws. C++ :241-243 returns nullopt for any open failure. The C++ callers are the risk-limit load (Execution/Order.hpp:322), positions (Context.hpp:1246/1281, Server.hpp:1400), message efficiency (Context.hpp:1222) and exchange rates (Context.hpp:925). An unreadable risk-limit or position file therefore loads silently as 'no record', a risk and money error-handling difference. Major, not minor.
- **TLS-2** [minor, confirmed] C# Tools/Tools.cs:13-18 | C++ Tools/Tools.hpp:163-167
  - Difference: The C# Access enum is byte-backed and JSON-registered. The C++ one is int-backed (4 bytes). Both are used only as in-process context/socket fields, not in any shared row, so nothing is misread today.
  - Fix: Declare enum class Access : uint8_t, so any future shared or JSON use matches.
- **TLS-3** [minor, confirmed] C# Tools/Tools.cs:11,20-30,34-55,57-69,90-185,187-190,221-250,257-348,354-415,463-501 | C++ absent (Tools.hpp:295-304 MachineName only)
  - Difference: About 30 C# helpers have no C++ counterpart. Of these, Platform.IsCME is used by C# Scenario to choose the clock mode, NextPowerOfTwo by MarketByOrder/TickQueue (C++ uses std::bit_ceil there), ExponentialPause by Protocol (in C# it is effectively a single pause, because count is a local reset each call), and Milliseconds.Hour by TemplateStrategy0. TickDivision is unused in C#. C# Platform.Name can be set; C++ MachineName() cannot.
  - Fix: Port Platform.IsCME (and Name as settable) if C++ Scenario or Logging needs the machine test. Otherwise record these as C#-only helpers, each replaced at its call site, in the handoff document. Consider deleting the unused TickDivision from C#.
- **TLS-5** [comment, confirmed] C# Tools/Tools.cs:204 | C++ Tools/Tools.hpp:53
  - Difference: The C# comment breaks off mid-sentence ('char.IsLetterOrDigit is'). C++ has no comment on the ASCII-only rule.
  - Fix: None for C++. Finish the C# sentence, and give C++ a one-line comment that it must stay ASCII-only like C#.

## Tools/Clock.cs <-> Tools/Clock.hpp

- **C1** [minor, confirmed] C# Tools/Clock.cs:107 | C++ Tools/Clock.hpp:292
  - Difference: The project clock is Clock.Now in C# and Clock::UtcNow() in C++. That is one concept with two names, and it is easy to confuse with Timestamp::UtcNow, the wall clock that ignores simulation. AlertManager.hpp:51 has to explain "Tools::Clock::UtcNow() (C#'s Clock.Now)".
  - Fix: Rename Clock::UtcNow() to Clock::Now() and update the callers (Execution/Order.hpp, Execution/RateLimit.hpp, Provider/AlertManager.hpp and others).
- **C2** [minor, confirmed] C# Tools/Clock.cs:18, 22-26, 34 | C++ Tools/Clock.hpp:37, 41-46, 53-56, 371
  - Difference: C# takes Reminder.Name from the delegate's method name. C++ stores a name passed to the constructor, which defaults to "", so an unnamed C++ reminder prints "Reminder  <timestamp>" (two spaces). The C++ constructor also takes an extra parameter. The SimulationSpeed reminder is named "SetSimulationSpeed" in C++; in C# its name is the compiler-generated lambda name.
  - Fix: None needed for behaviour, since the name only appears in ToString. Record it as a deliberate difference, or give every C++ AddReminder caller a name.
- **C3** [minor, confirmed] C# Tools/Clock.cs:97-102, 151-157 | C++ Tools/Clock.hpp:76, 95-103, 315-316
  - Difference: C++ records the clock thread's id in Start. When the exit action runs on the clock's own thread (a signal handled there), it returns without waiting. C# has no such state and always waits. This is a platform adaptation (a POSIX signal can arrive on any thread, while .NET runs signal handlers on its own thread), but it is extra state and behaviour that C# does not have.
  - Fix: Keep it, and record it as a C++-only adaptation in the alignment report, or note it in the Clock class comment.
- **C4** [comment, confirmed] C# Tools/Clock.cs:174-179 | C++ Tools/Clock.hpp:340
  - Difference: The C++ comment says C# leaves IsRunning set. C# now resets it in a finally block, and the C++ code already behaves the same way. The comment describes an old C# bug as if C++ differed on purpose.
  - Fix: Use C#'s wording: "However Start exits (a Started or Exception handler that throws skips the Run* epilogue), or the \"Stop Clock\" exit action waits forever."

## Tools/Collections/ArrayList.cs <-> Tools/ArrayList.hpp

- **T4** [minor, confirmed] C# Tools/Collections/ArrayList.cs:22-392 | C++ Tools/ArrayList.hpp:19-563
  - Difference: Nothing in C++ uses the C++ ArrayList (grep finds no includes), and its API has drifted from C#. Size() replaces Count, and returns 0 after Dispose where C# throws ObjectDisposedException. Capacity likewise returns 0 instead of throwing. C++ adds Contains, AddUnique, Emplace, EmplaceAt, TryGet, Sort(), Reserve and IsEmpty. It lacks the (array, count) constructor, AddRange(ArrayList), InsertRangeAt and DangerousCount. C++ ComputeNewSize has no MaxArrayLength cap and throws when needed < cur. It keeps the <summary>/<remarks> XML doc tags.
  - Fix: Delete Tools/ArrayList.hpp, since it is unused. If it is kept, rename Size to Count and make Count and Capacity throw after Dispose as C# does.

## Tools/Collections/ByteQueue.cs <-> Tools/ByteQueue.hpp

- **T1** [minor, confirmed] C# Tools/Collections/ByteQueue.cs:19-401; Provider/Server.cs (_orderTargetSockets, an InProcessSocket) | C++ Tools/ByteQueue.hpp:31-297; Provider/Server.hpp:20, 66, 159, 245, 266
  - Difference: These are two different types under one name. The C# ByteQueue is single-threaded and grows when full: Enqueue returns a span, and Resize grows and defragments. It refuses length <= 0 and checks for corruption in TryPeek and Dequeue. Only C#'s simulator uses it. The C++ ByteQueue is an SPSC, fixed-capacity, cache-line-padded ring: it returns false when full, has no length check and no corruption check. Its only C++ user is the Server order-target injection queue, which C# replaced with InProcessSocket. That replacement is the single pending item P87, reported once here, not line by line.
  - Fix: Port P87 (the InProcessSocket injection queue, EnqueueOrderTarget, and the drain in ReadExecution). Then delete Tools/ByteQueue.hpp, since nothing in C++ would use it. Until then, keep it out of any other use.
- **T2** [comment, confirmed] C# absent (C# ByteQueue has only Enqueue(int) returning Span<byte>) | C++ Tools/ByteQueue.hpp:150-155
  - Difference: The comment cites a C# signature that does not exist. C# ByteQueue has no TryEnqueue; its Enqueue grows the buffer instead of failing. The comment at line 208 also refers to 'the preceding Enqueue/TryEnqueue', but C++ has no Enqueue.
  - Fix: Delete the '(C#: ...)' line and the 'Enqueue/' mention. Better, delete the file once P87 lands (T1).

## Tools/Collections/HashMap.cs <-> Tools/HashMap.hpp

- **T3** [minor, confirmed] C# Tools/Collections/HashMap.cs:25-35, 37-39, 66-135, 145-155, 163-174, 182-291, 315-382 | C++ Tools/HashMap.hpp:16-146
  - Difference: The algorithm matches line for line. The C++ map is an integral-key subset. It is missing Comparer, AllowResize, the internal accessors, TryAddKnownHash, TryUpdate, AddOrUpdateKnownHash, AddOrUpdate(factory), both GetOrAdd overloads, TryGetValueKnownHash, the indexer setter, TryRemoveKnownHash, EnsureCapacity, TrimExcess, Reset, the three CopyTo overloads, CopyValues, Copy, the Enumerator, TryAddRef(KnownHash), GetOrAddRefKnownHash, TryGetValueRefKnownHash and GetValueRefOrNullRefKnownHash. None is used in C++ (MarketByOrder uses TryAdd, AddOrUpdate, TryGetValue, TryRemove, GetOrAddRef, TryGetValueRef, CopyKeys and Clear). CopyKeys fills a vector instead of returning an ArrayList (idiom). MixHash and ComputeMixedHash are public static in C++ and private in C#. Exception types and texts differ: C# throws ArgumentOutOfRangeException('initialCapacity'), KeyNotFoundException and OutOfMemoryException with no custom text. ('HFT Map full' matches.)
  - Fix: No behaviour change needed. Optionally make MixHash and ComputeMixedHash private, and use texts that name the source in the house style, e.g. 'HashMap<TKey, TValue>.HashMap: initialCapacity 0, must be > 0'.

## Tools/Collections/LockedPriorityQueue.cs <-> Tools/LockedPriorityQueue.hpp

- **T5** [minor, confirmed] C# Tools/Collections/LockedPriorityQueue.cs:37, 47-60, 260-275, 281-323 | C++ Tools/LockedPriorityQueue.hpp:11-12, 24, 97-102, 155-168
  - Difference: The results are the same for every operation. Heap order, the FIFO tie-break, bounded dequeue under one lock, TryRemove's first match in heap-array order, RemoveAt choosing up or down, and Clear resetting the order counter all match. The concurrency design differs, and the C++ comment says so: C# serialises writers with a seqlock (CAS when multi-writer) and lets TryPeek read optimistically, while C++ takes one std::mutex for every call, TryPeek included. C++ also has no isMultiWriter parameter and no Dispose.
  - Fix: No behaviour change needed. Keep the comment. If the Clock reminder queue ever moves onto a hot thread, port the seqlock form.

## Tools/Json.cs <-> Tools/Json.hpp

- **J1** [REFUTED 2026-12-16, A28] C# Tools/Json.cs:318-321 (and 363-366 for float) | C++ Tools/Json.hpp:1153-1186 with ParseFloat 655-661
  - Difference: A JSON number token beyond the type's range (1e400 for double; 1e39 for float) makes C#'s Utf8JsonReader.GetDouble/GetSingle throw: Utf8JsonReader refuses an infinite result. C++ runs number tokens through ParseFloat, which follows double.Parse and gives +/-infinity. C++ reads such a file as Infinity where C# throws. For quoted strings (double.Parse) both give infinity, which is correct.
  - Fix: In floating_point_from_json, number-token branch: if ParseFloat returns an infinity, set JsonError and ctx.error (parse_number_failure), as C# throws. Leave the string branch as it is.
  - Refuted: measured on .NET 10, Utf8JsonReader.GetDouble gives +/-Infinity on 1e400 and 0 on 1e-400, GetSingle Infinity on 1e39; nothing throws, so C# and C++ already agree. No change on either side (open-items A28).
- **J2** [major, confirmed] C# absent in Tools/Json.cs (C# Serialize throws out; getter e.g. Data/Instrument.cs:382 `Symbology => Future.NewSymbology(in Definition)`) | C++ Tools/Json.hpp:692-706 (used by Data/Instrument.hpp:640,679,718,760,827)
  - Difference: When a header's Symbology getter throws (a definition it cannot name), C# Json.Serialize throws to the caller. C++ NullIfThrows swallows the exception and writes "Symbology": null, so serialization succeeds with different text. Callers that write files or messages from it go on with null where C# would have failed loudly. Json.hpp already has a way to stop a write with an error without ending the process: JsonTextValue sets JsonError and ctx.error.
  - Fix: Replace NullIfThrows with a wrapper that catches, sets Tools::JsonError and ctx.error in a to_json specialisation, as to_json<JsonTextValue> does. Json::Serialize then throws, as C# does. Update the comment.
- **J3** [minor, confirmed] C# Tools/Json.cs:131, 138, 146-155, 171-173, 401-452 | C++ absent (Telegram.hpp:317,364 log exception.what() as a string)
  - Difference: C# has ExceptionJsonConverter, its factory and its resolver. A logged exception becomes the object {Type, Message, StackTrace, Source, InnerException}. C++ has none of this, so an exception can only be logged as its what() string. In a .log file a C# exception entry's Objects element is an object; the C++ one is a bare string with no type.
  - Fix: Add a JSON form for std::exception that writes {"Type": <demangled typeid name>, "Message": what(), "StackTrace": "", "Source": null}. Let Logger::Log take an exception and serialize it that way (Telegram passes the exception itself, as C# does). Or record that this is accepted.
- **J4** [minor, confirmed] C# Tools/Json.cs:111 | C++ Tools/Json.hpp:668-690
  - Difference: C# leaves out only null. A nullable string member that holds "" is written as "Name": "". C++ OmitEmpty treats an empty string as null and leaves the member out. The JSON text differs, and a C# reader of C++ output gets null where the C# writer would have produced "".
  - Fix: Hold such members as std::optional<std::string>, omitted only when nullopt; or record this as an accepted difference.
- **J5** [minor, confirmed] C# Tools/Json.cs:334, 381 | C++ Tools/Json.hpp:1190
  - Difference: The C# message names the token type ("Unexpected token Null when parsing double."); the C++ one leaves it out. The comment at Json.hpp:1121 quotes the C# text that includes it.
  - Fix: Put the token name (Null, True, False, StartObject, StartArray) into the message from *it.
- **J6** [minor, confirmed] C# Tools/Json.cs:169-188, 216-220, 223-236, 454-630 | C++ absent
  - Difference: C++ has no equivalents of the options-taking and reader/writer overloads, the TimeZoneInfo id converter (Session holds a std::chrono::time_zone* and has no JSON), or the JsonElement helpers. The JsonElement helpers are only used by Widget/ChartWidget.axaml.cs, which is GUI code and not ported. Nothing ported uses the rest.
  - Fix: None needed while nothing ported uses them. Add them if a ported caller appears.
- **J7** [comment, confirmed] C# Tools/Json.cs:105 | C++ Tools/Json.hpp:1388-1395
  - Difference: The C# comment contradicts its own code: WriteIndented = true pretty-prints. The C++ comment and code are correct (prettify, 2 spaces).
  - Fix: None in C++. In C#, change the comment to "indented (pretty-print); OptionsToLine is the flat one".

## Tools/Logger.cs <-> Tools/Logger.hpp

- **L1** [major, confirmed] C# Tools/Logger.cs:139-148 | C++ Tools/Logger.hpp:273-284
  - Difference: In C#, when the log file fails to open, new FileStream throws before streamWriter is assigned. streamWriter stays null, so the next entry tries to open the file again. In C++ the unopened ofstream is assigned to `stream` before the is_open check. `stream` is then non-null, and the date is unchanged. Every later entry that day skips the reopen and writes into a stream in fail state. Those entries are lost with no LOGGER ERROR and no Exception callback. Example: a transient EACCES or ENOSPC at 00:00:01 loses the whole day's log in C++; C# starts writing again once the file opens.
  - Fix: Assign `stream` only after a successful open: open into a local unique_ptr and throw if !is_open, then move it into `stream`. Optionally also check the stream state after `*stream << line` and throw on failure, so it is reported as C#'s StreamWriter.WriteLine IOException would be.
- **L2** [minor, confirmed] C# Tools/Logger.cs:184-187 | C++ Tools/Logger.hpp:191-198
  - Difference: C#'s WaitOne returns as soon as the writer finishes. C++ sleeps a full second before checking again. Every C++ Logger::Dispose whose writer has not finished at the first check therefore takes at least 1 s, and the exit actions run one after another, so a process with several Loggers shuts down that much more slowly. Example: the writer finishes 2 ms after CompleteAdding; C# Dispose returns after about 2 ms, C++ after 1000 ms.
  - Fix: Wait on a condition_variable (or std::atomic::wait with a 1 s timed loop) that WriteLoop signals. Print the waiting message only when a 1 s wait times out.
- **L3** [minor, confirmed] C# Tools/Logger.cs:91 | C++ Tools/Logger.hpp:231-240
  - Difference: The "Thread" field of a log entry differs. C# writes the full thread name, or "Thread-<small managed id>" for an unnamed thread such as main. C++ reads the pthread name, which is cut to 15 characters ("Logger /some/lo"). The main thread and other unnamed threads get the process name, not "Thread-N". The fallback prints a pthread_t-sized number.
  - Fix: Have LowLatency::StartBackgroundThread store the full name in a thread_local, and read that here. Use "Thread-<n>" from a small process-wide counter when no name was set.
- **L4** [minor, confirmed] C# Tools/Logger.cs:101-104, 158-164 | C++ Tools/Logger.hpp:170-174, 298-310
  - Difference: When Log is called after Dispose, C# prints the whole entry and the exception; C++ prints only the source. For a failure while writing an entry, C# prints two lines (the message and the full exception); C++ prints one. C#'s per-entry catch takes every exception. C++ catches only std::exception per entry, so a non-std throw reaches the outer catch(...) and silently ends the writer loop for good.
  - Fix: In Log, print the entry (entry.ToString()) along with the reason. In WriteLoop, add a per-entry catch(...) that prints "LOGGER ERROR: unknown exception" and continues, as C#'s catch (Exception) does.
- **L5** [minor, confirmed] C# Tools/Logger.cs:60, 72, 120 | C++ Tools/Logger.hpp:114, 126, 252
  - Difference: C# Logger can be subclassed: it is not sealed, and LogQueue and WriteLoop are protected. In C++ they are private. No C# subclass exists.
  - Fix: None needed. Alternatively, seal the C# Logger and make its members private so the two match.

## Tools/Telegram.cs <-> Tools/Telegram.hpp

- **G1** [major, confirmed] C# Tools/Telegram.cs:86-110 | C++ Tools/Telegram.hpp:325-347
  - Difference: C# measures MaxMessageLength (4000) in UTF-16 chars; C++ measures it in UTF-8 bytes. Non-ASCII text is packed and split at different points. Worse, the split of an over-long item can cut a multi-byte UTF-8 character in two. The chunk is then invalid UTF-8, Telegram refuses it (400), and that chunk is lost. Example: a 5000-char alert with a 3-byte character at byte 3999 gives C++ a first chunk ending in 2 of its 3 bytes. C# sends 4000 chars and then 1000 chars, both valid.
  - Fix: Count UTF-16 code units, as C#'s string.Length does: 1 per UTF-8 sequence of 1-3 bytes, 2 per 4-byte sequence. Pack and split on those counts. Never cut inside a UTF-8 sequence.
- **G2** [minor, confirmed] C# Tools/Telegram.cs:79, 124, 128 | C++ Tools/Telegram.hpp:317-318, 364-365, 387
  - Difference: C# logs the Exception object, serialized with Type, Message, StackTrace and so on, and the console fallback prints exception.ToString(). C++ logs and prints only what(). C#'s EnsureSuccessStatusCode message includes the reason phrase ("...: 400 (Bad Request)."); C++ writes "...: 400.".
  - Fix: Once J3 is fixed, log the exception itself rather than what(). Add the reason phrase to the status message, for example from a small map of status codes to phrases, or read it from the response status line.
- **G3** [minor, confirmed] C# Tools/Telegram.cs:134-144 | C++ Tools/Telegram.hpp:223-225
  - Difference: C# Dispose leaves the Logger property alone, so a sender thread still running after the 10 s join still logs its final error to the Logger. C++ clears the Logger, so that error is dropped. This guards against a dangling pointer, which C#'s GC makes unnecessary.
  - Fix: Keep it as a lifetime adaptation and record it, or hold the Logger by shared_ptr/weak_ptr so the error can still be logged while the Logger is alive.
- **G4** [minor, confirmed] C# Tools/Telegram.cs:50-55 | C++ Tools/Telegram.hpp:259-273
  - Difference: C# formats each argument with object.ToString(). C++ falls back to JSON for any type without ToString(). The text differs: bool gives "True" in C# and "true" in C++; a double gives the shortest round-trip ("0.30000000000000004") in C# and 15 significant digits ("0.3") in C++; an enum gives Buy in C# and "Buy" with quotes in C++; a struct without ToString gives its type name in C# and its JSON in C++. Nothing in C++ calls Telegram yet.
  - Fix: In ToText, handle bool ("True"/"False"), arithmetic types (C#'s shortest round-trip formatting, e.g. std::to_chars without precision for doubles) and enums (EnumName) before the JSON fallback.
- **G5** [minor, partly] C# absent in Tools/Telegram.cs (Provider/Context.cs GetTelegramFilePath) | C++ Tools/Telegram.hpp:44-50
  - Difference: C++ puts GetTelegramFilePath in Tools/Telegram.hpp; C# has it in Provider.Context. The comment there explains why. It is an extra member and nothing in C++ uses it.
  - Fix: Move it to the C++ Provider Context when that side reads Telegram configs, or delete it until then.
  - Verifier: The finding is real but described wrongly. C++ has GetTelegramFilePath twice: Tools/Telegram.hpp:47 and Provider/Context.hpp:140, the latter matching C#'s Provider.Context. The comment at Telegram.hpp:44-46 says it is here because Tools cannot see Provider and nothing reads Telegram configs. That is stale now that Provider/Context.hpp has it. It is also not unused: Tools/TelegramTests.hpp:22,34 call the Tools copy. Fix: delete the Tools copy and point TelegramTests at Provider's, or say why both exist.
- **G6** [comment, confirmed] C# Tools/Telegram.cs:29, 79, 128 | C++ Tools/Telegram.hpp:173, 224
  - Difference: Both C++ comments say that with no Logger, failures go to the console. In C#, a null Logger makes Logger?.Log a no-op and nothing is printed; the console is used only when Log itself throws. C++ Log() also does nothing when Logger is null. The comments contradict both codebases.
  - Fix: Change them to "where delivery failures go; none means they are dropped (the console only if logging itself throws)" and "... a thread still running drops its errors instead".

## Tools/Timestamp.cs <-> Tools/Timestamp.hpp

- **T1** [major, confirmed] C# Tools/Timestamp.cs:167-207 | C++ Tools/Timestamp.hpp:163-201
  - Difference: C# Duration.FromString parses with TimeSpan.ParseExact("d.hh:mm:ss"). That needs the whole string to match: exactly 2 digits each for hh, mm and ss, and 1-8 digits for days. Fraction digits are parsed separately, digits only, cut to 9. C++ reads days with std::stoll, which takes leading white space, '+' and trailing junk ("1x" gives 1). chrono %H/%M/%S take 1 or 2 digits. C++ never checks that the input was used up. Examples: "0.1:2:3", "0.00:00:01.5xyz" and "1x.00:00:01" all parse in C++, while C# throws FormatException for each. B6 accepts the same leniency for Timestamp::FromString, but Duration is not on the accepted list.
  - Fix: Require exactly two digits for hours, minutes and seconds. Accept only 1-8 digits for days (check the characters instead of using stoll). Parse the fraction as digits only, cut to 9. Throw unless the whole input was consumed, as TimeSpan.ParseExact does.
- **T2** [minor, confirmed] C# Tools/Timestamp.cs:170,177,193,201,543,553; Tools/Json.cs:276,296 | C++ Tools/Timestamp.hpp:184,196,421,425
  - Difference: The parse messages differ (an extra "parse error:" prefix, a separate "missing days prefix" message, no "Invalid fractional nanoseconds"). The C# JSON converters refuse empty or white-space text with their own "... string is null or empty." message. C++ sends that text to FromString and reports a format mismatch instead. A bad Duration days part in C++ throws std::invalid_argument("stoll").
  - Fix: Use C#'s exact texts: "Duration '<input>' does not match format '<format>'", "Timestamp '<input>' does not match format '<format>'", "Invalid duration string" for empty input. In the JsonCustom Set path, refuse white-space text with "Duration string is null or empty." / "Timestamp string is null or empty."
- **T3** [minor, confirmed] C# Tools/Timestamp.cs:167, 513 | C++ Tools/Timestamp.hpp:163, 404
  - Difference: The format argument uses .NET custom-format syntax in C# and chrono syntax in C++, so a format string written for one does not work in the other. No caller on either side passes a format today; all use the default.
  - Fix: Note in the comment that the format is a chrono format, not C#'s. Or drop the parameter on both sides, since nobody passes it.
- **T4** [minor, confirmed] C# Tools/Timestamp.cs:269-335, 357-358, 374-382, 395-404, 413, 425, 447-452, 506 | C++ absent
  - Difference: These Timestamp members are absent in C++. StopwatchNow is used only by Mirror, which is not ported. One hazard: with the double overloads missing, a ported call such as AddSeconds(0.5) still compiles in C++, binds to the int64_t overload and silently adds 0. C# adds 500 ms.
  - Fix: Add the double Add* overloads (with SaturatingCast, as Duration::FromSeconds(double) does), or delete them as =delete so a double argument fails to compile. Add the other members when a ported caller needs them.
- **T5** [minor, confirmed] C# Tools/Timestamp.cs:17, 20-26, 44, 159-165, 252-256 | C++ Tools/Timestamp.hpp:24-33, 45-46
  - Difference: C# keeps the unit constants on Duration (public: Duration.NanosecondsPerSecond) and again, privately, on Timestamp. C++ has one Nanoseconds struct, so the names differ (Nanoseconds::PerSecond). The C# Duration constructor from long is private (only the From* factories); in C++ it is public. Duration lacks ToTimeSpanLossy and FromTimeSpan, although Tools/DateTime.hpp has a TimeSpan.
  - Fix: None needed for behaviour. For a closer match, make Duration(int64_t) private (friends for Timestamp), and add FromTimeSpan (overflow-checked) and ToTimeSpanLossy over Tools::TimeSpan if a caller needs them.
- **T6** [comment, confirmed] C# Tools/Timestamp.cs:222-238 | C++ Tools/Timestamp.hpp:134
  - Difference: The C++ comment has the fraction groups in the wrong order. Both sides write milliseconds, then microseconds, then nanoseconds (sub/1e6, sub/1e3%1e3, sub%1e3).
  - Fix: Change it to "[-]d.HH:MM:SS.mmm_uuu_nnn".

