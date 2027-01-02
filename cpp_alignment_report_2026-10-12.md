# C++ alignment report — 2026-10-12: every connect is answered, the server decides when a client may restart, a gone client's orders are closed out

This handoff is for the engineer or agent who maintains the C++ server and the C++ `Client`. It is self-contained: you
do not need the C# conversation, `patch_log.md` or `Spec.md` to act on it. C# is the source of truth. Every name below was
checked against the C# working tree on 2026-10-13.

- **Baseline:** C# commit `9d6f3ab` ("Align with C++ (csharp_alignment_report_2026-10-05)"), which the C++ branch
  `persist-client-sockets` was aligned with. This report covers everything C# changed after it, up to 2026-10-17 (P22, P23, P24 and C15 to C17 were added on 2026-10-13, C17 extended on 2026-10-14, P25 to P29 and C18 on 2026-10-15 and 2026-10-16, C19 on 2026-10-17, P30, P31, P32, C20 to C22 on 2026-10-20, P33 to P35 and C23 on 2026-10-21, P36 on 2026-10-22).
- **Supersedes** `cpp_alignment_report_2026-10-07.md`, which was written piecemeal from 2026-10-07 to 2026-10-12 and never
  handed over. Everything in it that still holds is folded in here; what later work made stale is listed in §9. Read this
  report, not that one. Earlier reports (`2026-10-04` and before) stay valid for their own items, except where §9 says
  otherwise.
- **Status:** complete in C#. It was run on Windows against a simulation server with every client as a separate OS process
  (§11).

Words used throughout:

- **Name**: a client's name (`SocketHeader.ClientName`, a path, at most 256 characters since P30). Under `Persistance` a name keeps
  its client id for the whole week.
- **Slot**: one of a client's 64 order rows (`OrderId.LocalIndex` 0..63). Each slot has an `OrderTarget` row (written by the
  client), an `OrderState` row (written by the server) and an `OrderRisk` row.
- **Gone client**: a name whose process has exited or died. Its status is `Detached` (or `Disposed` if never attached
  since the server started).
- **Stand-in**: a C# `ManualClient` that the C# Local Mirror runs on the CME box for each Workspace on a remote desk. To the
  C++ server it is an ordinary client (§8).

---

## 0. Summary

| Id | Area | Kind | Lockstep | One line |
|---|---|---|---|---|
| P1 | Wire | PORT | **yes** | New `ConnectRefusal` (int32) values in the connect reply's `ClientId`: -1 .. -7 |
| P2 | `ServerSocket` | PORT | **yes** | Answer every connect request exactly once: `PollLetterBox` + `DecideConnect`; ignore a request's own `ClientId` |
| P3 | `ServerSocket` | PORT | no | `ReplyToClient` empties a reply left by a client that died before reading it |
| P4 | `ServerSocket` | PORT | no | The listen loop catches and logs; it never dies |
| P5 | `ServerSocket`, `Server` | PORT | **yes** (server first) | Hook `IsClientReady(clientId)`; false answers `NotReady`. The server's hook is `TryCloseOutOrders` |
| P6 | `Server` | PORT | no (needs P14 in the same C++ change) | `CancelAllOrders` becomes `TryCloseOutOrders`: one walk, new "working" rule, closes out an unread Create, repairs a torn idle row |
| P7 | `Server` | PORT | no | Drain handshake: proves no CoreGroup thread is still handling something it read from a closed client |
| P8 | `Server`, every client | PORT | **yes** (clients first) | The server writes each cancel it injects to the client's server-to-client channel; clients ignore `OrderType::OrderTarget` there |
| P9 | `ClientSocket` | PORT | **yes** | `Connect` returns the id or throws the refusal; retries `Closing`; matches the reply by name, timestamp and pid; a refusal disposes, never closes |
| P10 | `ServerContext` | PORT | **yes** | `AllocateClientId` returns `ReservedClientName` / `NoClientIdAvailable` instead of throwing; `LoadClients` throws on them |
| P11 | `Client` | PORT | **yes** (after P5) | The constructor drops its previous-orders check, the 100 ms sleep and the `OrderRisk` clear; keeps `Recover` |
| P12 | `Client` | PORT | no | A constructor that throws after `Connect` disposes; `Dispose` tolerates a half-built client and never refuses a full one |
| P13 | `Client` | PORT-IF | no | In simulation only an algo wipes its audit files; a manual client never does |
| P14 | `SharedArray`, `Protocol` | PORT | no (C++ P6 needs it, L8) | `Protocol::Stamp` frames every row at construction; the one-row alias over the server-header letterbox is deleted |
| P15 | `ReadOnlySocket` | PORT | no | A ring reader never latches closed: `Closed` for the close message only, then reads on |
| P16 | `OrderStateReason` | PORT | **yes** | `PendingNew = 1` renamed `InFlight = 1` (audit JSON writes the name) |
| P17 | Order rows | PORT | no | Builders `OrderState::NewInFlight`, `OrderTarget::NewOrderRejected`, `OrderState::NewRejected` replace hand-copied initialisers |
| P18 | `OrderRejected` | PORT-IF | no | `OrderDiscarded` is a constant mask `0x01007F0000000000`; check the C++ set has all 8 reasons |
| P19 | `AheadOfOrder` | PORT-IF | no | Field `Quantity` renamed `QuantityAhead` (layout unchanged, 20 bytes) |
| P20 | `LeggedHeader` | PORT-IF | no | `GetLegHeader` is set by the first `ServerContext` only and cleared by its `Dispose` |
| P21 | Client names | PORT-IF | no | GUI names are `<principal>_GUI<n>`, and on a remote desk `<principal>_GUI<n>@<machine>`; the C++ server must accept them |
| P22 | `ServerHeader` | PORT | **yes** | New field `int32 ServerProcessId` at offset 173 (size 173 → 177), stamped when the header is posted; a refused post names "already running" or "previous server exited"; never overwrite |
| P23 | `SideByPrice64` | PORT | no | `TrySetQuantity`: a delete of a price better than the best is a no-op; it used to wipe the worse level sharing its ring slot, unbroadcast |
| P24 | Message efficiency | PORT (all of it, not C#-only; needs a CME change) | **yes** (L10) | `InstrumentHeader` gains `ProductGroupId` (int8, offset 7) and `ProductGroupRoot` (tag 1151, offset 60); the `MessageEfficiency` row gains a type header (84 bytes); the server assigns rows, ends the day on `Closed` and alone appends `<group>.messageefficiency` (type 18 via Logging at a close, directly at shutdown) |
| P25 | Algo pause | PORT | no | A second switch: an algo order also needs the server row's `AlgoStatus` `Live` (the master per instrument); strategy 0's control (a server workspace's) turns the master only; the master starts `Live` at every start |
| P26 | Max fills per session | PORT | **yes** (L11) | `RiskLimit` gains `MaxFillsPerSession` (28 bytes), `WorkingRisk` gains `FillsThisSession` and `WorstWorkingFills` (24 bytes) and renames its worst fields, `ControlRiskLimit` gains the field; reason 57 renamed `TooManyFillsPerSession`; algo fills only, zeroed at `Closed`, checked after the position room for algo orders only (a manual order is never limited by fills) |
| P27 | Strategy risk limits | PORT | **yes** (L11) | New region `LocalRiskLimits` [strategy, instrument]; `RiskLimits` renamed `ServerRiskLimits`; `ControlRiskLimit` gains `StrategyId` (0 = the firm's row); the server loads strategy rows from `<strategy>/RiskLimits` and records their edits on the strategy's execution channel; the server still checks the firm's limit only |
| P28 | Strategy exposure rows | PORT | **yes** (L11) | The per-directory `WorkingRisks` region becomes `<server>/ServerWorkingRisks` (the server's, per instrument) and new `<server>/LocalWorkingRisks` (per strategy and instrument, each strategy writes its own); layout of a row unchanged |
| P29 | `OrderRisk` rows | PORT-IF (optional) | no | C# keeps them as a plain array inside the RiskLayer instead of a shared region per context; no other process ever read them |
| P30 | Names | **MUST PORT** | **yes** (L12) | `SocketHeader.ServerName/ClientName`, `ServerHeader.ServerName`, `AllocateClient.ClientName` are 256 bytes; `ServerHeader` is 305 |
| P31 | `Server` | PORT | no | A user's Pause control cancels the covered working algo orders at once, server-side; manual orders never |
| P32 | Message efficiency | **MUST PORT** (with P24) | **yes** (L13) | `Tier0` → `TierEMT`, checked on a new full-weight `EMTWeightedMessages` (row 84 → 92); a tier of 0 never applies; no-file default is the EMT only |
| P33 | Instrument header, session refusals | **MUST PORT** | **yes** (L14) | `InstrumentHeader` 64 → 128 bytes with `TradingStatusTimestamp` (int64 ns, offset 64), instrument row 128 → 256; a session refusal within 1 s of the last status change is the discarded `NotInSessionInFlight` (47), the server rewrites an exchange's bare `NotInSession` the same way |
| P34 | `Server` book updates | PORT | no | The server no longer writes `ServerHeader.Timestamp` on each book update (one line shared by every CoreGroup thread and read by every risk check); GUIs show the newest book `NicTimestamp` instead; the field stays as the simulation clock |
| P35 | Risk check, session | PORT | no | One rule for what a status allows (`RiskLayer.MaySend`): Open and Auction anything, Halted a cancel only, Closed and Unknown nothing; the server's create check uses it (was: create only while Open) |
| P36 | Server listener, connect requests | PORT-IF | no | The listener reads a connect request from its letterbox (peek), decides, and empties the letterbox just before it replies; it emptied it first, so a listener that died deciding lost the request and the client waited forever |
| C1-C23 | Mirror, Workspace, widgets, harness, Logging, simulator, a strategy's own book and quote | C#-ONLY | — | §8. Shared values they introduced: `ConnectRefusal::RemoteDesk = -7`, region `<server>/Latency` |
| R1-R8 | — | REVERTED / SUPERSEDED | — | §9. Do not port: `DeallocateOrder`, `isCreateRejectedByClient`, `HasActiveOrders`/`IsOrderActive`, client-side restart check |

**Kinds.** PORT: change the C++ code. PORT-IF: change it only if C++ has the same construct (the item says what to look
for). C#-ONLY: nothing to port. REVERTED: an earlier instruction that must not be ported, or must be undone if it was.

**One layout changed: `ServerHeader`** grew 4 bytes, from 173 to 177, for `ServerProcessId` at offset 173 (P22). No row layout changed.
`SocketHeader` is still 344 bytes, `OrderState` 64, `OrderTarget` 52, `Fill` 64,
`AheadOfOrder` 20, with every offset the same. What changed is the **meaning** of some values, one enum **name**, one new
**message on an existing channel**, and server and client **behaviour**.

---

## 1. Wire

### P1. `ConnectRefusal` (int32, new; C# `Socket/Socket.cs`, beside `ClientStatus`)

The server's connect reply is the request's `SocketHeader`, echoed back with `ClientId` filled in. `ClientId >= 0` is the
client's id, as before. A negative value is now a refusal reason:

| Name | Value | Meaning | Returned by |
|---|---|---|---|
| `NoClientIdAvailable` | -1 | no free client id (the allocators' existing "no id" return) | `AllocateClientId` |
| `ServerError` | -2 | something threw while the server decided | `PollLetterBox` |
| `AlreadyConnected` | -3 | a live process holds the name (status `Open`) | `DecideConnect` |
| `Closing` | -4 | the name's previous session is still closing; the client asks again (P9) | `DecideConnect` |
| `ReservedClientName` | -5 | the name is the server's own leaf, reserved for the ServerStrategy (strategy 0) | `ServerContext::AllocateClientId` |
| `NotReady` | -6 | the server's admission rule refused it for now: orders a previous process left are still working (P5) | `DecideConnect` via `IsClientReady` |
| `RemoteDesk` | -7 | the "server" is a C# Remote Mirror on a remote desk, not a trading server (§8, C2) | only the C# Remote Mirror. **A C++ server never returns it.** Add the value so a C++ `ClientSocket` can name it |

These are wire values: never renumber them. Name them in log and exception text (C# prints the enum name).

Also new, beside the enum:

```
class ConnectRefusedException : InvalidOperationException { ConnectRefusal ConnectRefusal; }   // thrown by Connect (P9)
delegate bool IsClientReady(int clientId);                                                      // the hook of P5
```

A C++ client may throw an equivalent exception type or return the reason; the caller must be able to tell the reasons
apart (the C# `ManualClient.Open` acts differently on `AlreadyConnected`, `NotReady` and `RemoteDesk`).

**Why:** before this, three cases got no reply at all (no free id; name already `Open`; name `Closing`/`Closed`), so the
client waited in `Connect` forever. A throw while allocating killed the listen thread.

**Verify:** §11 scenarios 1, 2, 4.

---

## 2. `ServerSocket` (C# `Socket/Socket.cs`)

### P2. `PollLetterBox` answers exactly once; `DecideConnect` decides

```
PollLetterBox():                                   // listen thread, once per pass
  1. if the server letterbox is empty: return; else take the request (header)
  2. try   DecideConnect(ref header)
     catch (any e): log; raise the Exception event with e; header.ClientId = ServerError
  3. if header.ClientId < 0: log the refusal by name; ReplyToClient(header); return
     else OpenClient(header)                       // unchanged, except it now sends the accepting reply through ReplyToClient (P3)

DecideConnect(ref header):
  1. header.ClientId = -1                          // a request never chooses its own id
     header.ClientId = AllocateClientId(header)
     if header.ClientId < 0: return                // the allocator's own reason (P10)
  2. status = clientHeaders[header.ClientId].Status
     if status == Open:                 header.ClientId = AlreadyConnected; return
     if status == Closing or Closed:    header.ClientId = Closing;          return
  3. if IsClientReady is set and !IsClientReady(header.ClientId):
                                        header.ClientId = NotReady;         return
  4. if status == Disposed: CreateClient(header); then fire ClientAllocated(header)
     // Detached: reuse the existing socket, keeping its ring and this side's read cursors, as before
```

- **Step 1** forces the request's `ClientId` to -1 before allocating. A request could otherwise ask for another client's id
  and take its slot. `Server::LoadClients` still passes a stored id, because it calls `AllocateClientId` directly, not
  through the letterbox.
- **Step 2:** `Closing` and `Closed` are refused, never opened: opening there would swallow the close in flight (the close
  is finished on this same thread by `PollPids`).
- **Step 4 order changed:** the socket is built **before** `ClientAllocated` fires (it was the reverse). A failed build no
  longer announces a socket that does not exist, and a retry does not announce twice (the C# logging server throws
  "already subscribed" on a second announce). It is the order `LoadClients` already used. The event's comment now reads:
  "at `ClientAllocated` time the socket exists but no process is attached to it yet".

**Why:** a client must always hear an answer, and the thread that notices dead clients must never die on one bad request.

**Verify:** §11 scenarios 1, 2, 4, 7.

### P3. `ReplyToClient` empties a dead client's leftover reply

Used by the refusal path in `PollLetterBox` and by `OpenClient` (which used to inline the same store loop).

```
ReplyToClient(header):
  open the client's letterbox (name = header.ClientName) for write
  while !TryStore(header):
     if TryPeek(out leftover) and !ProcessId::IsAlive(leftover.ClientProcessId): TryEmpty()
     sleep 1 ms
```

`ProcessId::IsAlive` treats a pid of 0 or below as dead (C# commit `8a8bffc`, already in the baseline).

**Why:** on Linux a client that died between the server storing its reply and reading it leaves the reply in its region.
The next reply to that name spun here forever and blocked the listen thread: no more connects, no dead-client detection,
no cancels on close. Only the listen thread stores into a client's letterbox, so the box holds either that dead reply or
nothing.

**Verify:** §11 scenario 5 (Linux only).

### P4. The listen loop never dies

Each pass of the listen thread is:

```
try { PollPids(); PollLetterBox(); }
catch (e) { log "<server>.Listen: e"; raise the Exception event with e }
sleep 1 ms
```

This also covers a throw from a `ClientOpened` / `ClientClosed` handler (the server's `OnClientClosed` runs
`TryCloseOutOrders`, P6). The outer catch never replies; only P2's inner catch does, so a request is never answered twice.
It extends the "read loops never die" rule of `cpp_alignment_report_2026-10-04.md` §2.7 to the listen loop.

**Verify:** §11 scenario 6.

### P5. Hook `IsClientReady`

```
ServerSocket field:  IsClientReady? IsClientReady;      // unset means always ready
```

- Asked only when no live process holds the name (status `Detached` or `Disposed`), never for an `Open` name.
- False answers `NotReady` (P2 step 3).
- The trading server sets it in its constructor, beside `AllocateClientId` / `DeallocateClient`:
  `_serverSocket.IsClientReady = IsClientReady;` with `Server::IsClientReady(clientId) => TryCloseOutOrders(clientId)` (P6).
  The C# logging server and the C# Remote Mirror do not set it.

Resulting table for a connect under a name:

| Name's status | Answer | The name's orders |
|---|---|---|
| `Open` (connected and trading) | `AlreadyConnected` | never touched |
| `Closing` / `Closed` | `Closing` | `OnClientClosed` is already closing them out |
| `Detached` / `Disposed`, `TryCloseOutOrders` returns true | accepted | nothing left waiting on the exchange |
| `Detached` / `Disposed`, `TryCloseOutOrders` returns false | `NotReady` | closed out again: the cancels are re-sent |

It runs on the listen thread, where `OnClientClosed` → `TryCloseOutOrders` already runs, and no live process writes the
client's rows at that point. So `TryCloseOutOrders`'s `RecoveryWrite` of the target row has a single writer, as it
assumes.

**Behaviour change, accepted (decided 2026-10-07):** every refused attempt re-sends the cancels for what is still working
and lifts each such target's `Seq` by 1,000,000 again. Not capped: the retry rate is set by whoever retries (a person, the
C# `ManualClient.Open` once a second for up to 5 s, the C# Local Mirror at most every 3 s).

**Why:** the rule "a client may not start while its previous process's order is still working" moves from the client
constructor to the server (P11). The server is the one place that sees both the client's target rows and its own state
rows, and it can re-send the cancel.

**Verify:** §11 scenario 3.

---

## 3. `Server` (C# `Provider/Server.cs`)

### P6. `TryCloseOutOrders` (was `CancelAllOrders`)

Renamed, because it now returns whether the client is closed out: true once nothing of the client's waits on the
exchange. `HasActiveOrders` and `IsOrderActive` from the 2026-10-07 drafts are folded into it (§9, R3): one walk, one read
of each row per slot. Called from two places: `OnClientClosed` (return value ignored) and `IsClientReady` (P5).

```
bool TryCloseOutOrders(clientId):                         // listen thread only
  isClientDrained = IsClientDrained(clientId)             // P7
  isClosedOut = true
  for localIndex in 0..63:
    // Step 1: is this slot's order working?
    orderId = OrderId{ ClientId = clientId, LocalIndex = localIndex }
    targetEntry = OrderTargets[orderId]
    if targetEntry is empty: continue                     // never written
    target = plain copy of the target row                 // no seqlock: its writer, the client, is gone and may have died mid-write
    state  = seqlock TryRead of the OrderStates row       // waits out a write in progress: the CoreGroup thread is alive and may be
                                                          // writing this order's ack or fill now; an unwritten row reads as zeros (OrderId 0)
    isSameOrder        = state.OrderHeader.OrderId == target.OrderHeader.OrderId
    isWorking          = isSameOrder ? state.OrderStateStatus == Active
                                     : target.OrderTargetStatus == Active
    isStuckInTornWrite = targetEntry.Seq is odd           // the client died mid-write
    if !isWorking and !isStuckInTornWrite: continue

    // Step 2: stamp the cancel in; keep it Active while the exchange may hold the order; send it if working
    isAwaitingExchange = isWorking and (isSameOrder or !isClientDrained)
    isClosedOut &= !isAwaitingExchange
    target.OrderTargetStatus = isAwaitingExchange ? Active : Done
    target.OrderTargetAction = Cancel
    target.OrderHeader.Seq  += 1_000_000
    target.OrderHeader.NicTimestamp = Clock.Now
    RecoveryWrite(targetEntry, target)                    // re-bases an odd seq (existing primitive)
    if isWorking: EnqueueOrderTarget(target)              // that instrument's CoreGroup injection queue, as before
  return isClosedOut
```

What changed, and why:

1. **"Working" is decided by the server's row once that row is about this order** (same `OrderId`), and by the client's
   target row only before that (a Create the server has not processed yet). The old test was "state Active OR target
   Active". But `CancelAllOrders` itself stamps the target `Active` and no server code ever sets it back (only a live
   client does, and that client is the one being refused). So a process that died with a working order was refused
   `NotReady` forever, even after the exchange had cancelled the order and the state row read `Done`; and each refusal
   queued another cancel for an already-closed order. Side effect: no cancel is sent any more for an order whose state row
   is already `Done`.
2. **A Create the server never read is closed out.** Its target row is `Active` while the state row still holds the slot's
   previous order (`isSameOrder` false). With the client gone, its ring is never read again (reads stop at `Detached`), so
   that Create can never reach the exchange. The cancel sent for it is refused (the state row is another order's), and
   before this change nothing marked the target back, so the name was refused `NotReady` for the rest of the week. Now its
   target is stamped `Done` once the client is drained (P7), and it no longer counts as working. The cancel is still sent:
   a CoreGroup thread may be half-way through that very Create at the close, and then the cancel finds its order.
3. **A target row left mid-write (odd seq) is repaired even when its slot is not working.** Before, only working slots
   were `RecoveryWrite`n, so a torn idle row stayed odd: readers skipped it forever, and the next process's seqlock on that
   slot ran inverted. It is stamped `Done` with no cancel sent: its torn `OrderId` may name no instrument, and the
   instrument lookup in `EnqueueOrderTarget` would throw.
4. **The state row is read through the seqlock** (`TryRead`), not plainly: a torn read of a row the CoreGroup thread is
   writing could skip a live order. Waiting is safe here because that row's writer is alive. (The target row is read
   plainly because its writer is the gone client: spinning on a row a dead process left mid-write would never end.)

**P6 needs P14 first (or in the same change).** The server never writes an `OrderState` row with a full `Write`: the
Create branch (`NewInFlight`) and `OnOrderState` both edit it under the lock (`AcquireLock`, field stores, `ReleaseLock`),
which never sets the row's `Magic`/`Length`. The C# slot `TryRead` returns `Empty` for a row without `Magic` and leaves the
output zeroed. In C# the frame is there only because the `SharedArray` constructor stamps every row (P14). Suppose a C++
`TryRead` works the same way and P14 is not ported. Then every state row reads as zeros, `isSameOrder` is always false and
"working" is decided by the target row alone. Once the client is drained, a still-working order's target (`Active`) is
stamped `Done` and the name is admitted while the exchange may still hold the order: the double-count P11 relies on the
server to prevent. Port P14 with P6, or read the state row in a way that does not depend on the frame.

The cancel stamping itself (`Cancel`, `Seq + 1_000_000`, `NicTimestamp = Clock.Now`, `RecoveryWrite`, enqueue) is
unchanged. `Active` + `Cancel` on the target row is what the vendor's replay-on-ack reads to cancel an order that is
still `InFlight` at the exchange.

**Do not wait for the drain on the listen thread.** With the simulation clock paused the CoreGroup threads do not run, and
every connect and dead-client check would stop. A name with an unread Create simply stays `NotReady` until they run.

**Verify:** §11 scenarios 3, 8, 9.

### P7. Drain handshake (makes "the Create was never read" a proof, not a timing margin)

At a client's close, a CoreGroup thread may be part-way through a Create it read just before the client was marked
`Detached`. Until it has finished, that Create's target must keep `Active` + `Cancel` (P6 step 2). The server proves it has
finished with a request/acknowledge counter:

```
// Fields of Server
int64  drainRequest;                                   // on its own 64-byte cache line
int64  drainAcknowledgedByCoreGroupId[HighestCoreGroupId + 1];   // each on its own 64-byte cache line
int64  drainRequestAtCloseByClientId[64];              // listen thread only; 0 = never closed in this run

OnClientClosed(clientId):                              // listen thread
  drainRequestAtCloseByClientId[clientId] = atomic increment of drainRequest, returning the new value (full fence)
  TryCloseOutOrders(clientId)
  ... (the rest of OnClientClosed unchanged)

end of ReadExecution(coreGroupId):                      // each execution CoreGroup thread, once per pass
  request = atomic load (acquire) of drainRequest
  if request != drainAcknowledgedByCoreGroupId[coreGroupId]:
     atomic store (release) drainAcknowledgedByCoreGroupId[coreGroupId] = request

IsClientDrained(clientId):                              // listen thread
  for each coreGroupId in ServerHeader.CoreGroupIds, except the admin channel (0):
     if atomic load of drainAcknowledgedByCoreGroupId[coreGroupId] < drainRequestAtCloseByClientId[clientId]: return false
  return true
```

C# uses `Interlocked.Increment` for the increment, `Volatile.Read` / `Volatile.Write` for the loads and stores, and a
`[StructLayout(Size = 64)] PaddedLong` for the padding. In C++: `std::atomic<int64_t>` with `fetch_add(1, seq_cst) + 1`,
`load(acquire)`, `store(release)`, each in an `alignas(64)` wrapper.

- **Why the full fence:** a CoreGroup thread that loads the new request also sees the client `Detached`, so no later pass
  reads from it. The acknowledgement at the end of a pass covers everything that pass read.
- **Keep the injection-queue drain at the start of each `ReadExecution` pass** (as it already is). The cancels
  `OnClientClosed` enqueues are then handled at the start of the next pass, after any Create the current pass read from
  the client before its close. So the close's cancel always follows that Create: it either cancels the order or is
  refused harmlessly. That is why the cancel itself needs no wait. The drain only decides when the target may be stamped
  `Done`.
- **Hot-path cost:** one load of a line that is normally shared-clean, and a predicted branch, per pass. A store only after
  a client closed (one cache miss and one write per CoreGroup thread per close). Allocation: none.

**Verify:** §11 scenario 8.

### P8. The server's own cancels are audited on the client's channel; clients ignore them

**Server.** In `Server::ReadExecution`, where the CoreGroup's injection queue is drained, write each injected cancel to
the client's server-to-client execution channel **before** handling it:

```
while the injection queue has an OrderTarget:
   orderTarget = dequeue
   WriteToExecution(orderTarget.OrderHeader, orderTarget)   // new
   OnOrderTarget(orderTarget)
```

Before, not after: a synchronous reject from `OnOrderTarget` would otherwise reach the channel ahead of the request that
caused it. Only server-originated cancels travel this queue (`TryCloseOutOrders`), so there is no per-order cost.

**Every client.** The execution-channel read switch must accept `OrderType::OrderTarget` (11) and do nothing with it.
The C# `Client` has:

```
case OrderType.OrderTarget:   // a cancel the server sent for this client's previous process: recorded by the audit, nothing to apply
    break;
```

Before this, the C# client threw `NotImplementedException("Unknown message type")` for any unknown type. No live client
reads one in practice (they are written for a gone client, and the next process's `Recover` skips them), but the switch
must not throw if one ever is read.

**Why:** the client never sent these cancels, so nothing tapped them, and the client's audit file showed a `Done` /
`Canceled` with no cancel before it. The C# logging server taps every client channel in both directions; this puts the
cancel into that record, in order.

**Verify:** §11 scenario 10.

---

## 4. Client side (C# `Socket/Socket.cs` `ClientSocket`, `Provider/Context.cs`, `Provider/Client.cs`)

### P9. `ClientSocket::Connect` returns the id or throws the refusal

```
int Connect():
  1. no socket: throw; IsClosed: throw "ClientSocket.Connect: <name> is closed."   // was: return -1, which no caller used
  2. id = RequestClientId()
     while id == Closing: sleep 100 ms; id = RequestClientId()
  3. if id < 0: Dispose()                                                         // NOT Close (see below)
                throw ConnectRefusedException("ClientSocket.Connect: server <S> refused <C>: <ConnectRefusal name>.", reason)
     log "<C>: Connected."; return id

int RequestClientId():
  1. header.Timestamp = now (a fresh value per request); store it in the server letterbox, sleeping 1 ms while it is full
  2. wait for a reply whose ClientName, Timestamp AND ClientProcessId all equal the request's;
     empty it; return its ClientId
     (logs "Waiting for server <S>..." every 3 s; waits forever while no server listens, as before)

void Dispose():
  cancel the exit action registered in the constructor (now kept in a field)
  dispose the socket
```

- **A refusal disposes, never closes.** A refused second process maps the same rings as the live process under that name.
  `Close` writes a close message into them, which would end the live session and make the server cancel its orders.
  `Dispose` writes nothing.
- **The exit action is cancelled on `Dispose`.** The constructor registers "close this socket at process exit". It used to
  run regardless, which was the same danger for a refused socket, and it threw `ObjectDisposedException` (logged) after
  every normal `Client.Dispose`. A C++ `ClientSocket` that registers an exit close must likewise unregister it on dispose.
- **A fresh `Timestamp` per request**, so a retry never takes the reply to an earlier request. The process id is matched
  too, because `Timestamp` has only 100 ns resolution on Windows. A C++ server satisfies this by echoing the request header
  unchanged except for `ClientId` (as `DecideConnect` does).
- Callers that ignore the return value (the server's own `.server` / `.audit` links, `AlertManager`, strategy logging) are
  unchanged when accepted; where they used to hang forever on a refusal they now throw.

**Verify:** §11 scenarios 1, 2, 11.

### P10. `ServerContext::AllocateClientId` returns refusals instead of throwing

- A client named after the server (`ClientName == ServerStrategyName`, the ServerStrategy's reserved leaf): **return**
  `ReservedClientName` (was: throw).
- No free id (`ClientIds.LowestClear < 0`): **return** `NoClientIdAvailable` (was: throw). The `ServerSocket` default
  allocator and the logging server's already returned -1.
- The existing-name lookup is now `TryGetClientId(ClientName, out id)` (a behaviour-preserving helper, also used by
  `ClientContext::GetClientIdFromMap`; optional to mirror).
- Through the letterbox these reach the client as the reason (P2). A throw there used to kill the listen thread.
- **`Server::LoadClients`** (startup, from the weekly clients file) is the one direct caller. It now throws
  `InvalidOperationException("Server.LoadClients: <name> refused: <ConnectRefusal name>.")` on a negative result, so a broken
  clients file still stops startup loudly.

**Verify:** §11 scenario 4.

### P11. The client constructor no longer checks previous orders

The constructor now does, after `Connect` and building its context and `RiskLayer`:

```
_socket.Recover()        // park every read cursor at the head of the client's rings: skip what queued while away
```

and nothing else of the old startup check:

- **Delete `ThrowIfPreviousOrdersActive`.** The server refuses `NotReady` (P5) before the constructor runs, so it could never
  fire.
- **Delete the 100 ms sleep.** The server admits only once every previous order's state row is `Done`. It writes each row
  and its ring message microseconds apart on one thread, and `Recover` runs milliseconds after admission, so everything
  about those orders is already in the ring and is skipped.
- **Keep `Recover`.** Without it the new process would count queued fills twice into `WorkingRisk.Position`.
- **Delete the `OrderRisk` clear** (all 64 own rows set to `OrderRisk{}`). A validated Create already resets its slot's row
  (`RiskLayer::ValidateOrder`: `if action == Create: orderRisk = OrderRisk{}`, now commented "a slot's row may hold a
  previous order's, or a previous process's: a Create always starts it empty"), and nothing reads a slot's row before this
  process's own Create on it: amend/reduce validation and `TryClipToRiskLimit` act only on this process's working orders;
  the client's `OnOrderState` gate requires `_isOrderActive` (all false after a restart); `OnOrderRejected` requires a
  matching target; the previous orders' messages are skipped by `Recover`. **A C++ client must keep the reset-on-Create.**

Supersedes `cpp_alignment.md` "A client refuses to start while a previous process's order is still Active",
`cpp_alignment_report_2026-10-04.md` §4.6 step 1, and the "ctor-time startup check + 100 ms + Recover" item of
`csharp_alignment_report_2026-10-05.md` (§9, R4).

**Deploy order:** the server's P5/P6 must be live no later than any client drops its own check. A client without the
check, against a server without `IsClientReady`, would start while a previous order is still working and count its fills
twice.

**Verify:** §11 scenario 3.

### P12. A constructor that throws after `Connect` disposes; `Dispose` never refuses

- **Base `Client` constructor:** everything after `Connect` is inside `try { ... } catch { Dispose(); throw; }`. Same for
  the whole body of the C# `ManualClient` constructor.
- **`Client::Dispose` tolerates a half-built client:** it skips the instrument readers when that array was never built
  (`_instrumentData ?? []`) and calls `Context?.Dispose()`. It still closes the socket: here the process owns the session,
  so the close is right and it is what makes the server release the name.
- **`Client::Dispose` no longer throws when all 64 slots are active.** The guard `if (_isOrderActive.IsFull) throw` (there
  since the first commit, with no stated reason) is deleted. A client with every slot working is the one whose socket most
  needs to close: the close is what makes the server cancel its orders. In the C# Local Mirror a stand-in with 64 working
  orders threw there on every pass, stopping the Mirror for every remote desk and leaving those orders working.

**Why:** without the dispose, the server keeps the name `Open` for the life of the process and answers no second connect
under it, so a retry in the same process hung (with P2 it would instead be refused `AlreadyConnected` for the life of the
process).

**Verify:** §11 scenarios 12, 13.

### P13. PORT-IF (a C++ manual client exists): only an algo wipes its audit files in simulation

The simulation-only wipe of the client's audit folder before `Connect` now runs for an `AlgoClient` only
(`Clock.Mode == Simulation && this is AlgoClient`). A `ManualClient` (GUI) never touches audit files. Why: a GUI restarted
within one simulation run failed, because that run's logging server still holds today's audit file open. A C++ algo keeps
the wipe; a C++ manual client, if the port has one, must drop it.

2026-10-20: the constructor also no longer creates `<name>/Audit` before `Connect`; it only clears an existing one (algo,
simulation). The accepted client's `ClientContext` creates its folders. Why: a desk GUI's first try under the plain name
is refused `RemoteDesk` and left an empty `<name>_GUI0/Audit` beside the `@<machine>` one. A C++ client that pre-creates
its audit folder before connecting should drop that too.

---

## 5. Shared memory and rings (C# `Socket/Protocol.cs`, `Socket/SharedArray.cs`, `Socket/Socket.cs`, `Provider/Context.cs`)

### P14. `SharedArray` frames every row at construction; the server-header alias is deleted

**New `Protocol::Stamp(Header64* header, int length)`:**

```
Stamp(header, length):
  if atomic load of header->Magic == s_magic and header->Length == length: return
  header->Length = length
  atomic store header->Magic = s_magic          // s_magic = 0x4846542148465421
  // never touch header->Sequence
```

`Header64` is unchanged: `Sequence` u64 @0, `Magic` u64 @8, `Length` i32 @16, `ObjectType` i32 @20.

**The `SharedArray<T>` constructor stamps every row** with `Length = sizeof(T)` when the view is write-capable, as its
last step:

```
if access == Write:
   for index in 0 .. Capacity-1: Protocol::Stamp(rowHeader(index), sizeof(T))
```

- **Why:** rows the server edits under the lock (`AcquireLock`, field stores, `ReleaseLock`: order states, positions, the
  ServerStrategy allocation row) never get `Magic`/`Length` from `Write`, so `TryRead`/`Read` saw them as `Empty`. The C#
  mirror found it: it shipped no order state at all.
- **Safe for concurrent openers and live rows:** the values are constants, so concurrent stampers and writers cannot
  disagree; `Sequence` is never written, so an unwritten row (seq 0) still reads `Empty` and a live row's seqlock counter
  does not move. This holds across languages only if the C++ `Write` frames each row with the same `Magic` and with
  `Length = sizeof(T)`, as C# does. If a C++ row were framed with any other `Length`, every C# opener would rewrite it.
- **P6 depends on it:** the server's `OrderState` rows are only ever edited under the lock, so without the stamp their
  seqlock read returns `Empty` (see P6, "P6 needs P14").
- **On the CME box** the C++ server creates the regions. Every C# process that opens them (a Workspace, the Local Mirror, a
  stand-in) stamps them as it opens, because each C# context also opens every array write-capable. Port it anyway, so C++
  readers can use `TryRead` on lock-edited rows without depending on a C# process having opened the region first.

**The one-row alias over the server-header letterbox is deleted.** C# `Context` used to open a one-row
`SharedArray<ServerHeader>` over the region of the server header's `LetterBox` (as "array 0", for the old mirror). A
`LetterBox` reads `Length != 0` as "a value is posted", so stamping that region through the array view would fake a post:
clients would read a zero header, and the server's `TryStore` would fail. If the C++ port has such an alias, delete it
**before** C++ starts stamping.

**Verify:** §11 scenario 14.

### P15. A ring reader never latches closed

`ReadOnlySocket::TryRead` (both the span form and the typed form) returns `Closed` for a close message, for **that read
only**; the next read continues right after it. Delete from the reader:

- the `_isClosed` flag, `Close()` and `IsClosed`;
- the flag's clears in `Recover` and `Reset`;
- the flag checks at the top of both `TryRead`s and of `GetReadStatus`;
- the reader loop in `Socket::Close` (now only the writers close: a close is a message to the other side).

```
TryRead(out span):
  status = Protocol::TryReadFromRing(...)
  return IsCloseMessage(span) ? Closed : status

TryRead<T>(ref value):
  status = Protocol::TryReadFromRing(...)
  if IsCloseMessage(...): value = {}; return Closed
  return status
```

`WriteOnlySocket` is unchanged: `Close` writes the close message and from then on emits only close messages, until a
reconnect's `Recover` clears it.

Who decides what `Closed` means is the owner of the session, not the reader:

- **`ServerSocket`** (trading server, logging server): `Closed` requests `Open → Closing`, and every later read is gated on
  the client being `Open`. Nothing in the server changes.
- **The C# logging server's audit tap** (`SocketListener`, which reads every client channel with no `ServerSocket` in front,
  for the life of the socket): the close message is just a point in the record; it keeps reading, so a reconnect under the
  same name is audited too. If C++ has its own tap of client channels, this is what keeps it recording.

**Why:** the latch made a close permanent for the ring. The audit tap went deaf to the client-to-server direction at the
first close, so after any reconnect under the same name (a Workspace reopened, an algo restarted, a Mirror link drop) the
audit kept the server's answers but lost every order, amend and cancel the operator sent.

**Verify:** §11 scenario 15.

---

## 6. Order rows (C# `Execution/Order.cs`)

### P16. `OrderStateReason::PendingNew` is renamed `InFlight`

```
enum OrderStateReason : uint8 { Unknown = 0, InFlight = 1, Acked = 2, Fill = 3, Canceled = 4, Rejected = 5, Eliminated = 6 }
```

- **Rename only:** value 1, so shared memory and the wire are unchanged. Comment: "sent, not yet acked by the exchange (the
  server writes it; a walk shows it until the server answers)".
- **Deploy in lockstep:** the audit JSON writes enums **by name**. A C++ writer still emitting `"PendingNew"` makes the C#
  Audit Trail skip those lines silently. Audit lines written before the rename say `"PendingNew"`; text searches over them
  must use the old name.
- Rename comments too ("the server's PendingNew seed" is now "the server's InFlight seed").

**Why:** the state covers both waits (to the exchange and back); "PendingNew" named only the narrower one.

### P17. Builders on the row types (behaviour-preserving)

Three builders replace hand-copied initialisers. Port them so the call sites match; output is byte-identical.

```
// OrderState: the state of a Create the exchange has not acked yet
static void OrderState::NewInFlight(const OrderTarget& orderTarget, OrderState& orderState /*out*/):
  orderState = OrderState{}                     // header type OrderState, everything else zero
  orderState.OrderHeader       = orderTarget.OrderHeader
  orderState.OrderHeader.Seq   = 0              // Seq 0 marks a new order the exchange has not acked
  orderState.OrderProfile      = orderTarget.OrderProfile
  orderState.TimeInForce       = orderTarget.TimeInForce
  orderState.OrderStateStatus  = Active
  orderState.OrderStateReason  = InFlight

// OrderTarget: the reject that refuses this target, for these reasons, from this source
void OrderTarget::NewOrderRejected(Bitset64 reasons, OrderRejectedSource source, OrderRejected& orderRejected /*out*/) const:
  orderRejected = OrderRejected{}
  orderRejected.OrderHeader          = OrderHeader
  orderRejected.OrderTargetAction    = OrderTargetAction
  orderRejected.OrderRejectedSource  = source
  orderRejected.OrderProfile         = OrderProfile
  orderRejected.OrderRejectedReasons = reasons

// OrderState: this state ended by its Create's refusal (instance method: called on the live row, keeps its other fields)
void OrderState::NewRejected(const OrderRejected& orderRejected, OrderState& rejectedState /*out*/) const:
  rejectedState = *this
  rejectedState.OrderHeader      = orderRejected.OrderHeader
  rejectedState.OrderProfile     = orderRejected.OrderProfile
  rejectedState.OrderStateStatus = Done
  rejectedState.OrderStateReason = Rejected
```

Call sites:

| Builder | Site | Note |
|---|---|---|
| `NewInFlight` | `Server::OnOrderTarget`, Create branch, under the state row's lock | then sets `QuantityAhead` (book quantity at the price) and `OrderHeader.NicTimestamp = Clock.Now`, as before |
| `NewOrderRejected` | `Client::Reject` (source as passed), `Server::OnOrderTarget` (`Server`), the simulator's exchange (`Exchange`) | |
| `NewRejected` | `Server::OnOrderRejected`, refused-Create branch, on the live row | so the `Done` keeps `TimeInForce`, `QuantityAhead` and `ExchangeOrderId` exactly as before |

C# fills an out parameter because returning a 64-byte struct and then passing it on by reference cost an extra copy
(measured +4.7 ns for `NewRejected`, about +7 ns for `new() { ... }` in the other two). A C++ port may return by value if
its compiler elides the copy; measure if in doubt.

### P18. PORT-IF: `OrderRejected::OrderDiscarded` is a constant mask

C# replaced the static constructor that built `OrderDiscarded` with a compile-time constant (a .NET code-generation fix:
the static constructor cost every `OrderRejected` constructor a class-init check and kept `IsDiscarded` from inlining).
The set is unchanged:

| Reason | Value |
|---|---|
| `StateIsDone` | 40 |
| `CreateIsActive` | 41 |
| `CancelIsActive` | 42 |
| `TargetIsActive` | 43 |
| `TargetIsStale` | 44 |
| `TooManyActiveTargets` | 45 |
| `AlgoIsPaused` | 46 |
| `TooManyOrdersPerSecond` | 56 |

Mask: `0x01007F0000000000`. `IsDiscarded = reasons != 0 && (reasons & ~mask) == 0`.

**Check the C++ set has all eight.** `cpp_alignment_report_2026-10-04.md` found the C++ `OrderDiscarded` lacked
`TooManyActiveTargets`. If C++ builds the set at runtime, a constant is the natural C++ form too.

### P19. PORT-IF: `AheadOfOrder.Quantity` renamed `QuantityAhead`

```
struct AheadOfOrder (20 bytes, Pack = 1):
  Header<OrderType> Header   @0  (OrderType::AheadOfOrder = 15; 4 bytes)
  int32  QuantityAhead       @4  (was Quantity)
  uint64 ClientOrderId       @8
  int32  QuantityBehind      @16
```

Layout and values unchanged. In C# it travels only the simulator's exchange-to-server queue and is never written to an
audit file, so no lockstep is needed. Rename it in C++ (field and constructor parameter) for one name per concept; if C++
serialises it by field name anywhere, deploy the rename with that reader.

---

## 7. Context

### P20. PORT-IF (C++ has one process-wide spread-leg lookup): `LeggedHeader::GetLegHeader`

- It is set only by the **first** `ServerContext` created in the process (`GetLegHeader ??= id => GetInstrumentHeader(id).Read()`),
  never by a `ClientContext`.
- `ServerContext::Dispose` clears it when it is its own (`if GetLegHeader.Target == this: GetLegHeader = null`), so a test
  that starts another server in the same process takes it over.

**Why:** every context used to set it to itself, so it pointed at the newest one. In the C# Local Mirror that is the last
stand-in started; once that stand-in closed, the next spread lookup went through its disposed context: an
`ObjectDisposedException` (a remote spread allocation silently dropped, a spread reject alert naming `UnknownSymbol_<id>`),
and a lookup racing that `Dispose` could read unmapped memory and crash the process. All contexts of one server map the
same header array, so the answer is the same from any of them. A C++ process with one server context for its whole life
has nothing to change; one that creates and destroys client contexts while running does.

### P21. PORT-IF (the C++ server validates or parses client names): GUI names

Client names the C++ server now sees (all from C# Workspaces and stand-ins):

- `<principal>_GUI<n>` with `n` from 0 to 7, where the principal is a strategy's name or the server's (server workspace).
  Was `<principal>_GUI`. The first GUI's folder therefore moves from `_GUI` to `_GUI0`. A mid-week deploy's `LoadClients`
  still holds the old `_GUI` name's client id until the weekly clients file is emptied on Monday.
- On a remote desk: `<principal>_GUI<n>@<machine>` (Windows machine names, up to 15 characters). These connect to the C++
  server as stand-ins on the CME box (§8, C1).
- A name is at most 256 characters including its folder path (128 before P30).

What the C++ server must do: accept these names. Region names are sanitised the same way on both sides: every character
outside `[A-Za-z0-9_.-]` becomes `_` (C# `Tools.Sanitize`, written to match C++ `isalnum` in the "C" locale), so `@` maps
to `_`. Consequence to know about (no action): `X_GUI0@DESK` and a client literally named `X_GUI0_DESK` would map to the
same shared-memory regions. The reserved-name check (P10) is unaffected: `<server>_GUI<n>` is not the server's leaf.

### P22. `ServerHeader.ServerProcessId` (C# `Provider/Allocate.cs`, `Provider/Context.cs`; C++ `Provider/Allocate.hpp`)

```
struct ServerHeader (Pack = 1, 177 bytes; was 173):
  ... every field up to Persistance unchanged (Persistance: uint8 @172)
  int32 ServerProcessId   @173   // new: the process id of the server that published this header
```

- **Who sets it:** the code that publishes the header into its `LetterBox` (C# `ServerContext::Connect`, which already
  reserves the ServerStrategy's client id there), with the current process id (`getpid()`), so no host can forget it. A host
  that builds the header leaves it 0.
- **Update the size check** (C# throws unless `sizeof(ServerHeader) == 177`; a C++ `static_assert` should match).
- **Who reads it:** the C# Local Mirror reads it once at startup and exits as soon as that process has exited
  (`ProcessId::IsAlive`, every pass), and a C# Workspace on the CME box shows "Disconnected – server stopped" once it has
  exited. **A C++ header that leaves it 0 makes the Local Mirror exit the moment it starts, and every Workspace on the box
  show "Disconnected".**
  The C++ server's `main` is to start the Local Mirror **after it has loaded its clients and instruments** (`LoadClients`,
  `LoadInstruments`), not merely after posting the header, as `Mirror <absolute path of its MirrorConfig.json>` (with no
  argument it reads `MirrorConfig.json` in its working directory). Why: on a server restart the remote desks rebuild their
  Workspaces on the first snapshot the new Local Mirror publishes, and a snapshot taken before the instruments are loaded
  has none. One started before any header waits until a header is posted, and one started on a dead run's header exits at once. On a remote desk's copy the field holds the CME
  box's process id, so it must never be tested against local processes.
- **Accepted residual: a bare process id.** If a dead server's id has been given to another process by the time of the
  restart, the refusal below reads it as alive and names that process as "already running". C# accepts this (Linux ids
  wrap slowly: the CME box passed 3.4 million since its July boot). The fix, if ever needed, is the start time stamped
  beside the id, a further layout change.
- **The refused post names its case** (C# `ServerContext::Connect`; port it to wherever C++ posts the header). The post
  fails while the previous run's header is still in the `LetterBox` (nothing empties it, and it stays while any process maps
  the region). Read the posted `ServerProcessId` with a plain read (no seqlock wait), dispose the box, and throw:
  `"ServerContext.Connect: <server> is already running as process <pid>; stop it before starting another"` when that pid
  is alive, otherwise `"ServerContext.Connect: <server>'s previous server (process <pid>) has exited, but other processes
  still map its shared memory; stop its clients (Local Mirror, algos, Workspaces) and start again"`. **Never overwrite a
  dead run's header** (declined 2026-10-13): the server would start on that run's order rows, rings and allocations, and
  every client still running would be read by no one.
- **Why:** nothing in shared memory identified the server run, so nothing could tell a dead server from a live one: a
  Local Mirror outliving the server kept the regions mapped, which blocked the restart with an unexplained error.

**Verify:** §11 scenario 18.

### P23. `SideByPrice64::TrySetQuantity`: a delete of a price better than the best is a no-op (C# `Data/MarketByPrice.cs`)

The 64-slot ring is indexed from the best, so a price 1 to 63 ticks **better** than the best shares its slot with a price
1 to 63 ticks **worse**. A delete (quantity 0) for such a better price, which feeds do send, ran the normal delete on that
slot: it cleared the worse, real level and reported delta 0. A zero delta is not broadcast, so the server's book lost the
level while every client kept it. Example: best bid 13230, 13190 resting; a delete for 13254 wiped 13190.

```
TrySetQuantity(ticks, quantity, out delta):
  ... bestOffset, isNewZero, isBetter computed as before
  if isBetter and isNewZero: delta = 0; return false        // new, before the far-worse check
  ... far-worse check unchanged
  if isBetter and bestOffset <= -Capacity:                    // far-better: its own "if isNewZero: ignore" is deleted (covered above)
  ... rest unchanged
```

- **Live impact:** the C++ server applies exchange market data through this type, so it can lose a level on a stray
  better-price delete and its clients keep it: books that differ until that price is set again.
- **Cost (C#, JIT, dev PC):** about +1 ns per update, no allocation. Measure the C++ build.
- No layout or wire change; no lockstep.

**Verify:** §11 scenario 19.

### P24. The server owns message efficiency; groups come from CME's security group (C# `Data/Instrument.cs`, `Data/InstrumentDetails.cs`, `Provider/Context.cs`, `Provider/Server.cs`, `Execution/Order.cs`, `Execution/RateLimit.cs`)

Each product group has one shared row in `<server>/MessageEfficiency`; strategies count into it. Before, every client
scanned for its group's row, claimed an empty one (two clients could claim the same), loaded the file, flipped the day on
the first instrument it allocated, and appended the row at each close and at exit, so the file got one copy per process.
Now the server does all of it, and the group is CME's security group (MDP3 tag 1151), not the root.

**Port all of it: P24 is not C#-only.** It replaces any earlier decision, in a C++-side review, that message efficiency
stays C#-only. C# no longer has a client that claims, loads or ends the day of a row: on a C++ server without P24 every C#
strategy counts into row 0, which no server has loaded: every group's counts mix in one row, under no tiers, and nothing is
ever written to the files. (The counts are records only: `Client` calls `Send` and ignores its result, so nothing throttles
on them today, in C# or C++.) The port has five parts:
1. The `MessageEfficiency` row type, byte for byte, with its JSON line (layout below).
2. The two `InstrumentHeader` fields.
3. The server claims and loads each group's row at allocation and stamps `ProductGroupId`.
4. The server ends the day on `Closed`, in CME local time, and posts the ended row to the audit channel; at shutdown it
   posts every row.
5. **CME change:** the C++ code that builds instrument headers (the CME security-definition path; `BookBuilder` already
   reads tag 1151 as `SecurityGroup`) sets `ProductGroupRoot` from it. Until it does, allocation refuses every instrument
   (an empty `ProductGroupRoot` throws in C#).

Counting stays in the clients: a strategy calls `Send` on every order action and `OnFill` on every fill, on the row
`header.ProductGroupId` names. A C++ strategy, if there is one, does the same; the server never counts.

**The row, 92 bytes since P32 (84 before), `Pack = 1`** (C# `Execution/RateLimit.cs`; offsets measured):

| Offset | Type | Field | Notes |
|---|---|---|---|
| 0 | `Header<OrderType>` (4) | `Header` | `Type = 18`; the other 3 bytes zero |
| 4 | .NET `DateTime` (8) | `TradeDate` | uint64: ticks of 100 ns since 0001-01-01 in the low 62 bits, `Kind` in the top 2 (0 here: local, unspecified) |
| 12 | .NET `TimeSpan` (8) | `TradeTime` | int64 ticks of 100 ns |
| 20, 28, 36, 44 | `{ int32 DailyRawMessages; int32 Benchmark; }` (8 each) | `TierEMT`, `Tier1` … `Tier3` | `TierEMT` was `Tier0` (P32) |
| 52 | `char[4]` | `ProductGroupRoot` | zero-padded |
| 56 | int32 | `ProductGroupId` | |
| 60 | int32 | `RawMessages` | |
| 64 | double | `WeightedMessages` | |
| 72 | double | `InverseQuantityTraded` | `1 / QuantityTraded`, 1 when nothing traded |
| 80 | int32 | `QuantityTraded` | |
| 84 | double | `EMTWeightedMessages` | P32: the EMT score, as `WeightedMessages` without the overnight ×0.1 |

The JSON line, as a group's file holds it (one line per record; `Efficiency` and `EMTEfficiency` are computed, written,
never read):

```
{"Efficiency":0,"EMTEfficiency":0,"Header":{"Type":"MessageEfficiency"},"TradeDate":"0001-01-01T00:00:00","TradeTime":"16:00:00","TierEMT":{"DailyRawMessages":1000000,"Benchmark":500},"Tier1":{"DailyRawMessages":150000,"Benchmark":40},"Tier2":{"DailyRawMessages":100000,"Benchmark":80},"Tier3":{"DailyRawMessages":50000,"Benchmark":120},"ProductGroupRoot":"6E","ProductGroupId":-1,"RawMessages":0,"WeightedMessages":0,"InverseQuantityTraded":1,"QuantityTraded":0,"EMTWeightedMessages":0}
```

A loaded line missing `Header` (written before 2026-10-13) still loads as type 18; a line's `ProductGroupRoot` and
`ProductGroupId` are overwritten by the server after loading. `GetMaxLimits` sets every tier to `int.MaxValue`;
`GetMinLimits` sets `TierEMT` to 1,000,000 / 500 and the other tiers to 0 (P32).

```
Reset(local):                          // local = CME local time ("Central Standard Time", DST observed)
  if local >= TradeDate + TradeTime:
    TradeDate = local.Date                                        // since 2026-11-23, see the note below (was: local.Date + 1 day)
    if local >= TradeDate + TradeTime: TradeDate = TradeDate + 1 day
    RawMessages = 0; WeightedMessages = 0; EMTWeightedMessages = 0
    QuantityTraded = 0; InverseQuantityTraded = 1
    return true
  return false

IsApplied(tier, raw):  tier.DailyRawMessages > 0 and raw > tier.DailyRawMessages      // a tier of 0 is one the group lacks
IsWithin(tier, raw, efficiency): not IsApplied(tier, raw) or efficiency < tier.Benchmark
GetMEPTier(raw): raw > Tier1.DailyRawMessages ? Tier1 : raw > Tier2.DailyRawMessages ? Tier2 : Tier3

CanSend(action, weighter, out raw, out weighted, out emtWeighted):
  raw = RawMessages + 1
  weighted    = WeightedMessages    + weighter.Weight(action)       // amend 1, cancel 3, new 0; ×0.1 outside 07:00-16:00 CT
  emtWeighted = EMTWeightedMessages + weighter.EMTWeight(action)    // amend 1, cancel 3, new 0; every hour
  return IsWithin(TierEMT, raw, emtWeighted * InverseQuantityTraded)
     and IsWithin(GetMEPTier(raw), raw, weighted * InverseQuantityTraded)
     or action == Cancel
Send(action, weighter):    canSend = CanSend(...); store raw, weighted, emtWeighted; return canSend   // always counts
OnFill(quantity):          QuantityTraded += |quantity|; InverseQuantityTraded = 1.0 / QuantityTraded

CMEGetWeightedMessage.Weight(action):  Create 0, Cancel 3, anything else 1; times 0.1 outside 07:00-16:00 CME local
```

```
InstrumentHeader (64 bytes, unchanged size):
  offset 7:  int8  ProductGroupId   // was reserved. -1 until the instrument is allocated, then its MessageEfficiency row
  offset 60: char[4] ProductGroupRoot  // was reserved. tag 1151 from the security definition: NQ for MNQ, RY for RTY/M2K,
                                    // NK for NKD/MNK, BF for BTC/MBT, EZ for ETH/MET, MS for MES. Zero-padded.

enum OrderType : uint8 { ..., WorkingRisk = 17, MessageEfficiency = 18 }
struct MessageEfficiency (Pack = 1) {                 // the shared row: 84 bytes, was 80
  Header<OrderType> Header = MessageEfficiency;       // new, offset 0; every other field moves 4 bytes on
  ...                                                 // ProductGroup renamed ProductGroupRoot; layout otherwise unchanged
}

building a header (feed):          header.ProductGroupRoot = security definition tag 1151 (must not be empty)
ServerContext::OnInstrumentHeader: header.ProductGroupId = -1            // beside InstrumentId = -1
ServerContext::AllocateInstrument: header.ProductGroupId = AllocateProductGroupId(header)   // beside the risk-limit/position loads
AllocateProductGroupId(header):
  if header.ProductGroupRoot empty: throw
  for each row from 0 while not empty: if row.ProductGroupRoot == header.ProductGroupRoot: return row id
  claim the next empty row (throw if none): load the last line of <server>/MessageEfficiency/<group>.messageefficiency
    (else Min limits live, Max in simulation), ProductGroupRoot/ProductGroupId set, Reset(local now), Write; return its id

Server::OnTradingStatusUpdate(update):            // after writing the status byte and broadcasting, as before
  if update.TradingStatus == Closed:
    row = MessageEfficiency[header.ProductGroupId]; copy = row
    if row.Reset(local exchange time of the update) and realtime: WriteToAudit(header.CoreGroupId, copy)

Server::Dispose():
  ... server socket and instrument data disposed, as before
  if realtime: for each non-empty row: WriteToAudit(Admin, row)    // new, just before the audit link is disposed
  ... audit link disposed, as before

Client: GetInstrument no longer allocates a product group; Instrument::ProductGroupId reads header.ProductGroupId.
  Delete the client's AllocateProductGroupId (scan, claim, load), its Closed handler and every append.
```

- **Why `Reset`'s result gates the post:** every instrument of the group closes; the first resets the row, the rest find
  the day already ended, so the group's file gets one line per close.
- **Why a plain read** (no seqlock) for both copies: a client that died mid-write must not hang the close or shutdown.
- **Why `Dispose` posts after the server socket:** the admin thread, the audit admin channel's other writer, has stopped.
  The C# Logging drains a link on close, so rows written before the close message reach the files.
- **A JSON load must run the row's field initialisers** (the header); C# gave `MessageEfficiency` a parameterless
  constructor for this. Lines written before the header existed have no `Header` key.
- **The array is written by both sides:** the server claims, loads and resets rows; strategies count. Map it writable in
  the server.
- **Hot-path cost:** at a `Closed` only, one row copy, one time-zone conversion and at most one audit write. A client's
  per-order count now reads `ProductGroupId` from the header instead of a field on its own object: one load.
- **File names follow the group:** a group whose code is not its old root (RY, NK, BF, EZ, MS) starts a new file.
- **`MessageEfficiency.ProductGroup` is renamed `ProductGroupRoot`** (layout unchanged), so the files' JSON key changes. A
  line written before the rename still loads: the server sets the field itself after reading the line.
- The C# Logging appends the posted row and sorts it at the high-water mark; nothing to port unless C++ has its own Logging.

**Verify:** two clients allocate MNQ and NQ: both headers carry `ProductGroup` NQ and the same `ProductGroupId`; one row
exists. In Realtime, close the NQ session: one line in `NQ.messageefficiency` with the closing day's counts, and the row
starts the next day; stop the server: one more line per group.

### P25. A second algo switch: the server's master per instrument (C# `Provider/Context.cs`, `Provider/RiskLayer.cs`, `Provider/Server.cs`, `Provider/Position.cs`, `Strategy/Algo.cs`; 2026-10-15)

An algo order passes only while two switches are both `Live`: the strategy's own (`AlgoStatus` on its row in
`LocalPositionHeaders`) and the server's master for the instrument (`AlgoStatus` on the instrument's row in
`ServerPositionHeaders`). A server workspace's Pause/Resume turns the master.

```
IsAlgoLive(strategyId, instrumentId) = LocalPositionHeaders[strategyId, instrumentId].AlgoStatus == Live
                                       and ServerPositionHeaders[instrumentId].AlgoStatus == Live

RiskLayer::ValidateOrder (server and client):
  if not cancel and IsAlgoOrder and not IsAlgoLive(strategyId, instrumentId): reject AlgoIsPaused   // was: own row only

Server::OnControlAlgoStatus(strategyId, instrumentId, status):
  if strategyId == ServerStrategyId (0):        // a server workspace: the master switch
    ServerPositionHeaders[instrumentId].AlgoStatus = status (timestamps now); WriteToAudit(coreGroup, that row)
  else:                                          // as before
    LocalPositionHeaders[strategyId, instrumentId].AlgoStatus = status; WriteToExecution(strategyId, coreGroup, that row)

ServerContext::AllocateInstrument: ServerPositionHeaders[instrumentId].AlgoStatus = Live   // every start, whatever the file says
```

- The master never writes a strategy's row. A refusal for `AlgoIsPaused` alone is already discarded (never sent, never
  auto-pauses), so turning the master off and on leaves every strategy's own switch as it was.
- C# algos read both rows (they map `ServerPositionHeaders` read-only now). A C++ algo, if there is one, does the same.
- No layout change: `ServerPositionHeaders` is the same array (the C# array ids, C# Mirror only, are listed under C3).
- **Hot-path cost:** one byte more per algo order check; reading the server row from a client costs the server's next fill
  write on that row a cache-line transfer.

**Verify:** two strategies trading one instrument; pause it from a server workspace: both algos stop sending, their own
`AlgoStatus` stays `Live`, the server row shows `Paused`; resume: both trade again. Restart the server: the master is `Live`.

### P26. Max fills per session (C# `Execution/Order.cs`, `Provider/Allocate.cs`, `Provider/RiskLayer.cs`, `Provider/Server.cs`, `Provider/Client.cs`; 2026-10-15)

A new limit caps the lots filled on an instrument in one session, buys and sells both counted.

```
OrderRejectedReason 57: TooManyOrdersPerSession -> TooManyFillsPerSession      // same value; audit JSON writes it by name

RiskLimit (Pack 1, 28 bytes): Header@0 InstrumentId@4 Timestamp@8 MaxOrderQuantity@16 MaxPositionQuantity@20
                              MaxFillsPerSession@24 (new; GetMaxLimits int.MaxValue, GetMinLimits 0)
WorkingRisk (Pack 1, 24 bytes): Header@0 Position@4 WorstWorkingLongQuantity@8 WorstWorkingShortQuantity@12   // renamed from WorstLong/ShortWorkingQuantity
                                FillsThisSession@16 (new, >= 0) WorstWorkingFills@20 (new, >= 0: working algo worst, both sides)
ControlRiskLimit: ... MaxPositionQuantity, MaxFillsPerSession (new, last)

RiskLayer::OnFill:        under the row lock, Position += q; FillsThisSession += fill.OrderId.IsAlgoOrder() ? |q| : 0
                          // a manual fill (ClientId != StrategyId) never counts, on the server too
RiskLayer::OnSessionClosed(instrumentId): under the row lock, FillsThisSession = 0
Server::OnTradingStatusUpdate: on Closed, after EndMessageEfficiencyDay, riskLayer.OnSessionClosed(instrumentId)
Server::OnControlRiskLimit: also copies MaxFillsPerSession

ApplyWorstQuantityDelta, per leg, beside the WorstWorkingLong/Short update:
  WorstWorkingFills += orderId.IsAlgoOrder() ? legMagnitudeDelta : 0

GetAbsAllowedOrderQuantity(target, isFillsRoom, isWithinLimit), per leg:
  room = isFillsRoom ? MaxFillsPerSession - FillsThisSession - WorstWorkingFills
       : (as before, the position room)
ValidateOrder: after the position room check (PositionExceedsRiskLimit),
  if IsAlgoOrder: the fills room check -> TooManyFillsPerSession          // a manual order never
TryClipToRiskLimit: the smaller of the two rooms
```

- Strict: every working algo lot on both sides is assumed to fill; an order may carry its current worst plus the room, so
  an amend is measured by its delta.
- **A manual order is never limited by fills:** its fills do not count, its working lots take no fills room, and it is
  never refused 57. Why: the operator exits a runaway algo that used up the fills by hand, and that exit must go through.
- Never persisted: a server restart starts the count at 0 (accepted).
- A `.risklimit` line without `MaxFillsPerSession` loads 0, refusing every order until the limit is set.
- C# deleted its simulation-only discard of a refusal for 57 alone; if C++ has the same carve-out, delete it.
- **Hot-path cost:** one more add per fill, one more leg loop per order check and per clip.

**Verify:** limit 10, a working buy of 4 and sell of 4: a new buy of 3 is refused `TooManyFillsPerSession` (4 + 4 + 3 > 10),
of 2 accepted; fill 6 of them, then a `Closed`: `FillsThisSession` is 0. With the algo's fills at the limit, a manual sell
is accepted, its fill leaves `FillsThisSession` unchanged, and a manual resting buy of 50 leaves the algo's room as it was.

### P27. Strategy risk limits: the firm's limit is the master (C# `Provider/Context.cs`, `Provider/Server.cs`, `Provider/Allocate.cs`, `Execution/Order.cs`, `Provider/Client.cs`; 2026-10-15)

Each strategy gets its own limits per instrument. The strategy's own `RiskLayer` checks them against its own exposure; the
server keeps checking the firm's limit against the firm's exposure, and never reads a strategy's limit.

```
Regions: <server>/RiskLimits -> <server>/ServerRiskLimits                 // renamed, per instrument, the firm's
         <server>/LocalRiskLimits, RiskLimit x (ClientIds x InstrumentIds), index clientId * InstrumentIds + instrumentId  // new
ControlRiskLimit: Header, ClientId, StrategyId (new, after ClientId), InstrumentId, MaxOrderQuantity, MaxPositionQuantity, MaxFillsPerSession

Server::OnControlRiskLimit(c):
  row = c.StrategyId == ServerStrategyId (0) ? ServerRiskLimits[c.InstrumentId] : LocalRiskLimits[c.StrategyId, c.InstrumentId]
  copy the config fields under the row lock; Timestamp = now
  StrategyId 0: WriteToAudit(coreGroup, row)          // Logging appends <server>/RiskLimits/<symbol>.risklimit, as before
  otherwise:    WriteToExecution(StrategyId, coreGroup, row)   // Logging's tap appends <strategy>/RiskLimits/<symbol>.risklimit

ServerContext::AllocateInstrument(clientId, instrumentId): LocalRiskLimits[clientId, instrumentId] = the file's last line
  (<client directory>/RiskLimits/<symbol>.risklimit), or with none GetMaxLimits in a simulation, GetMinLimits in realtime
```

- The server's own `RiskLayer` is unchanged: it reads `ServerRiskLimits`. A C# strategy reads its `LocalRiskLimits` row. A
  C++ strategy, if there is one, does the same.
- A client receives a `RiskLimit` (16) on its execution channel and ignores it (it is there for the audit tap). A C#
  client that predates this throws `NotImplementedException("Unknown message type")`: see L11.
- Manual orders and strategy 0 (the ServerStrategy) get the firm's limit only.
- **Hot-path cost:** none on the server.

**Verify:** firm limit 10, strategy X's 4: X's algo targeting 5 sends 4; from X's workspace raise X's limit to 6: the row
changes, `<X>/RiskLimits/<symbol>.risklimit` gets the line, the server's file does not.

### P28. Strategy exposure rows move under the server's name (C# `Provider/Context.cs`; 2026-10-16)

Each context's `WorkingRisk` rows were one region per context, under its own directory (`<directory>/WorkingRisks`). A
remote desk could not see a strategy's, because the Mirror copies only the server's regions. Now, named like the
position rows:

```
<server>/WorkingRisks (the server's, per directory)  ->  <server>/ServerWorkingRisks, WorkingRisk x InstrumentIds   // same slot, same rows
<strategy>/WorkingRisks (each strategy's)            ->  <server>/LocalWorkingRisks, WorkingRisk x (ClientIds x InstrumentIds),
                                                        index clientId * InstrumentIds + instrumentId              // new
```

- The server writes `ServerWorkingRisks` (seeded at `AllocateInstrument`, as before). Each strategy writes its own rows of
  `LocalWorkingRisks` (reseeded at its start, then moved by its RiskLayer), the way it writes its `OrderTargets`. New: the
  server seeds a strategy's row once, when it allocates the instrument to the strategy:
  `AllocateInstrument(clientId, instrumentId)`: LocalWorkingRisks[clientId, instrumentId] = WorkingRisk { Position = that strategy's position row's Quantity }
  so the row is readable before the strategy first runs (after a server restart replays the allocations). The region is
  therefore writable by the server and by each strategy; the writes never overlap (the server seeds before it replies).
  The C++ server creates both regions; a C++ strategy, if there is one, writes its own rows there.
- `WorkingRisk` itself is unchanged (24 bytes, P26). The RiskLayer logic is unchanged: each side moves its own row.
- **Hot-path cost:** none on the server. A strategy's row now sits in the server's region, one row per cache-line pair as
  before.

**Verify:** with a strategy trading, a remote desk's strategy workspace shows that strategy's Position, FillsThisSession
and worst-working columns, equal to the box's.

### P29. PORT-IF (optional): `OrderRisk` rows leave shared memory (C# `Provider/RiskLayer.cs`, `Provider/Context.cs`; 2026-10-16)

The per-order `OrderRisk` rows were a shared region per context (`<directory>/OrderRisks`, one row per order slot). Only
the RiskLayer of that process ever read or wrote them, and no other process needed them, so C# now keeps them as a plain
array inside its `RiskLayer` (`OrderRisk[OrdersCapacity]`, indexed by `OrderId.GlobalIndex`, allocated at startup, zero
= nothing in flight). The region and `Context.GetOrderRisk` are gone.

- No cross-process contract changes: no other process ever read the region. A C++ server may keep its own region or
  make the same move; it is internal either way. A C++ process that still opens `<directory>/OrderRisks` for a C# strategy
  will find nothing written there.
- The RiskLayer's logic is unchanged.
- **Hot-path cost:** none expected (a row is one plain array element, 64 bytes apart instead of 128, with no shared-memory
  entry step). Not benchmarked, by the user's call.

### P30. MUST PORT: names are 256 bytes (C# `Socket/Socket.cs`, `Provider/Allocate.cs`, `Provider/Context.cs`, `Provider/Server.cs`; 2026-10-20)

Client and server names are full folder paths, and a risk desk's install folder is part of every name it sends, so 128
bytes ran out on ordinary desk folders. The name fields are now `String256` (fixed 256 bytes, UTF-8, zero-padded, as
`String128` was). Symbols and every other `String128` are unchanged (they live inside the 128-byte instrument header).

| Struct (C++ file) | Field | Before | After |
|---|---|---|---|
| `SocketHeader` (`Socket.hpp`), the `ClientSocketHeaders` rows | `ServerName`, `ClientName` | 128 + 128 | 256 + 256; every later field moves +256 |
| `ServerHeader` (`Provider/Allocate.hpp`), the `ServerHeader` box | `ServerName` | 128 | 256; `Persistance` at offset 300 (was 172), `ServerProcessId` at 301 (was 173), `sizeof` 305 (was 177). C# checks 305 at start-up |
| `AllocateClient` (`Provider/Allocate.hpp`), admin channel | `ClientName` | 128 | 256 |

- Lookups by name (`TryGetClientId`) compare all 256 bytes, as before all 128. A name longer than 256 is refused where it
  is built (C# `FixedString.Set` throws); refuse it the same way.
- **Deploy in lockstep, at a week start with fresh shared memory:** the C++ server, the C# Local Mirror on the box and every
  desk's package together. The row sizes change, so the Mirror's layout hash changes and an old desk refuses a new box
  (and the reverse) with its "array layout" message; a region an old build created must not be reopened by a new one.
- **Hot path:** none; names are read at connect and allocation only.

### P31. PORT: a user's Pause cancels the algo orders it stops, at the server (C# `Provider/Server.cs`, `Execution/Order.cs`; 2026-10-20)

Before, a Pause only turned the switch row (P25) and each algo cancelled its own orders on its next tick, so a quiet or
stuck algo left its orders working. Now `Server.ReadExecution`'s `ControlType::AlgoStatus` case, after
`OnControlAlgoStatus`, calls `CancelAlgoOrders(strategyId, instrumentId)` when the control's `AlgoStatus` is `Paused`:

- **Which orders:** the working orders on the instrument (`EnumerateOrders(instrumentId, strategyId)`, no in-flight
  client: the server's state is this order and not `Done`) of every strategy for the master switch (strategy 0), of that
  strategy for a strategy's switch, and of those **algo orders only** (`ClientId == StrategyId`). A manual order, a GUI's
  booked to a strategy or the ServerStrategy's, is never cancelled.
- **The cancel:** `orderState.NewCancel()`, `Seq` = the owner's target-row seq + `OrderTarget::s_foreignCancelSeqJump`
  (1,000,000, now one named constant for the GUI's cancel of an algo order and `TryCloseOutOrders` too), `NicTimestamp` =
  now. It is sent by the new `SendServerOrderTarget`: written to the owner's server-to-client execution channel first (so
  the audit tap records it, as P8's injected cancels are; clients already ignore `OrderType::OrderTarget` there), then
  `OnOrderTarget`. The injected-cancel drain uses the same helper. The server never writes the algo's target row.
- **Not on a reject's pause:** the two places the server pauses a strategy after an algo order's reject call
  `OnControlAlgoStatus` directly and cancel nothing; the algo cancels its own as before.
- **Races, unchanged rules:** an unread Create arrives after the switch is `Paused` and is refused `AlgoIsPaused`
  (discarded). The algo's own cancel or amend that follows the server's finds the order gone (`OrderNotFound` →
  `StateIsDone`, discarded): no reject raised, no re-pause.
- **Hot path:** no change per order or fill; the walk runs once per user Pause on the CoreGroup thread, allocation-free.
- **Verified (C#):** simulation, two algos (8 orders each) and two manual orders on 6E. Master Pause: 16/16 algo orders
  `Done` with seq >= 1,000,000 within 100 ms, both manual orders `Active`. Master Live, then one strategy's Pause: 8/8 of
  its orders cancelled, the other's 8 and the manual 2 untouched. No non-discarded reject; switches ended master `Live`,
  A `Live`, B `Paused`.

### P32. MUST PORT with P24: the EMT tier in `MessageEfficiency` (C# `Execution/RateLimit.cs`, `Widget/MessageEfficiencyWidget.axaml(.cs)`; 2026-10-20)

CME has two messaging limits per product group (its "Messaging Efficiency Program" document): the MEP tiers (section
6, per Globex firm; our `Tier1`-`Tier3`) and the iLink session **Excessive Messaging Threshold** (section 15): more than
1,000,000 raw messages in a trade date **and** a score above 500 per lot, where the score has the MEP's weights (amend 1,
cancel 3, new 0) but **no ×0.1 outside 07:00-16:00 CT**. A breach costs $10,000 and closes the iLink port. It applies to
every group. `Tier0` was meant to be it but was never checked, and checking it on the MEP score would understate the
ratio up to 10× overnight. Now (the P24 layout, JSON and pseudo-code above show the result):

- **Row:** `Tier0` renamed `TierEMT` (same offset 20, same JSON position, new JSON name); new `double EMTWeightedMessages`
  at offset 84, size **84 → 92**. `Reset` zeroes it.
- **Weights:** one weighter call returns both: the EMT's weight (new 0, cancel 3, amend 1) as an out value, and the MEP's
  (that × (regular hours ? 1 : 0.1)) as the result. C# `CMEGetWeightedMessage.GetWeightedMessage(action, out emtWeight)`,
  a sealed class passed by its own type: the `IGetWeightedMessage` interface (one implementation) and the unused
  `TrySend` are deleted, as an interface call measured +1.4 ns per send. Call the weights directly in C++ too.
- **Check:** within = within `TierEMT` on the EMT score **and** within the MEP tier the raw count falls in on the MEP
  score; a cancel always is. A tier whose `DailyRawMessages` is 0 never applies (a group outside CME's MEP list has
  `TierEMT` only). For a group with all three MEP tiers and raw messages at or below 1,000,000 the decision is the old
  one exactly (C#: 2,000,000 random states, no difference).
- **Realtime default** for a group with no file (`GetMinLimits`): `TierEMT` 1,000,000 / 500, other tiers 0 (was all 0,
  which every message breached).
- **Files:** the group files' field is now `"TierEMT"`; a line with `"Tier0"` loads `TierEMT` as 0, i.e. the EMT off.
  `S:\CME\MessageEfficiency` was rebuilt in the new form (244 groups); copy it to the box's
  `<server>/MessageEfficiency` with this deploy.
- **Key:** CME counts the EMT per (iLink session, product group). On this platform a product group's orders always go
  through the same session, so the per-group row is that count; nothing checks it at run time.
- **Hot path:** `Send` runs per order a client sends. C# BenchmarkDotNet (.NET 10 JIT, dev PC, 6E past Tier1): 1.38 ns
  before, 1.93 ns now with the weighter called directly, no allocation. Through the interface it was 2.90 ns, and with a
  second weighter call instead of the out value 5.51 ns: keep it one direct call.
- **Deploy in lockstep (L13).**

### P33. MUST PORT: the time of the last status change, and session refusals of orders in flight (C# `Data/Instrument.cs`, `Provider/Server.cs`, `Provider/RiskLayer.cs`, `Execution/Order.cs`; 2026-10-21)

An algo sends only while its instrument is `Open`, but it learns of a close through the feed, so an order sent just
before a close was refused `NotInSession` and paused the algo. Now:

- **Layout:** `InstrumentHeader` is 128 bytes (was 64); the fields up to `ProductGroupRoot` (offset 60) are unchanged,
  then `int64 TradingStatusTimestamp` (ns since the Unix epoch) at **offset 64**, then padding to 128. The instrument
  header row (C# `InstrumentHeader128`, now `InstrumentHeader256`) is **256 bytes** (was 128); `FutureHeader`,
  `ForexHeader` and `LeggedHeader` keep their fields after the 128-byte `InstrumentHeader`, so every type-specific field
  moves by 64 bytes (`LeggedHeader` is 192).
- **Writer:** on a `TradingStatusUpdate` whose status differs from the header's, the server stores the update's
  exchange timestamp in `TradingStatusTimestamp`, then the status byte with a release store. A repeated status leaves
  both alone.
- **Reason:** `OrderRejectedReason::NotInSessionInFlight = 47`, in the discarded mask (no pause, no alert, reserved
  risk still released). Wherever the server's risk check would set `NotInSession` (status not `Open`), it sets
  `NotInSessionInFlight` instead when now − `TradingStatusTimestamp` ≤ 1 s (`RiskLayer.NotInSessionInFlightWindow`).
- **Exchange refusals:** in the server's entry point for exchange refusals, rewrite **each reason bit on its own**:
  for a done order, an `OrderNotFound` bit becomes `StateIsDone` (this used to need the refusal to be exactly
  `OrderNotFound`), and a `NotInSession` bit becomes the window's reason. A replace that meets a close comes back
  `OrderNotFound|NotInSession` and must end up `StateIsDone|NotInSessionInFlight`, discarded. Map CME's
  closed-market / instrument-state rejection to `NotInSession`, or this never fires live.
- **Readers:** read the status before the time. A C++ reader of a row never takes a copy it then points into (the C#
  overlay members were made `readonly` because a non-readonly call through `ref readonly` copied the row).
- **Deploy in lockstep (L14).**

### P34. PORT: no header timestamp per book update (C# `Provider/Server.cs`, `Provider/Context.cs`, `Workspace/Workspace.axaml.cs`; 2026-10-21)

- **Server:** delete the store of the update's `NicTimestamp` into `ServerHeader.Timestamp` on the book-update path (C#
  `Server.OnMarketByPrice`, after a successful apply, before the instrument-data write). Every CoreGroup thread wrote that
  one line on every update, and every order's risk check reads `ClientIds`/`InstrumentIds` from the same line, so each
  update could cost the next order on another CoreGroup a cross-chiplet fetch. Expected effect: lower order latency after
  busy book updates on other CoreGroups; not measured.
- **Layout:** unchanged. `ServerHeader.Timestamp` stays; only the simulator writes it (its clock).
- **Readers:** a GUI's clock is the newest `NicTimestamp` among its principal's book rows (C#
  `Context.GetLatestMarketDataTimestamp`). If a C++ tool shows the server's time, read it the same way.
- **Deploy:** no lockstep. An old C++ server keeps writing the field, which nothing live reads any more.

### P35. PORT: one session rule for what may be sent (C# `Provider/RiskLayer.cs`, `Strategy/Algo.cs`, `Simulator/ServerSimulator.cs`; 2026-10-21)

- **The rule** (C# `RiskLayer.MaySend(tradingStatus, orderTargetAction)`): `Open` and `Auction` allow a create, an amend
  and a cancel; `Halted` a cancel only; `Closed` and `Unknown` nothing.
- **Server risk check:** a create is refused `NotInSession` (or `NotInSessionInFlight`, P33) when the rule refuses it,
  i.e. in `Halted`, `Closed` or `Unknown`; it used to be refused in anything but `Open`, so a create in an auction is now
  sent on to the exchange. Amends and cancels are still not session-checked by the risk layer.
- **Why:** at a CME velocity-logic pause (status `Auction`) a quoting algo cancels its orders, which CME accepts; the
  C# simulator refused them, and the first refusal over 1 s into the pause paused the algo. The C# client (`Algo.Send`)
  now applies the same rule in both modes, so it never sends what the server or the exchange's session would refuse.
- **Live check:** CME's "no cancel" phase before some opens refuses cancels while our status says `Auction`; such a
  refusal still pauses the algo after the P33 window. Listed for the CME call.
- **Deploy:** no lockstep (no layout or wire change).

### P36. PORT-IF: a connect request leaves the letterbox only as it is answered (C# `Socket/Socket.cs` `ServerSocket.PollLetterBox`; 2026-10-22)

- **Look for:** the C++ server's listener taking a client's connect request out of its letterbox (an empty/take) before
  deciding the client's id.
- **Change:** read it without taking it (peek), decide, then empty the letterbox immediately before replying (before the
  refusal reply and before opening an accepted client). Not after replying: a listener that dies between the reply and the
  empty would leave the request for its successor, which would answer it a second time.
- **Why in C#:** on a remote desk the listener is the Remote Mirror, whose decision waits for the box (up to 10 s); a Remote
  killed then lost the request and its Workspaces waited forever. In C++ the listener dies with its server, so this is for
  symmetry; a client posting a second request meanwhile waits in its store loop, as before.
- **Deploy:** no lockstep.

### P37. PORT-IF: `SessionRateLimit` and `RollingRateLimit.CanSendOrder` are deleted (C# `Execution/RateLimit.cs`; 2026-10-23)

- **Look for:** a `SessionRateLimit` (a per-session message count against a fixed limit, `CanSendOrder`/`TrySendOrder`/
  `Reset`) in the C++ execution or risk code, and `RollingRateLimit::CanSendOrder` (the read-only check: window full, or
  the newest bucket at its 255 burst cap).
- **Change:** delete both, and any reset hook that calls the first; keep `RollingRateLimit::TrySendOrder` and `GetCount`
  unchanged. In C# nothing built or called either: the per-second throttle is
  `RollingRateLimit` (loaded from `<server>/RateLimits/<CoreGroup>.ratelimit`) and the daily message budget is the server's `MessageEfficiency` (P24, P32).
- **Deploy:** no lockstep (no layout or wire change).

### P38. MUST PORT: the server keeps an exchange message's NIC stamp (C# `Provider/Server.cs`; 2026-10-24)

The answer to the CME side's proposal (Server.hpp 511, 571, 733, 742: "stamp only when zero"). C# took a different shape:

- **Server:** at those four places, delete the store of `Clock::UtcNow()` into `OrderHeader.NicTimestamp` (OnOrderState;
  OnOrderRejected; OnFill's state and each fill). No zero test.
- **The server's own refusal:** where the risk check refuses a target and builds the reject from it (C#
  `Server.OnOrderTarget`, right after `NewOrderRejected`), stamp `Clock::UtcNow()` before calling OnOrderRejected. Why:
  that reject's header is copied from the target, so it carries the client's send time, not zero; a zero test would keep
  it and the reject would sort before its InFlight state in the audit. A refused Create's Done is built from the reject
  (`NewRejected`), so it takes the same stamp.
- **Receive paths:** the router fills `NicTimestamp` with the hardware stamp of the segment the report arrived in (one
  stamp for a report's state and all its fills, as today's single `now`). The kernel-socket iLink path stamps
  `Clock::UtcNow()` as it reads each message, so zero never reaches the server.
- **Clock:** the hardware stamp must be on `Clock::UtcNow()`'s clock (NIC clock disciplined to the system clock), or the
  audit's sort by `NicTimestamp` and the strategy latency series mix two clocks. Please confirm on the box.
- **Unchanged:** the stamps on what the server makes itself (InFlight state, injected cancels, position rows).
- **Deploy:** no lockstep (no layout or wire change). A C++ server without this keeps overwriting, as today.

### P39. MUST PORT: a spread leg on another root keeps its root in the spread's name (C# `Data/Symbology.cs`; 2026-10-28)

- **Why:** a spread's `Symbol` names its risk-limit, position and fill files. Every leg dropped its own root, so on
  CME_Production 893 names were shared by two or more spreads (10Y minus 5YY and 10Y minus 2YY were both
  `Spread XCBT 10Y +2026-10-30 -2026-10-30`), and those spreads shared their files.
- **Change, `LeggedSymbology`'s ticker and short symbol:** a leg whose root equals the spread's root is unchanged (signed
  weight, then its ticker without the root: "+2026-10-30", "+22026-10-30"). A leg on another root is its signed weight,
  one space, then its own full ticker: SR1 Apr28 minus ZQ Apr28 is `Spread XCME SR1 +2028-04-30 - ZQ 2028-04-30`, short
  `SR1 +Apr28 - ZQ Apr28`; weight -3 of 5YY is `-3 5YY 2026-10-30`. The space is required: roots start with digits.
- **Change, `Symbology::FromString` for a spread:** split the legs on spaces; a token shorter than 11 characters is a leg on
  another root, its sign and weight, and the next two tokens are its root and its date.
- **Check:** all 91,894 spreads on CME_Production round-trip through FromString; shared spread names fall from 893 to 127
  (the rest are instruments the header cannot tell apart, Spec.md "Spread names").
- **Deploy in lockstep with the C# desks and the C# Logging server:** the Logging server writes `.risklimit` files and the
  GUI reads positions under these names, while the C++ server loads them at allocation. A spread with a leg on another
  root is renamed, so a file under its old name is no longer read: move any such file to the new name before the deploy.

### P40. MUST PORT: a server workspace transfers a position between books (C# `Provider/Server.cs`, `Provider/Context.cs`, `Provider/Allocate.cs`; 2026-10-30)

- **Wire, new:** `ControlType::TransferPosition = 202` and `ControlTransferPosition`, packed: `Header<ControlType>`, int32
  ClientId, int32 InstrumentId, int32 FromStrategyId (0 the ServerStrategy), int32 ToStrategyId, int32 Quantity (signed as the
  from book's position), double Price. `FillType::Transfer = 3`.
- **Read switch:** `ReadExecution` handles it beside `ControlType::RiskLimit` and calls `OnControlTransferPosition`.
- **Check, before anything moves** (C# `Context.GetTransferRefusal`): from != to; both strategies allocated the instrument;
  Quantity != 0, same sign as the from row's Quantity, |Quantity| <= |from Quantity|; Price finite; for each book other than
  0, the algo not live (its own row's AlgoStatus and the server row's both Live means live). When the check fails, return at
  once and move nothing: no exception, no log (C# `Context.CanTransferPosition`, then an early return; error handling comes later).
- **Apply:** one timestamp `now`; two fills, both `FillType::Transfer`, Price, FillId = now in nanoseconds, OrderHeader Seq 0
  and both timestamps `now`, OrderId { ClientId = request's ClientId, StrategyId = the book, InstrumentId }: `-Quantity` to the
  from book, `+Quantity` to the to book. Lock the from row, then the to row; `OnFill` each with its
  fill; unlock the to row, then the from row (so no reader sees one book moved and the other not). Then, for each fill in turn,
  write the fill and its book's row to the book's execution channel (a no-op for book 0, as for every ServerStrategy fill
  today) and the fill to the audit channel. Never the server (firm) row, never the RiskLayer, nothing to iLink.
- **Client side** (C#, nothing for C++ unless the C++ Client takes fills): message efficiency skips a Transfer fill.
- **Deploy in lockstep with the C# desks and the C# Logging server:** a C# GUI sends type 202, which an old C++ server ignores
  (its switch's default), so the dialog would close and nothing would move.

### P41. MUST PORT: the ServerStrategy's fills and position rows are filed (C# `Provider/Server.cs`; 2026-10-30)

- **Why:** strategy 0 has no client, so the server's writes of its fills and rows to "its" execution channel were dropped. Its
  position file under `ServerStrategyName` was never written, and the ServerStrategy started flat at every server start: a
  manual exit booked to it on 2026-10-29 vanished at the next restart, leaving the strategy it closed showing the position.
- **Change, at the end of the server's constructor** (after the `.server` and `.audit` links connect, before `LoadClients`):
  build a SocketHeader for strategy 0, ServerName = the server's, ClientName = `ServerStrategyName`
  (`Strategies/<mode>/<server leaf>`), both directions' channel lengths `BuildChannelLengths(CoreGroupIds)` (a strategy's
  layout), ClientProcessId = the server's, ClientId = 0. Create its socket Detached (C# `ServerSocket.CreateDetatchedClient`,
  as `LoadClients` does for a restarted strategy) and write the header to the `.server` link, which is how Logging learns to tap
  it. Do NOT raise the client-allocated event or save it to the clients file: it must never be reloaded as a client.
- **Writes:** none change. The existing writes of strategy 0's fills and rows to "its" execution channel (`OnFill`, the P40
  transfer) now land in that socket. Delete any special case that skips them for strategy 0, if the C++ has one.
- **Symbols:** in `OnAllocateInstrument`, on an instrument's first allocation (beside the `.audit` write), also write the
  `AllocateInstrument` record to strategy 0's admin channel, as the admin reply a strategy gets; Logging names the files from it.
- **Check the client walks:** Detached is writable and never Open, so the dead-client poll, the open-client set, open/close
  events, close-out and drain must all skip it, as they skip any Detached client. Verify the C++ ones do.
- **Load:** nothing new: allocation already reads strategy 0's position file under `ServerStrategyName`, as for any strategy.
- **Deploy:** no lockstep. The C# Logging server taps any client the server announces.

### P42. PORT IF THE SIMULATOR IS: `ReadExecution` says whether it read anything (C# `Provider/Server.cs`; 2026-11-03)

- **Change:** `ReadExecution(coreGroupId)` returns a bool, true if it handled any injected target or client message (one local,
  set in both loops). Nothing on the wire; the production loop ignores it.
- **Why:** the C# simulator's `OnInterject` offers `Clock.Now` when it is true, so the clock ticks once more at the same instant
  and the client reads what the server wrote back on reading a target (the InFlight, a risk-layer refusal) instead of at the
  next event of any kind (Simulator/spec.txt "A Target Wakes the Clock at Its Exchange Time"). Only a ported simulator needs it.

### P43. NOTHING TO PORT: `ServerHeader.Timestamp` is no longer written (C# `Simulator/ServerSimulator.cs`, `Workspace/Program.cs`; 2026-11-04)

- **Layout:** unchanged; the field stays, unused. P34 said the simulator wrote it as its clock: it no longer does.
- **Readers:** a GUI's clock, simulated included, is the newest book NIC time (`Context.GetLatestMarketDataTimestamp`, P34). A
  C++ simulator need not write the field, and no C++ tool may read it as a clock.

---

### P44. `Latency` probes run only while something listens (C# `Tools/Latency.cs`; 2026-11-04)

- **Was:** a public static `Enabled` flag, true by default, that nothing ever set false: every probe (two per `ReadSocket`
  pass, one per `TryGetQuote`) read the Stopwatch clock and wrote a record whether or not anyone consumed it.
- **Now:** the flag is gone; a probe constructs as a no-op while `OnFlush` has no subscriber, and its Dispose keys off its own
  skipped state, so a subscription at any moment leaves the depth counter balanced.
- **Port:** if the C++ client has a probe of the same shape, gate it on the subscriber the same way. If it has none, nothing to port.
- **Measured:** scratchpad makerfill day, MBT 2026-07-01: client bucket 4.8 s → 3.9 s, about 47 million probes at ~20 ns.

---

### P45. PORT: `ServerContext::GetClientName(clientId)` (C# `Provider/Context.cs`; 2026-11-06)

- **Was:** the lookup of a client's directory by id (`GetSocketHeader(clientId).ClientName`, `ServerStrategyName` for strategy 0,
  which has no socket) written out at the allocation seed (`AllocateInstrument(clientId, instrumentId)`, the position file's path).
- **Now:** one one-line member on `ServerContext`; the allocation seed calls it. The transfer dialog and the phone's view picker
  (C#-only GUIs) call it too.
- **Port:** add the member and call it at the server's allocation seed. No wire, layout or behaviour change.

---

### P46. PORT: every ring has eight channels per direction; a region of another length is refused (C# `Socket/Socket.cs`, `Tools/Memory.cs`; 2026-11-07)

- **Was:** `BuildChannelLengths(CoreGroupIds)` sized each direction by the highest CoreGroupId plus one, so the layout of a
  client's ring depended on the server's groups at the moment whoever mapped it read them. The server and Logging mapped a
  known client from the week's `Clients` record (its first attach's header); a reconnecting client from the live header. The
  server answers a known name before it reads the request's lengths, and the region open grew a smaller file silently. With
  Metals (id 6) added on 2026-11-06 and the server restarted mid-week, every client that reconnected built six channels per
  direction over a ring held as five: its channel 6 was the server's first reply channel, and its replies read one channel off
  (the ARB desk's MGC risk limit never applied; see Spec.md "The ring's channel layout is constant").
- **Now:** `SocketChannel::ChannelLengths`, one constant array of `ChannelCount` (8) entries, each `ChannelLength` (one hugepage;
  `AdminChannelLength` and `ExecutionChannelLength`, which were equal, are gone). Every socket uses it: a client's, the server's
  `.audit` socket (client-to-server side), the ServerStrategy's (P41), a stand-in's. `_clientIdsByCoreGroupId` and
  `_drainAcknowledgedByCoreGroupId` are sized `ChannelCount`. Who reads which channel is unchanged: the server polls a client's
  channel for a group once the client allocates in it; a client drains the channels of its own instruments' groups; Logging walks
  all eight. `Memory::CreateOrOpenShared` grows only an empty file; an existing file of another length throws, naming both lengths
  and the cure.
- **Port:** replace the builder with the constant and delete the two lengths; size the two per-group arrays by `ChannelCount`;
  add the length check to the region open. Wire: `SocketHeader` unchanged (its counts are now always 8, its lengths all one
  hugepage), so the week's `Clients` record always matches the live layout.
- **Transition on the box, once:** stop every process that maps the rings (GUIs and strategies, the Mirror, Logging, then the
  server), delete the rings under `/dev/hugepages`, move the week's `Clients` file aside, start again. Rings are 32 MB (were 20
  or 24); the box had 3,524 free hugepages on 2026-11-07. Deploy the C# and C++ sides in the same stop: a mixed pair refuses to
  map the other's rings by the new check, which is the intended loud failure.

---

### P47. MUST PORT: message efficiency's full weight is the lead month's only (C# `Execution/RateLimit.cs`, `Data/Instrument.cs`, `Provider/Client.cs`; 2026-11-11)

- **Was:** `CMEGetWeightedMessage::GetWeightedMessage(action, out emt)` returned the EMT weight (create 0, amend 1, cancel 3)
  times 1 inside 07:00-16:00 CT and 0.1 outside it. CME scores from three tables, not one (its Messaging Efficiency Program
  document, section 3): the full weight is charged only for a lead-month **outright** in regular hours, and a back month or a
  spread is a tenth of it at every hour. So a back-month or spread day scored ten times what CME scores it.
- **Now:** the method takes `bool isFrontMonthOutright` between `action` and the `out`, and the multiplier is
  `IsRegularTradingHours && isFrontMonthOutright ? 1 : 0.1`. `MessageEfficiency::CanSend` and `::Send` take the same flag in
  the same position and pass it through. The EMT weight is untouched: sections 15 and 16 score amend 1 and cancel 3 at every
  hour and in every month.
- **Where the flag comes from:** `InstrumentHeader256::IsFrontMonthOutright()`, true only when
  `InstrumentType == Future` **and** that overlay's `FutureHeader::IsFrontMonth` is set. Do not route it through `AsFuture()`:
  that throws for a spread, which here is an ordinary answer, not an error. `Instrument::IsFrontMonthOutright` is the
  one-liner over it, and `Client::OnOrderTarget` reads the instrument once for both the group row and the flag.
- **Wire and layout:** `FutureHeader` gains `bool IsFrontMonth` (1 byte) after `MaturityDate`, inside the fixed 256-byte
  `InstrumentHeader256` overlay, so no shared array's `TypeSize` changes and the layout hash is the same. `InstrumentHeader`
  itself (`Size = 128`) is unchanged, so the other overlays keep their offsets. Both sides must agree on the byte: a C++
  server that leaves it zero scores every group at a tenth.
- **Port:** add the field to `FutureHeader`, the two header helpers, and the flag to the three method signatures. Whoever
  builds a future's header sets `IsFrontMonth` from CME's lead-month flag (its Reference Data API's `Y`/`N`; the box already
  fetches `LeadMonths.json` into `/mnt/S/CME/Production/Config/` daily). Until something writes it, every instrument answers
  false and every group scores at a tenth, which is the permissive direction: do not ship the weighting without the writer.
- **Not ported, still open:** CME also triples spread volume, counts an eliminated FAK as a raw message weighted 3, and runs
  a firm-level EMT (10 million / 500; SOFR futures 5 million / 50). All three remain accepted residuals on both sides.

### P48. MUST PORT: every profit figure is USD (C# `Data/Currency.cs`, `Data/Instrument.cs`, `Provider/Context.cs`, `Execution/Order.cs`; 2026-11-12)

- **Specified in full in `cpp_alignment_report_2026-11-12_currency.md`.** Summarised here so the list is complete.
- **Was:** `Instrument::GetProfit` multiplied by the contract's own multiplier, which is in the currency the contract
  quotes in. 612 of the 2 980 catalog instruments are not USD, so a yen contract's P&L was banked and shown in yen and a
  grain's in cents, and a desk total added them as if they were dollars.
- **Now:** `InstrumentHeader` gains `Currency` (1 byte) at offset 72 of its fixed 128, so no existing offset moves and no
  overlay changes size. A new shared array `<server>/ExchangeRates` (`double`, capacity 16, indexed by the `Currency`
  value) is created **last**, after `<server>/Latency`. `Instrument::UsdMultiplier` is the multiplier times that row, read
  live, and `GetValue` goes through it; every `OnFill` call site passes it instead of the raw multiplier.
- **This changes `GetLayoutHash()`.** Every Mirror end deploys together (§10). Nothing else is needed for the Mirror:
  `PublishRows` is generic over array id and `RewriteNames` touches only `SharedArray<SocketHeader>`.
- **Port:** whoever builds an instrument header must set `Currency` from the catalog, a spread from its legs. Until then
  every instrument answers `USD = 0` and prices as it does today, which is safe for the USD book but still wrong for a
  yen or grain contract: do not allocate NIY, MNI, TPY or a grain on a C++-fed server until this is stamped.

### P49. MUST PORT: `InstrumentHeader` carries the per-contract fees (C# `Data/Instrument.cs`; 2026-11-17)

- **Superseded 2026-12-04 by P57 and P59:** three fee fields, `ExchangeMakerFee` @84, `ExchangeTakerFee` @92 and
  `ClearingFee` @100; the offsets 73 and 81 below no longer hold.

- **Now:** two `double` fields appended after `Currency`, inside the fixed 128 bytes:

  ```
    @73  double ExchangeFee;   // the exchange's fee for one contract, in Currency
    @81  double ClearingFee;   // the clearing fee for one contract, in Currency
  ```

- **Nothing moves and nothing resizes.** `InstrumentHeader` is `StructLayout(Sequential, Pack = 1, Size = 128)` and used
  73 of its 128 bytes; it is still 128. Measured on .NET 10 after the change: `InstrumentHeader` 128, `InstrumentHeader256`
  256, `FutureHeader` 145 (`Multiplier` @128, `MaturityDate` @136, `IsFrontMonth` @144), `ForexHeader` 136,
  `LeggedHeader` 192. **`GetLayoutHash()` does not change**, so unlike P48 this needs no coordinated Mirror redeploy —
  a desk, a relay and the phone on the old build keep working against a server on the new one.
- **Not 8-byte aligned, deliberately.** `Pack = 1` already says this struct is byte-packed, and padding to 80 would cost
  seven named filler fields to align a value no hot path reads. Both ends must therefore agree on 73 and 81: write
  `static_assert(offsetof(InstrumentHeader, ExchangeFee) == 73)` and the same for 81 beside the existing offset asserts.
- **The one trap: zero the struct before writing it.** C# reads `0` as "no fee stamped", which is correct for a C++ server
  that has not been ported. That only holds if the C++ writer zero-initialises the header (`InstrumentHeader header{};`)
  rather than writing 128 bytes from an uninitialised stack local — otherwise C# reads whatever was on that stack as a
  fee. Bytes 73..127 have been padding since P33, so a writer that already leaves them dirty is also making the Mirror
  resend the row on every pass; this change turns that from invisible to wrong.
- **Nothing sets them yet, on either side.** The fields are inert: no catalog field feeds them, no P&L reads them. Port
  the layout and the zeroing now so the two ends cannot drift; the writer and the consumer are a later change.

---

### P50. MUST PORT: the server ends a dead client's rings before it closes the client (C# `Socket/Socket.cs`; 2026-11-24)

Full write-up, with P51, C36 and the verification steps: `cpp_alignment_report_2026-11-24_socket_close.md`.

- **Was:** a ring write marks the record as being written (odd sequence), copies it and publishes it (even). A process
  killed between the two leaves the odd sequence for ever, and `Protocol::TryReadFromRing` spins while the sequence at
  the reader's cursor is odd. Any reader that reaches that record waits for ever: the server's CoreGroup thread reading a
  strategy's order targets, and Logging's tap on the same ring. (`SkipRing` already refuses to spin there, for the same
  reason; the live read did not have that protection.) Reproduced in C# on Logging's own socket: the waiting thread was
  still in the ring when it was unmapped a second later, and the process died of an access violation.
- **Now:** `ServerSocket::CloseClient`, before it stores `Detached`/`Closed`, checks the client's process
  (`ProcessId::IsAlive(clientHeader.ClientProcessId)`); if it is dead it calls `Socket::CloseForDeadPeer`, which calls
  `ReadOnlySocket::CloseForDeadWriter` on every ring the socket reads (the client-to-server channels):

  ```
    byte* writePtr = _startPtr; uint64 writeSeq = 0;
    Protocol::SkipRing(writePtr, _startPtr, _endPtr, writeSeq);      // the ring's end; stops at a half-written record
    Protocol::WriteToRing(Socket::CloseMessage, writePtr, _startPtr, _endPtr, writeSeq);
  ```

  The close message lands on the half-written record and completes it (same odd sequence, then the even one), so a
  reader waiting there reads a close message. The client is then closed exactly as before, at once.
- **Rules to keep:** only when the process is dead (a ring has one writer; a client that closed its own rings and lives
  on is never written to). No allocation (two locals). A client that wrote its own close message and exited gets a
  second one after it: harmless, `Recover` on reconnect parks past both and a tap reads a close message as a point in
  the record. Nothing waits on a reader, so the cancel-on-close timing is unchanged.
- **Port:** the two methods and the three lines in `CloseClient`. Wire: none (a close message is the existing one byte).

### P51. PORT-IF: a connect always recovers; the ring resets are deleted (C# `Socket/Socket.cs`, `Socket/SharedMemory.cs`; 2026-11-24)

- **Was:** `ServerSocket::OpenClient` called `ClientSocket->Recover()` under `Persistance` and `Reset()` without it.
  `Reset` moved the server end's cursors to the ring's start and cleared the ring, but the client parked its own cursors
  when it built its socket, before the connect: over a ring that still held the last session's records the two ends
  stood in different places and nothing the client wrote was read for the session.
- **Now:** `OpenClient` calls `Recover()` whatever `Persistance` is. `Socket::Reset`, `ReadOnlySocket::Reset`,
  `WriteOnlySocket::Reset` and `SharedMemory::Clear` had no other caller and are deleted.
- **Port if** the C++ `OpenClient` has the `Reset` branch: collapse it and delete the four members. The C++ server runs
  with `Persistance`, so its behaviour does not change; this keeps the two files the same.

### P52. ALREADY IN C++, NOTHING TO PORT: `MessageEfficiency.Reset` keeps today's close after a restart before it (C++ `Execution/RateLimit.hpp` 2026-11-23, C# `Execution/RateLimit.cs` 2026-11-24)

Recorded here so the two sides' documents agree; the change was made on the C++ side first, in the form the user gave
(C++ `csharp_alignment_report_2026-10-12.md` §22), and C# took the same three lines a day later. The two are line for
line the same.

- **Was:** when the row's day had ended, `Reset` moved it to tomorrow: `TradeDate = dateTime.Date().AddDays(1)`. Right at a
  close; wrong at a restart before one. Production, Friday 2026-11-20: the file's last line was Thursday's closed day, the
  server restarted at 08:30, allocation reset the loaded row and moved its end to Saturday 16:00, so Friday's 16:00 close
  found nothing ended and posted nothing. Every group's file stops at 2026-11-19.
- **Now:** the new day is today's if `dateTime` is still before today's `TradeTime`, else tomorrow's:

  ```
    TradeDate = dateTime.Date();
    tradeDateTime = TradeDate.Add(TradeTime);
    if (dateTime >= tradeDateTime)
        TradeDate = TradeDate.AddDays(1);
  ```

  The outer test still uses the old `TradeDate`, so a restart while the row is already today's stays false and keeps its
  counts. The pseudo-code under P24 above is updated to this.
- **Known and accepted:** a weekend restart before 16:00 labels the next row with that weekend date, and a server running
  through a weekend labels Monday's row Saturday. Counts and posting are right in both cases; only the label is off.
- **C#:** `Execution/RateLimit.cs` `MessageEfficiency.Reset` has the same three lines since 2026-11-24, checked in a
  scratch harness on ten cases (the close, a restart before and after it, a row already today's, a simulation load, the
  weekend cases). §22 of the C++ side's report, which says C# should port this, is answered by that.
- **Not the same loss as C36.** C36 is the rows posted at shutdown, dropped by Logging. This is the row posted at the
  close, never produced. With both, a restart before the close keeps the day's counts (the shutdown row is saved and
  reloaded as today's) and, where no shutdown row was saved (a crash), still ends the day at that day's close.

### P53. MUST PORT: a trade moves the book; `Trade` is one message with levels (C# `Data/Tick.cs`, `Data/MarketByPrice.cs`, `Provider/Server.cs`, `Provider/Client.cs`, `Data/TickHistory.cs`, `Data/TickQueue.cs`; 2026-12-02)

A wire change on the instrument data ring and in tick history: the server and every reader of the ring must change
together (§10).

- **Was:** `Trade` was a 64-byte `Tick`: `TickHeader`, one `Level`, `Direction`. The server wrote it to the instrument's
  data ring and did nothing else; the book changed only when the book message arrived (a median 11.6 µs later on NQ).
- **Now, the message.** `Trade` is variable length, packed (`Pack = 1`), no padding:

  ```
    TickHeader  TickHeader     // 32 bytes: TickType (1) = Trade (0), 3 reserved, InstrumentId (4), ExchangeTimestamp (8), SendingTimestamp (8), NicTimestamp (8)
    int8        Direction      // the aggressor: +1 a buyer took asks, -1 a seller hit bids, 0 no aggressor
    int32       LevelsCount
    Level       levels[LevelsCount]   // 8 bytes each: Ticks (4), Quantity (4); one level per price
  ```

  37 bytes plus 8 per level. `TickType.Trade` keeps its value 0. It is no longer one of the fixed 64-byte records
  (`IsTick` is Settlement and TradingStatus only).
- **What one Trade is.** One matching event in one packet: every price one aggressor traded at, with the lots there,
  added up to one level per price. So a Trade has one aggressor, one exchange timestamp and one NIC timestamp. A
  matching event too big for one packet comes in two packets and is two Trades. The feed handler builds it and calls
  `Server::OnTrade(trade, src)` before it applies the book message of the same event.
- **`MarketByPrice64::OnTrade(trade, src, deltaSpan)`**, the one rule for the server and for a client:

  ```
    restingSide = -trade.Direction                    // Flat (Direction 0): return false, nothing moves
    side = restingSide == Buy ? Bids : Asks
    for each tradedLevel in trade's levels:
        restingQuantity = side.GetQuantity(tradedLevel.Ticks)
        if (restingQuantity == 0) continue             // a price the book does not hold is left out
        levels[levelsCount++] = Level(tradedLevel.Ticks, max(restingQuantity - tradedLevel.Quantity, 0))
    if (levelsCount == 0) return false
    write a MarketByPriceUpdate header into deltaSpan: the trade's InstrumentId and three timestamps,
        bidsCount = restingSide == Buy ? levelsCount : 0, asksCount = restingSide == Sell ? levelsCount : 0
    return TrySetAsDeltas(deltaSpan)                    // refuses a trade older than the book, as it does a book message
  ```

  `deltaSpan` is on the caller's stack, `MarketByPrice::SizeOf(min(LevelsCount, 64), 0)` bytes (`Trade::SizeOfDelta`).
- **`Server::OnTrade(trade, src)`**: take the instrument's `MarketByPrice64` row lock, call `OnTrade`, release, then
  write `src` (the trade, `trade.SizeOf()` bytes) to the instrument's data ring. The levels' change is thrown away:
  nothing but the trade is written for a trade.
- **A reader of the ring** (the C++ `Client`, on a `Trade` message): raise the trade to the strategy with the message's
  bytes, then call `OnTrade` on its own book with a stack `deltaSpan`; if it returns true, hand the delta (its first
  `delta.SizeOf()` bytes) to whatever a book delta is handed to and mark the book changed, exactly as for a book
  message. A reader that does not do this has a book that disagrees with the server's between a trade and its book
  message.
- **The book message is unchanged** and is still applied: it states the levels' totals, so where a trade was bigger or
  smaller than what left the book the book message puts it right.
- **Tick history.** A Trade record is the `Trade` header followed by its levels; the header's timestamps and each
  level are delta-coded exactly as a book message's header and levels are (`DeltaTrade` / `RestoreTrade` walk the
  levels). The reader's `MoveNext` reads the rest of the fixed `Trade` part after the `TickHeader` and returns
  `trade.SizeOf()`. A Trade file in the old one-price form is not readable by this code.
- **PORT-IF the C++ side replays tick history:** the merge of file queues orders by exchange time and, at one exchange
  time, a trade ahead of anything else (C# `TickMergeKey`); any look-ahead at "the next recorded event" uses the same
  order; and the files are opened in a fixed order (sorted by path), not a hash map's.
- **Do not port:** the simulator's side (C# `Simulator/`), which is C#-only (§8).
- **Verification:** on a recorded day the server's book equals a book built from the book messages alone at the end of
  every exchange event, and a client's book equals the server's after every read (C#: 35,052,031 events and 80,779,510
  reads on NQ 2025-11-25, 0 differ).

### P54. MUST PORT: the ring message is written inside the book row's lock (C# `Provider/Server.cs`; 2026-12-03)

- **What changed in C#.** `Server.OnMarketByPrice` and `Server.OnTrade` take the book row's lock, change the book, write
  the instrument's ring message, then release the lock. Before, the lock was released first and the ring message
  written after it. Nothing else moved: a snapshot's diff is still worked out before the lock is taken, and a message
  that changes nothing is still not written.
- **Why.** A client that starts reading an instrument empties its ring, copies the server's book, and reads the ring once
  more; if a message arrived it does all three again (C# `Client.OpenInstrumentDataSocket`). That only gives an exact
  start if a reader's copy of the row can never hold a change whose ring message is not yet on the ring. With the write
  after the lock, a copy taken in that gap holds the change, the client then reads its message and applies it a second
  time, and nothing puts the client's book right before it restarts (the ring carries changes only).
- **Port:** in the C++ server, wherever the shared `MarketByPrice64` row is changed and the change is then written to the
  instrument's data ring (the book message path and the trade path), move the ring write to before the row's
  `ReleaseLock`. No layout, framing or enum changes.
- **Until this is ported** the C# client's loop alone makes the fault rarer, not impossible (scratch stress test: 6,142
  wrong books in 20,000 seedings with the client's half alone, 0 with both halves).
- **Cost measured in C#** (BenchmarkDotNet, one update with its ring write): 19.52 ns inside the lock against 22.35 ns
  after it, within each other's deviation; nothing allocated.
- **Verification:** a client seeded while the server writes at full speed, then compared with the server's book once
  the server is stopped and the ring is read to its end: 0 of 20,000 differ.

### P55. MUST PORT: an instrument and a position are two requests (C# `Provider/Allocate.cs`, `Provider/Server.cs`, `Provider/Context.cs`, `Provider/RiskLayer.cs`, `Execution/Order.cs`; 2026-12-03)

- **The wire.** `AllocateType` gains `Position = 102` (`Client = 100` and `Instrument = 101` are unchanged). The new
  admin message is `AllocatePosition`, `Pack = 1`: the one-byte header (`AllocateType.Position`), `int ClientId`,
  `int InstrumentHeaderId`, `int InstrumentId` (13 bytes). The client sends it on the admin channel with all three
  set; the server reads `InstrumentId` and echoes the message back to that client with `ClientId` set.
  `InstrumentHeaderId` is what a remote desk's GUI sets when it sends the message to the Local Mirror, as it does with
  `AllocateInstrument`. `AllocateInstrument` keeps its layout.
- **The server's own rows move to the position (2026-12-04).** The server's risk-limit row, its position row (both
  from the server's files, `AlgoStatus` forced Live as before) and its working-risk row for an instrument are no
  longer written when the instrument is allocated. They are written once, when the first position in the instrument
  is allocated: the server-wide part runs first, then the client's, then strategy 0's. "Already written" is strategy
  0's bit for the instrument in `PositionIdsByClientId`. Allocating an instrument is now only its id, its book row,
  its header fields, its product group and its ring.
- **The shared arrays.** One new array, `PositionIdsByClientId`: a `Bitset64` per client id, same row type
  and capacity as `InstrumentIdsByClientId`. It is created **right after `InstrumentIdsByClientId`** and before
  `ClientIdsByInstrumentId`, so the id of every array from `ClientIdsByInstrumentId` on moves up by one; the Mirror's
  layout hash changes, and both Mirror ends, the server and the C++ side are rebuilt together. A position id is its
  instrument's id (a client has at most one position per instrument): bit 5 of a client's row means that client holds
  a position in instrument 5.
- **What each request does now.**
  - `AllocateInstrument` from a client: the server-wide part as before (the instrument's id, its ring, the audit and
    the ServerStrategy's admin reply), then only the two instrument sets (`InstrumentIdsByClientId`,
    `ClientIdsByInstrumentId`) for the client and for strategy 0, the admin reply, and the `AllocateInstrument` event.
    It no longer writes the client's position, working-risk or risk-limit rows, and no longer sets the client's
    CoreGroup poll bit.
  - `AllocatePosition` from a client: for a spread, its legs first (no reply for a leg). Then, once per client and
    instrument (the check is the new set, not the instrument set): the instrument is allocated to the client first
    (the two instrument sets, as `AllocateInstrument` does, so a position never exists without its instrument), then
    the position row from the client's position file
    with `AlgoStatus` forced as before, the working-risk row, the risk-limit row from its file, and the instrument's
    bit in `PositionIdsByClientId`. The same for strategy 0. Then the client's CoreGroup poll bit, and the
    reply. This is the code that used to run inside `AllocateInstrument`, moved unchanged.
- **Every place that meant "has a position" reads the new set:** the order check, the position-transfer check, and the
  poll bits restored when a client reconnects (`OnClientOpened`). A client's row in the new set is cleared where its
  instrument set is (a new client id, a deallocated client).
- **A new reject reason.** `OrderRejectedReason.PositionNotAllocated = 7` (7 was unused). `ValidateInstrument` now
  makes one allocation test, on the position set, and sets `PositionNotAllocated`; the test on the instrument set is
  gone, because a position implies its instrument. `InstrumentNotAllocated = 6` is no longer set by anything; keep the
  value in the enum so an older record's reason 6 still has its name.
- **Strategy 0** is allocated every instrument any client is allocated, and every position any client is allocated.
- **Do not port:** the client library's side (C# `Provider/InstrumentFeed.cs`, `Provider/Client.cs`, `Strategy/`): one
  ring reader and one book per process, a client per strategy. It changes no layout, framing or enum.
- **PORT-IF the C++ side has a client of its own:** after asking for an instrument it must send `AllocatePosition` for
  every instrument it trades and wait for the echo; without it the client has no position and its orders are refused
  with `PositionNotAllocated`.
- **Deploy in lockstep:** a C# client built after this change asks for positions with `AllocatePosition`; a server
  without P55 ignores that message and the client waits for the reply for ever. The C# clients and the C++ server go
  out together.
- **Verification (C#):** a backtest with two strategy clients, 14 instrument requests and 4 position requests: each
  client holds a position row only where it trades; an order on an instrument a client only reads is refused with
  `PositionNotAllocated`; results equal the same run before the change.

### P56. MUST PORT: the server loads every position of its own that is not flat at startup (C# `Provider/Server.cs` `LoadPositions`, `Provider/Context.cs` `GetInstrumentHeaderIdBySymbol`; 2026-12-04)

- **Why.** Since P55 a position is loaded only when a client asks for it. A position whose strategy is not started
  would then be in its file and nowhere else: not shown, not counted in the firm's risk, not tradable.
- **What C# does.** `Server.LoadPositions()` is called once at startup, after the instrument headers are published and
  before the server accepts clients. For each `*.position` file in the server's own `Positions` folder it reads the last
  line. Empty or `Quantity == 0`: nothing. Otherwise it finds the instrument header whose symbol is the file's name
  (without the extension), then does, in this order: the server-wide instrument allocation (id, book row, ring, the
  `AllocateInstrument` event that subscribes market data, strategy 0's instrument set; no admin reply), the server's
  own position rows (P55), and strategy 0's position.
- **A symbol that is not listed.** The file is skipped, every other file is still loaded, and then the call fails
  loudly naming each such symbol. The host decides what to do with that failure; it must not be swallowed.
- **Idempotent.** A position that is already allocated is left as it is (the live row is fresher than its file).
- **Then each stopped strategy's own position (same routine, second step).** Every line of a client's position files
  now carries `"ServerName":"<the server's name>"`, written by the C# Logging right after `"Symbol"` inside
  `"OrderHeader"` (nothing for C++ to write). The routine goes through every folder under the strategies folder of the
  clock's mode, skipping strategy 0's own folder and any GUI name, and reads the last line of each `*.position` file in
  its `Positions` folder. It takes a file when the line is not flat and its `ServerName` equals this server's name; a
  line with another name or none is left alone. For a file it takes: the client id of that strategy name, creating the
  client Detached if the server has not seen the name (a socket header built from the server's name, the strategy's
  name, the standard channel lengths and process id 0; then exactly what `LoadClients` does with a persisted header);
  the per-client instrument allocation **with** its admin reply, though no process reads it (Logging's tap names that
  client's fill and position files from the reply; without it they are written as `UnknownSymbol_<id>`); and the
  per-client position allocation of P55.
- **Port:** the same routine and its call at the C++ server's startup. No layout, framing or enum change.
- **Verification (C#, in a backtest, called by hand):** three files written into the server's folder: 7 lots in an
  instrument nobody held a position in, a flat one, and one for a symbol that is not listed. After the call the server
  held 5 position rows where it had 4, the new one with quantity 7; the flat one was not loaded; the call failed naming
  the unlisted symbol. Three stopped strategies each with a position file: the one whose line named this server was
  given a client id and its 10 lots; the one naming another server and the one naming none were not.

### P57. MUST PORT: profit is valued by PointValue; Multiplier stays the contract size (C# `Data/Instrument.cs`, `Provider/Context.cs`, `Execution/Order.cs`, `Provider/Server.cs`; 2026-12-04)

- **Why.** Profit was the price move × `Multiplier`, the contract's size in its own unit. For a product quoted in cents
  (grains, soybean oil, livestock) or in percent of face (ZN, ZB, ZF) that is 100× the money: MZC bought 2 at 450.00 and
  sold at 453.00 read 3 000, where the truth is 3 × $5 × 2 = $30. This supersedes "The grains … not to be fixed in C++"
  in section 9.
- **Layout.** `InstrumentHeader` gains `double PointValue` right after `TickSize`: what a price move of 1.0 is worth in
  the contract's `Currency` (ES 50, MZC 5, ZN 1 000), 0 when unstamped. In the same release `Currency` moves up beside
  the other one-byte fields, followed by three reserved bytes (written as 0). The whole struct, measured on .NET 10:
  the 4-byte header @0, `InstrumentType` @4, `CoreGroupId` @5, `TradingStatus` @6, `ProductGroupId` @7, `Currency` @8,
  reserved @9 to @11, `Exchange` @12, `Root` @20, `TickSize` @28, `PointValue` @36, `InverseTickSize` @44,
  `DisplayFactor` @52, `InstrumentHeaderId` @60, `InstrumentId` @64, `ExchangeInstrumentId` @68, `ProductGroupRoot` @72,
  `TradingStatusTimestamp` @76, `ExchangeMakerFee` @84, `ExchangeTakerFee` @92, `ClearingFee` @100 (P59 splits the
  exchange fee in two). Still 128 bytes; `FutureHeader` (145),
  `LeggedHeader` (192) and `InstrumentHeader256` (256) keep their sizes, and `Multiplier` keeps its place in both.
  `DisplayFactor` is kept. This replaces every offset an earlier entry gives for this struct (`Currency` at 72, the
  fees at 73 and 81). A reader on the old layout misreads every field after `ProductGroupId`, so C#, C++ and every
  Mirror end deploy together.
- **Not a tick value.** The tick's worth is `PointValue × TickSize` and is derived where it is shown, never stored: a
  stored one would need rescaling at every tick-size change.
- **Who writes it.** Whoever builds the header: the CME server, from the security definition. The definition gives a
  tick value (`MinPriceIncrementAmount`), so the point value is that over the tick size, and that field is wrong for
  some products as Databento ships it (ZC, ZS, ZW, ZO, KE, XC, XK, XW, ZN, ZB, ZF, SI and others; Spec.md "Profit is
  valued by PointValue"). The Databento import is taking a per-product point value table for that reason; the C++
  server needs the same numbers. The source is the user's decision.
- **Instrument.** `Multiplier` unchanged (the contract size, from `FutureHeader.Multiplier`). New `PointValue`, the
  header's, read once in the `Future` constructor; spreads and Forex keep 1.0. `UsdMultiplier` becomes `UsdPointValue`
  = `PointValue × rate`; `GetValue` and `GetProfit` go through it, and both `PositionHeader::OnFill` calls in `OnFill`
  and the position transfer pass `UsdPointValue` where they passed `UsdMultiplier`. Same cost per fill.
- **Refusal.** `AllocateInstrument` refuses a future whose `PointValue` is not > 0, beside the exchange-rate check and
  above `AcquireLock()`: `ServerContext.ThrowIfPointValueIsNotValid(<root>): PointValue is <value>, must be greater
  than 0; re-import its InstrumentDetails with a PointValue.`
- **Port:** the field and the moved offsets, `PointValue` written into every header the server builds,
  `PointValue`/`UsdPointValue`, the refusal.
- **Verification (C#):** a scratch program on the built libraries measured the offsets above; allocated MZC (Multiplier
  500, PointValue 5, 2 lots 450 → 453 = $30), ES (50 and 50) and ZN (100 000 and 1 000); refused a future with
  `PointValue` 0 and allocated the next one normally; a scheduled tick halving left `PointValue` at 50.

### P58. MUST PORT: risk limit requests (C# `Provider/Allocate.cs`, `Provider/Context.cs`, `Provider/Server.cs`; 2026-12-04)

- **Why.** A workspace asks for new limits and a workspace approves or denies the ask; see Spec.md "Risk limit
  requests". There are no permission checks.
- **Wire.** `ControlType::RiskLimitRequest = 203`. `RiskLimitRequest`, packed, 41 bytes (measured on .NET 10): the
  4-byte control header (type 203) @0, `int32 ClientId` @4, `int32 StrategyId` @8 (0 the firm's limit, otherwise that
  strategy's), `uint8 State` @12 (`None` 0, `Requested` 1, `Approved` 2, `Denied` 3), and the existing 28-byte
  `RiskLimit` @13 (`InstrumentId` @17, `Timestamp` @21, the three limits @29, @33, @37). It arrives on the instrument's
  execution channel, like `ControlRiskLimit`.
- **Array.** `<server>/RiskLimitRequests`, `LocalPositionsCapacity` rows of `RiskLimitRequest`, indexed by
  `GetLocalPositionIndex(strategyId, instrumentId)`, created right after `LocalRiskLimits` (every later array id moves
  by one, so the Mirror layout hash changes). The per-client position allocation writes a blank row (State 0,
  `RiskLimit.InstrumentId` -1, Timestamp MinValue, the header set) right after it loads that strategy's limit row.
- **Server.** The execution channel's switch hands type 203 to `OnRiskLimitRequest`: (1) the row for the request's
  `StrategyId` and `RiskLimit.InstrumentId`; (2) `Requested`: write the request with `RiskLimit.Timestamp = Clock.Now`
  over whatever was there, done; (3) otherwise, unless the row's State is `Requested` and its `RiskLimit.Timestamp`
  equals the message's, do nothing; (4) `Approved`: apply the row's three limits exactly as the risk-limit edit does
  (the firm's row for strategy 0, otherwise the strategy's; stamp `Clock.Now`; put it on record), then for either answer
  write a blank row. The edit (`ControlRiskLimit`) and the approval now share that one write (`SetRiskLimit`).
- **Not on the C++ side:** the widgets, the Logging line.
- **Verification (C#):** see Spec.md; 19 checks on the real path, all passed.

### P59. MUST PORT: fees come from a file per product, maker and taker (C# `Data/Fees.cs`, `Provider/Context.cs`, `Data/Instrument.cs`; 2026-12-04)

- **Why.** The header's fee fields had no source; every header read 0.
- **Header.** The single `ExchangeFee` is replaced by two: `double ExchangeMakerFee` @84 (our order was the passive
  one; negative is a rebate) and `double ExchangeTakerFee` @92; `double ClearingFee` is at @100. Each is for one
  contract and in dollars, whatever currency the contract quotes in. The rest of the layout is P57's.
- **File.** `<server>/Fees/<exchange> <root>.fees`, for example `XCME ES.fees`: one per product, static JSON, the whole
  file one object `{ "Exchange": "XCME", "Root": "ES", "ClearingFee": 0.25, "ExchangeMakerFee": 0.4,
  "ExchangeTakerFee": 1.38 }`. The `Fees` folder is made with the server's other folders.
- **Server.** As each instrument header is published, the server sets the header's three fees from the file of that
  header's `Exchange` and `Root`, for futures and spreads alike. A product's file is read at its first header and kept,
  so it is read once however many expiries follow. No file: all three 0. A file whose `Exchange` and `Root` are not the
  product it is filed under: fail loudly, naming the file. An edit to a file takes effect at the next server start.
- **Verification (C#):** see Spec.md "Fees".

### P60. MUST PORT: the position row is 128 bytes and banks each fill's fees (C# `Execution/Order.cs`, `Provider/Server.cs`; 2026-12-04)

- **Layout.** `PositionHeader` is 128 bytes (it was 57), measured on .NET 10: the 4-byte header @0, `OrderHeader` @4,
  `Quantity` @32, `AvgPrice` @36, `RealizedProfit` @44, `QuantityTraded` @52, `AlgoStatus` @56, seven reserved bytes
  @57 to @63 (0), `double ExchangeFees` @64, `double ClearingFees` @72, and the rest to 128 reserved (0). Nothing that
  existed moves. A row in `ServerPositionHeaders` and `LocalPositionHeaders` is now 192 bytes (64-byte row header plus
  128), not 128: both regions change length, so the old ones must be deleted while the server is stopped, and the
  Mirror layout hash changes.
- **At each fill**, on both rows it touches (the server's and the strategy's), unless the fill's type is `Transfer`:
  `exchangeFee = |quantity| × (type == Maker ? ExchangeMakerFee : ExchangeTakerFee)` and
  `clearingFee = |quantity| × ClearingFee`, where the fees are the instrument header's and are dollars already: no
  currency rate is applied to a fee, only to the price profit. Then `ExchangeFees +=
  exchangeFee`, `ClearingFees += clearingFee`, `RealizedProfit -= exchangeFee + clearingFee`. An `Auction` fill pays the
  taker's fee. A `Transfer` fill changes none of the three. The price profit is then added to `RealizedProfit` exactly
  as before.
- **So** `RealizedProfit` is after fees, and the two totals say how much of it was fees (negative: earned).
- **Files.** A position line carries `"ExchangeFees"` and `"ClearingFees"` by name (the C# Logging writes them); the
  startup load (P56) restores both with the rest of the row, and a line without them reads 0.
- **Verification (C#):** ES with maker 0.40, taker 1.38, clearing 0.25: a maker buy of 2 at 6000 gives exchange 0.80,
  clearing 0.50, realized −1.30; a taker sell of 2 at 6001 gives 3.56, 1.00, 95.44; a transfer of 3 changes nothing; an
  auction sell of 3 at 6001 gives 7.70, 1.75, 90.55. On a yen contract (point value 500 yen,
  rate 0.0064) with maker −0.30, taker 0.95, clearing 0.20: a maker buy of 1 at 50000 gives exchange −0.30, clearing
  0.20, realized 0.10; a taker sell of 1 at 50010 gives 0.65, 0.40, 30.95 (the price profit is 32.00).

### P61. MUST PORT: the future header carries the contract's own month (C# `Data/Instrument.cs`; 2026-12-05)

- **Layout.** `FutureHeader` gains, after `bool IsFrontMonth` @144: `uint8 ContractYear` @145 (years since 2000: 27
  for 2027), `uint8 ContractMonth` @146 (1 to 12) and `uint8 ContractDay` @147 (the day for a daily or weekly contract,
  0 for a monthly one). `FutureHeader` is 148 bytes (was 145), inside the 256-byte `InstrumentHeader256`; nothing moves.
  `InstrumentHeader` keeps its three reserved bytes @9 to @11.
- **Who writes it.** Whoever builds a future's header: the CME server from the security definition's tag 200
  (`MaturityMonthYear`, `YYYYMM` or `YYYYMMDD`), not from the last trade date: CLF7 is year 27, month 1, though it
  last trades on 2026-12-21. All three 0 when unknown.
- **Nothing reads them yet**, in C# or C++.
- **Verification (C#):** see Spec.md "The future header carries the contract's own month".

### P62. MUST PORT: who started a trade, AggressorSide (C# `Data/Tick.cs`, `Data/MarketByPrice.cs`; 2026-12-05)

- **Wire.** The `Trade` message's signed byte after `TickHeader` (was `Direction`) is `AggressorSide`: `Sell` −1, `None`
  0, `Buy` 1 (unchanged), plus `Auction` 2 and `Hidden` 3. Same byte, same 37 bytes. The CME server keeps writing 1, −1
  and 0 from tag 5797; `Auction` and `Hidden` are for later sources.
- **Book.** A trade takes lots off displayed levels only when it is `Buy` (off the asks) or `Sell` (off the bids). Any
  other value changes nothing. Do NOT negate the byte to find the side: `Auction` would read as a side.
- **Verification (C#):** see Spec.md "Who started a trade".

### P63. MUST PORT: each fee is a rate and a type, per contract or basis points (C# `Data/Fees.cs`, `Data/Instrument.cs`, `Execution/Order.cs`; 2026-12-05)

- **Why.** Forex venues and their clearers charge basis points of the traded value, not dollars per contract.
- **Fee.** 9 bytes, packed: `double Rate` @0, `FeeType` @8 (byte: `PerContract` 0, `BasisPoints` 1). A per-contract rate
  is dollars per contract as before; a basis-point rate is basis points of one contract's dollar value at the fill price.
- **Header.** `Fee ExchangeMakerFee` @84, `Fee ExchangeTakerFee` @93, `Fee ClearingFee` @102 (type bytes @92, @101, @110),
  replacing P59's three doubles @84/@92/@100. Rest of the 128 bytes unchanged.
- **File.** Each fee is an object: `{ "Exchange": "XCME", "Root": "6E", "ClearingFee": { "Rate": 0.1, "FeeType":
  "PerContract" }, "ExchangeMakerFee": { "Rate": 0.2, "FeeType": "BasisPoints" }, ... }`; no `FeeType` means per contract.
- **Fill.** cost = Rate for per contract, Rate × 0.0001 × |price × point value × USD rate| for basis points; the row banks
  contracts × cost, as in P60. Example: 6E maker 0.2 bps, buy 3 at 1.0850, point value 125,000: 8.1375.
- **Verification (C#):** see Spec.md "Fees per contract or in basis points".

### P64. MUST PORT: instrument header layout, definitions, periods, names and new types (C# `Data/Instrument.cs`, `Data/Symbology.cs`, `Data/InstrumentDetails.cs`, `Data/Venue.cs`; 2026-12-05)

- **Why.** One owner per fact (the definition structs shared by catalog and header), names that never move (the contract's
  period, not its last trade date), and every instrument type. Supersedes P61 (contract bytes) and the offsets of P57, P59 and P63.
- **InstrumentHeader (128 B).**
  - `Header<InstrumentType>` @0.
  - Definition @4: `InstrumentType` @4, `Currency` @5, `TickRuleType` @6 (byte), reserved @7, `Exchange` String8 @8, `Root`
    String8 @16, `ProductGroupRoot` String4 @24, `ExchangeInstrumentId` int @28, `PointValue` @32, `Multiplier` @40,
    `DisplayFactor` @48.
  - Run time: `InstrumentHeaderId` @56, `InstrumentId` @60, `CoreGroupId` @64, `TradingStatus` @65, `ProductGroupId` @66,
    reserved @67-71, `TradingStatusTimestamp` @72, `TickSize` @80, `InverseTickSize` @88, `Fee ExchangeMakerFee` @96,
    `ExchangeTakerFee` @105, `ClearingFee` @114 (P63's 9-byte Fee), reserved to 128. P73 changes this from @67:
    `IsImpliedMatching` @67, the band @68 and @72, and the six fields after it 4 bytes down.
  - `TickSize` is run time (it can change); writing it always writes `InverseTickSize` = 1 / TickSize, exact in decimal.
- **ContractPeriod (8 B).**
  - Fields: `PeriodType` @0 (`Month` 0, `Day` 1, `Week` 2, `Quarter` 3), `Year` int16 @1, `Month` @3, `Day` @4, `Week` @5,
    2 reserved.
  - Text: `2027-01`, `2027-01-20`, `2027-01w3`, `2027-Q1`. For a quarter, `Month` is its first month.
- **FutureHeader (161 B).** `LastTradeTimestamp` @128, `FirstPositionTimestamp` @136 (MinValue when none), `Contract` @144,
  `SettlementType` @152 (`Unknown` 0, `Cash` 1, `Physical` 2), `AssetClass` @153 (P74), reserved to 160, `IsFrontMonth` @160. `Multiplier` and
  `MaturityDate` are gone from here (`Multiplier` is in the definition; `MaturityDate` was the last trade).
- **OptionHeader (164 B).** `StrikePrice` @128, `LastTradeTimestamp` @136, `Contract` @144, `OptionType` @152 (`Put` 0,
  `Call` 1), `ExerciseType` @153 (`European` 0, `American` 1), `SettlementType` @154, `AssetClass` @155 (P74), reserved to 160,
  `UnderlyingInstrumentHeaderId` @160 (-1 none).
- **StockHeader (169 B).** `Isin` String16 @128, `PrimaryExchange` String8 @144, `ListingDate` @152, `RoundLotSize` int @160,
  `ShortSaleStatus` uint8 @168 (P73, P79).
- **PerpetualHeader (176 B).** `FundingInterval` @128, `IsInverse` @136, reserved to 144, `FundingRate` @144,
  `NextFundingTimestamp` @152, `MarkPrice` @160, `IndexPrice` @168.
- **Other types.**
  - **Pair and index:** `InstrumentHeader` alone. A pair's base and quote are its `Root` ("BTC-USDT") and its `Currency`.
  - **LeggedHeader (184 B):** `LegCount` @128, reserved @132-135, `LegHeader` ×6 @136.
- **Enums.** `InstrumentType` adds `Index` 57 and `Perpetual` 58. `Currency` adds `USDT` 14, `USDC` 15, `BTC` 16, `ETH` 17.
  `TickRuleType`: `None` 0, `RuleN` = CME tag 6350's value N (1-4 and 13-18 seen on 2025-11-24 and 2026-11-24).
- **Venue.** TickHeader byte 1 = `Venue` (`Own` 0, `XNAS` 1 … `FINC` 19); OrderTarget's last reserved byte = `Venue`. Every
  CME tick and order keeps 0.
- **Names.** Symbol strings use the contract period: `Future XCME ES 2026-12`, a daily `Future XCBT ZCD 2026-12-10`, a spread
  `Spread XNYM CL -2027-01 +2027-02`. AllocateInstrument carries the symbol and Logging names files by it, so the box's
  position, fill and risk-limit files are renamed with the one-to-one map the catalog rewrite keeps.
- **Server.**
  - Allocation refuses a traded type with `PointValue` 0 (spread and index exempt) and any inverse perpetual.
  - The front month comes from CME's lead-month flag live, as before.
- **Deploy.** With the Mirror and the box in one step.
- **Verification (C#):** see Spec.md "Instruments: definitions, periods, names and venues".

### P65. MUST PORT: variable tick bands in the last 64 bytes of every instrument row (C# `Data/Instrument.cs`; 2026-12-05)

- **Why.** CME's variable tick rule (tag 6350) sets the tradable step by price, can be negative and asymmetric (rule 1: tick
  10 below -500, 5 from -500 to 500, 10 above 500), and changes over time (rules 17/18 to four levels a side, 2026-06-28).
- **Layout.** Bytes @192..255 of every 256-byte instrument row, for every type: 8 x `{ int32 FromTicks; int32 StepTicks }`,
  lowest first, in ticks of the row's `TickSize`. Band i applies from FromTicks up (inclusive); an exclusive CME bound is
  the next grid price ("P > 500" on a 5 grid = 101). First band normally FromTicks = INT32_MIN. StepTicks 0 = unused slot;
  all slots 0 = a fixed grid.
- **Who writes.** The CME server, from the instrument's tag 6350 and CME's tick table, as it publishes the row and whenever
  the table changes; write all 64 bytes in one row write. The grid (`TickSize`) of a variable-tick instrument is the rule's
  finest step (tag 969).
- **Reading.** Step at a price = StepTicks of the last used band with FromTicks <= price; 1 if none.
- **Verification (C#):** see Spec.md "Tick bands".

### P66. SHOULD PORT: market by price from orders, for MDP3's order book (C# `Data/MarketByPriceFromOrders.cs`; 2026-12-06)

- **What.** Turns order events (add +quantity, reduce and cancel -quantity, prints ignored) into each side's full-depth level
  totals and the 64-tick book: after each event the level's total goes into the book; when the event empties the book's best
  level, every level between the old window's far edge and the new one's is written from full depth (the next best is found
  in full depth when the old window holds nothing). A snapshot rebuilds both sides and fills the book from full depth.
- **Snapshot in parts and Reset.** `BeginSnapshot(book, bestBidTicks?, bestAskTicks?)` clears full depth and the book and
  marks it not valid (each side's array centres on the given best price, from the 10-level book, or on its first order when
  none); `AddSnapshotOrders(side, orders)` adds one part; `EndSnapshot(book)` fills the book and marks it valid, unless a
  part did not go in or a `Reset` came in between. The one-message snapshot is those three calls. `Reset(book)` empties the
  book and marks it not valid until a snapshot ends whole; the feed handler calls it on a packet gap, a channel reset or a
  failed check against CME's 10-level book.
- **Feed handler's contract** (it owns the order-id table: side, price, quantity per live order): New = add; Delete =
  cancel of the whole remaining quantity; Change to a smaller quantity at the same price = reduce by the difference; Change
  of price or to a larger quantity = cancel at the old price, then add at the new. Outright orders only.
- **Full depth.** Per side: int quantities over 131,072 ticks (P77) centred on the side's best at the last snapshot (or its first
  level), a 2,048-word occupancy bitmap for "next level worse than X" (LZCNT below for bids, TZCNT above for asks), and up to 64
  (ticks, quantity) entries outside the array. Use 64-bit arithmetic for the offset of an extreme price (int max/min).
- **Failure.** A level going negative, an unknown action or a 65th far price: empty the book and stop applying until the next
  snapshot. Never throw on the feed thread.
- **Why port.** The live book built from MDP3's order book needs the refill too; a book fed only changed levels loses the
  levels its window newly reaches when the best empties. No implied prices are published today, so the book is outright
  only.
- **Verification (C#):** see Spec.md "Market by price from orders".

### P67. MUST PORT: a reduce-only algo switch (C# `Execution/Order.cs`, `Provider/RiskLayer.cs`, `Provider/Server.cs`; 2026-12-07)

- **Wire.** `AlgoStatus` gains `ReduceOnly = 2`, in `ControlAlgoStatus` and the position row; value 0 is renamed `Stopped`
  (was `Paused`; Live 1 unchanged). Write the name "Stopped" in position files and audit lines (C# still reads "Paused").
  `OrderRejectedReason` gains `PositionNotReduced = 48`, in the discarded set; 46 is renamed `AlgoIsStopped` (was `AlgoIsPaused`).
- **Gate.** An algo order passes the stop gate while neither switch is **Stopped** (was: both Live):
  ```
  CanAlgoTrade(strategyId, instrumentId) = LocalPositionHeaders[strategyId, instrumentId].AlgoStatus != Stopped
                                           and ServerPositionHeaders[instrumentId].AlgoStatus != Stopped
  ```
- **Server RiskLayer.** For an algo order (not a cancel) while the **master** (`ServerPositionHeaders[instrumentId]`) is
  ReduceOnly, before the per-leg quantity check: on every leg, with legSide = orderSide × sign(weight) as for the position
  room, room = legSide > 0 ? max(-Position, 0) - WorstWorkingLongQuantity : max(Position, 0) + WorstWorkingShortQuantity
  (the server's WorkingRisk row: the firm's); the order's |quantity| must be ≤ its current worst + room / |weight| (the same
  form as the position room); else refuse `PositionNotReduced`. A strategy's own ReduceOnly is not checked on the server: its
  client checks it against the strategy's own working orders.
- **OnControlAlgoStatus.** Cancel the algo orders the switch governs (`CancelAlgoOrders`) for ReduceOnly as for Stopped, i.e.
  for any status but Live.
- **Verification (C#):** see Spec.md "Algo stop", "Reduce only".

### P68. MUST PORT: implied lots take no outright level (C# `Data/Tick.cs`, `Simulator/ServerSimulator.cs`; 2026-12-07)

- **Wire.** `AggressorSide` (the signed byte after the `Trade`'s `TickHeader`) gains `ImpliedBuy = 4` and `ImpliedSell = 5`.
  `Sell` −1, `None` 0, `Buy` 1, `Auction` 2, `Hidden` 3 are unchanged. No layout change.
- **Split.** One matching event with implied lots is sent as two `Trade`s with the same exchange timestamp: the outright part
  first (`Buy`/`Sell`, outright lots per price), then the implied part (`ImpliedBuy`/`ImpliedSell`, implied lots per price).
  A fully implied fill sends only the implied `Trade`; a fully outright one is a single `Trade` as before. A price can appear
  in both. Spread-leg prints (no aggressor) stay `None`.
- **Book.** Nothing new: as in P62, only `Buy` and `Sell` take lots off displayed levels, so an implied `Trade` changes nothing.
  The server still broadcasts it. An equal exchange timestamp is applied (only a strictly older one is refused).
- **Sign.** `GetSign` is the aggressor's direction: +1 for `Buy` and `ImpliedBuy`, −1 for `Sell` and `ImpliedSell`, 0 otherwise.
  Never use it to move a book or fill a queue; test `Buy`/`Sell` by name.
- **CME server.** Superseded by P71's rule (from the orders each trade entry lists). The structural rule first written here
  (an aggressor's entry, then the following no-aggressor entries of other instruments as its implied part) is not to be built.
- **Verification (C#):** see Spec.md "Implied trades". The solution builds; no C# code writes the implied sides yet.

### P69. MUST PORT: the book counts the ticks it refuses (C# `Data/MarketByPrice.cs`; 2026-12-07)

- **Layout.** `MarketByPrice64` gains `int32 RefusedTickCount` right after `NicTimestamp`: 664 → 668 bytes, so the
  `<server>/MarketsByPrice` row grows too. Every process that maps it redeploys together; bundle it with the next CME
  production restart, which already breaks the layout (P53, P64).
- **Behaviour.** One helper, `TryStamp(const TickHeader&)`: if the tick's `ExchangeTimestamp` is strictly older than the
  book's, increment `RefusedTickCount` and return false; else stamp `ExchangeTimestamp`, `SendingTimestamp`, `NicTimestamp`
  and return true. `TrySet` and `TrySetAsDeltas` both call it in place of their own compare and stamps; `OnTrade` reaches
  it through `TrySetAsDeltas`. In `TrySetAsDeltas` the snapshot check comes first, then `TryStamp`.
- **Writer and reset.** Written only by the book's one writer (the server thread applying the book, under the row's lock),
  like the timestamps beside it. `Clear` keeps it; a new row at allocation starts it at 0.
- **Reader.** The CME server's health output reads it from the book row (the ILink session adds that read once the struct
  has it). Non-zero = a bug in the builder that fed that instrument; see Spec.md "Refused ticks".
- **Verification (C#):** the Data project builds with 0 errors.

### P70. MUST PORT (if not already in C++): no wrap at the ends of the int range in market by price from orders (C# `Data/MarketByPriceFromOrders.cs`; 2026-12-07)

- This is the C++ session's own §29 (csharp_alignment_report), now in C#. Port it exactly if C++ does not already match:
  - `PriceLevelsByTicks::GetBaseTicks(anchor) = clamp((int64)anchor − width/2, INT32_MIN, (int64)INT32_MAX − width + 1)`,
    used by `Clear` and by `TryAdd`'s first-level centring.
  - `TryAdd`: `int64 offset = (int64)ticks − baseTicks; if ((uint64)offset >= (uint64)width) → outlier`.
  - `GetQuantity`: the same 64-bit offset and unsigned compare.
  - `Fill`: `int64 edgeTicks = (int64)bestTicks + step * 63`, compared in 64-bit.
  - `Refill`: `int64 newEdgeTicks = (int64)best + step * 63`; the walk's start `clamp(step * max(step * ((int64)emptiedBest +
    step * 63), step * (int64)best), INT32_MIN, INT32_MAX)`; the edge compared in 64-bit.
- **Verification (C#):** the case that hung (asks MaxValue−10 and MinValue+5, bids MinValue+10 and MaxValue−5) gives best ask
  MinValue+5 and best bid MaxValue−5, then MaxValue−10 and MinValue+10 after both bests are cancelled; ordinary prices are
  unchanged. The solution builds.

### P71. MUST PORT: leg trades, and one rule for every print (C# `Data/Tick.cs`, `Data/MarketByPrice.cs`, `Simulator/ServerSimulator.cs`, `Data/OwnOrderFilter.cs`; 2026-12-07)

- **Wire.** `AggressorSide` gains `LegBuy = 6` and `LegSell = 7`: an aggressor in another book whose implied match took
  displayed asks (`LegBuy`) or bids (`LegSell`) here. All other values are unchanged (P68). No layout change. In tick files a
  print stays `MarketByOrderAction::Trade` (3) and byte 0 of its packed word holds the `AggressorSide`.
- **Book.** One helper owns which prints move a book:
  `TryGetTakenSide(aggressorSide, out takenSide)` returns true for `Buy`/`LegBuy` (takenSide = `Sell`, the asks) and for
  `Sell`/`LegSell` (takenSide = `Buy`, the bids); false for every other value. `MarketByPrice64::OnTrade` step 1 calls it in
  place of its `Buy`/`Sell` test, so a leg print takes its lots at once. `IsSeller(aggressorSide)` = `Sell`, `ImpliedSell` or
  `LegSell`: the print rides the ask array in a market-by-order message. `GetSign` is unchanged: 0 for legs.
- **The rule (CME server, `BookBuilder::PublishTrades`), agreed by the C#, CME and Databento sessions.** Per instrument, per
  trade entry of template 48 with the orders it lists (dealt from the event's one order queue, P76; never pooled with other
  entries of the same TransactTime):
  1. Under an aggressor entry, skip the first listed order (the aggressor's own).
  2. Listed orders on the side opposite the aggressor: outright lots, `Buy`/`Sell`.
  3. Every other listed order (under a side-N entry, or on the aggressor's own side): leg lots on the side it rested, `LegBuy`
     for an ask, `LegSell` for a bid.
  4. The aggressor entry's quantity less its outright lots and its own-side leg lots: `ImpliedBuy`/`ImpliedSell` (corrected
     2026-12-09, P76).
  5. A side-N entry whose listed orders rest on both sides: `Auction` (one side: a leg, step 3).
  6. Publish one `Trade` per kind, outright then implied then leg, at the entry's exchange timestamp, at the end of the
     packet the entry is read in (P78).
  A listed order's side comes from the order table, seeded from the market-by-order snapshot. An order the table does not
  hold keeps its lots, takes its side from the best bid/ask before the event, and increments `GhostFills` (one counter per
  channel, beside the book counters; non-zero after a seeded start is a table bug). A side-N entry's lots that no listed
  order covers stay a `None` print and increment `UnlistedTradeLots`. The lots listed after the aggressor's own order
  (outright plus own-side legs; the aggressor's own LastQty is q less own-side lots, so it never counts) above the entry's
  quantity, a listed order with no open entry, or an overflow order at another TransactTime: the converter throws;
  live counts each as a bug.
- **Overflow.** Decided by the user 2026-12-11 (P78, replacing the wait of P76): an overflowing entry goes out at once, its
  unlisted lots outright, and is never corrected.
- **Simulator (C# only, for reference).** The simulator fills its queues on outright and leg prints, never on implied ones;
  there is nothing to port beyond the book step above unless a C++ simulator exists.
- **Acceptance.** ZL 2026-11-24, per entry (Databento): outright 151,617, implied 32,156 (P76), legs 64,272 + 18 same-side,
  auction 23 entries of 661 lots. On a recorded MDP3 day, BookBuilder run offline must reproduce the Databento conversion's
  labels per instrument and exchange time.
- **Verification (C#):** a scratch test feeds every value through `MarketByPrice64.OnTrade`. `Buy`/`LegBuy` take asks,
  `Sell`/`LegSell` take bids, and implied/auction/none change nothing. Old `Buy`/`None` bytes read back as `Buy`/`None`. The
  converter's staging ZL file replays through the simulator with every print seen per kind, and no fill from an implied
  print (Spec.md "Implied trades"). The solution builds.

### P72. MUST PORT: position orders (C# `Execution/Order.cs`, `Provider/Context.cs`, `Provider/Server.cs`, `Strategy/Algo.cs`; 2026-12-07)

- **Wire.** `OrderType` gains `PositionOrderTarget = 19` and `PositionOrderState = 20`. New `uint8` enums:
  - `PositionOrderType { Pegged = 0 }`;
  - `ReferencePriceType { Best = 0, Mid = 1 }`.
- **Layout.** Both rows are `Pack = 1`, 64 bytes, padded at the tail. `OrderHeader` is the existing 28-byte one (`Seq` int32,
  `OrderId` uint64, `ExchangeTimestamp`, `NicTimestamp`). `Header<OrderType>` is 4 bytes, the type in the first, like every
  other row's header. Corrected 2026-12-09: these offsets were first written as if it were 1 byte, so each was 3 too low.
  - `PositionOrderTarget`:
    - @0 `Header<OrderType>`;
    - @4 `OrderHeader`;
    - @32 `PositionOrderType`;
    - @33 `ReferencePriceType`;
    - @34 `PositionOrderTargetStatus` (`OrderStateStatus`: Done 0, Active 1);
    - @35 `TargetPositionQuantity` int32 (signed);
    - @39 `QuantityPerLevel` int32;
    - @43 `TicksFrom` int32;
    - @47 `CreepInterval` (Duration, int64 ns).
  - `PositionOrderState`:
    - @0 `Header<OrderType>`;
    - @4 `OrderHeader`;
    - @32 `PositionOrderStateStatus` (`OrderStateStatus`).
- **Regions.** `<server>/PositionOrderTargets` and `<server>/PositionOrderStates`, `LocalPositionsCapacity` rows each, made as
  `LocalPositionHeaders` is (sparse). Row index `GetLocalPositionIndex(strategyId, instrumentId)` = strategyId ×
  `InstrumentIds.Length` + instrumentId. The server alone writes the targets. The strategy's algo writes the states, and the
  server writes them only to reset them. In C# both are created right after `OrderTargets`, which moves the later array ids;
  that matters only to the C# Mirror's layout hash.
- **Allocation.** `AllocatePosition(clientId, instrumentId)`, right after the `RiskLimitRequest` reset, writes a fresh
  `PositionOrderTarget` and a fresh `PositionOrderState`: the header type set, everything else 0.
- **Server.** `ReadExecution` gains a case for type 19, calling `OnPositionOrderTarget`:
  1. Drop it silently unless `IsValid`: status Done, or `QuantityPerLevel > 0 && CreepInterval > 0 && TicksFrom >= 0`.
  2. The row is the one at (`OrderHeader.OrderId.StrategyId`, `OrderHeader.OrderId.InstrumentId`). Set the copy's `Seq` to the
     row's `Seq` + 1, and both `ExchangeTimestamp` and `NicTimestamp` to `Clock::Now`.
  3. Write the row (seqlock), then `WriteToRecord(strategyId, instrument's CoreGroupId, row)` on the strategy's execution
     channel, as a control's row is.
- **Clients.** A client reading its execution channel ignores type 19, as the C# `Client.OnSocketMessage` does. Without that
  case, the C# client throws `NotImplementedException` on an unknown type.
- **Algo (only if C++ has a port of `Strategy/Algo.cs`).**
  - `Target`/`TryTarget` first read the target row's sequence. When it has moved, copy the row without waiting (keep the last
    good copy while a write is in progress).
  - With an `Active` target, replace the caller's targets with `NewTargets` (the pegged ladder, Spec.md "Position orders"),
    sent best effort.
  - Write the state row (`Active` until the position equals the target, then `Done`; `Done` for a Done target) only when its
    `Seq` or status changes.
- **Lockstep.** See L16.
- **Verification (C#):** the solution builds with no errors. Not yet run in a sim.

### P73. MUST PORT: generic ticks (trading status and exchange statistics), the daily price band, implied matching and AuctionNoCancel (C# `Data/Tick.cs`, `Data/GenericTick.cs`, `Data/Instrument.cs`, `Provider/Server.cs`, `Provider/RiskLayer.cs`; 2026-12-08, records per type 2026-12-09)

Rewritten on 2026-12-09: the shared `SettlementUpdate`/`QuantityUpdate`/`PriceUpdate` layouts of the 2026-12-08 version, and
the `Statistic` record before them, are gone. Port this version only.
- **TickType.**
  - `TradingStatus` (20) is renamed `GenericTick`. The value does not change.
  - `Settlement` (7) is retired. Never send a 7.
- **TickHeader.** The reserved byte @2 is `GenericTickType` (uint8): what a GenericTick holds. Write 0 there on every
  other tick type, as today.
- **GenericTickType** (uint8, file and wire values; reserve all, even the ones you never send):
  - `TradingStatus` 0.
  - 1–26 are Databento's `StatType`: `OpeningPrice` 1, `IndicativeOpeningPrice` 2, `Settlement` 3, `ClearedVolume` 6,
    `OpenInterest` 9, `FixingPrice` 10, `ClosePrice` 11, `UncrossingPrice` 16, `PriceLimit` 17 (both sides; 18 is never
    written and never reused).
  - Not kept (2026-12-11; never send, never reuse): 4, 5, 7, 8 (session low/high, highest bid/lowest offer: build them from
    the book and trades if ever needed), 12, 13, 19, 21–23, 101, 102. MDP3's session high/low and high bid/low offer entries
    are therefore not published. Also not kept (2026-12-12): 14, 15, 20, 24–26 (volatility, delta, indicative close, the
    auction collars): no CME or stock data carries them.
  - `ImpliedMatchingStatus` 100, `ShortSaleStatus` 101 (stocks only, never from CME), `TradingSessionChange` 102, `TickSize` 103 (P80). **Moved from 200-203 on 2026-12-13**: never send a 200-203.
- **Records.** Every one is `Pack = 1`, 64 bytes, `TickHeader` @0 with TickType 20 and its `GenericTickType`, and zeros in
  every byte you do not set. Each type has its own record (C# `<GenericTickType>Update`); the C++ may use one struct per shape
  as long as the bytes match:
  - **A statistic** starts with a 48-byte `StatisticHeader`: `TickHeader` @0, `TradingDate` Timestamp @32 (the trading date
    at its UTC midnight, MDP3 tag 5796; 0 when none), `StatisticFlags` uint8 @40 (tag 731 SettlPriceType as bits: `Final` 1,
    `Actual` 2, `TradingTick` 4, `Intraday` 8), `IsDeleted` bool @41, zeros to 48. Its own fields start @48:
    - `Price` double @48 and `Quantity` int64 @56: `OpeningPrice`, `IndicativeOpeningPrice`, `ClosePrice`,
      `UncrossingPrice`.
    - `Price` double @48: `Settlement` (it moves from @32, where your `Settlement` had it), `FixingPrice`.
    - `Quantity` int64 @48: `ClearedVolume`, `OpenInterest`.
    - `PriceLimit`: `Ticks` int32 @48, the limit in grid ticks (`price × InverseTickSize`, rounded, with the tick size now),
      and `Side` int8 @52: `Buy` 1 for the upper limit, `Sell` -1 for the lower. One record per side.
    - A price the source does not give is NaN; a quantity it does not give is `INT64_MIN`.
  - **A status** has its own fields from @32:
    - `TradingStatusUpdate` (type 0): `TradingStatus` @32 (the full list since 2026-12-12: P79), reserved @33–@37,
      `TradingStatusReason` uint16 @38 (Databento's `StatusReason` numbers, in C# `Data/GenericTick.cs`). Leaving @38 zero
      is correct (none). **Your status message must zero bytes 33–63**; check that it does. (The 2026-12-09 version had
      `IsTrading`, `IsQuoting` and an action @33–@37: deleted on 2026-12-12, never send them.)
    - `ImpliedMatchingStatusUpdate` (100): `IsImpliedMatching` bool @32.
    - `ShortSaleStatusUpdate` (101): `ShortSaleStatus` uint8 @32 (P79). Stocks only.
    - `TradingSessionChangeUpdate` (102): the header alone.
- **TradingStatus.AuctionNoCancel = 5**: the window before an open when the exchange takes new orders but no change or
  cancel. `RiskLayer.MaySend` allows a create only in it (C# `Provider/RiskLayer.cs`); mirror that wherever the C++ gates on
  status (the rule is now a per-venue table: P79).
- **Header layout.**
  - `InstrumentHeader` (128 B): `IsImpliedMatching` bool @67 (was `_reserved0`); `UpperTicksBound` int32 @68 and
    `LowerTicksBound` int32 @72, the daily price band in grid ticks. A new header starts with `INT32_MAX` and `INT32_MIN`,
    meaning no bound, and `IsImpliedMatching` false.
  - The six fields after the band move down 4 bytes: `TradingStatusTimestamp` 72→76, `TickSize` 80→84, `InverseTickSize`
    88→92, `ExchangeMakerFee` 96→100, `ExchangeTakerFee` 105→109, `ClearingFee` 114→118.
  - `StockHeader` (169 B): `ShortSaleStatus` uint8 @168 (P79; was `IsShortSaleAllowed` bool). Inside the 256-byte overlay,
    so nothing else moves.
- **Server.** On a generic tick (C# `Server.OnGenericTick`), look up the instrument's header once, then by type:
  1. `TradingStatus`: as today. A closed one (Closed, PostClose or NotAvailableForTrading since P79) ends the session (message-efficiency day, fills count); C# now does that just
     before publishing the status rather than just after. Mirror the order.
  2. `PriceLimit`: write `Ticks` to the side `Side` names (Buy upper, Sell lower) with a volatile store, or `INT32_MAX` /
     `INT32_MIN` when `IsDeleted`. A side CME sends with no price is no bound (decided 2026-12-13): send that side's record
     with `INT32_MAX` (upper) or `INT32_MIN` (lower), never skip it. ES's upper side empties during regular hours, and ZN, GC
     and 6E never have one.
  3. `ImpliedMatchingStatus`: volatile-store `IsImpliedMatching` @67.
  4. `ShortSaleStatus`: volatile-store the stock's `ShortSaleStatus` @168 (C# throws if the instrument is not a stock).
  5. Then write the record to the instrument's data ring, as the settlement was written.
- **Live sources (MDP3).**
  - What you send today as `Settlement` becomes a `SettlementUpdate`, `Price` @48, with `TradingDate` from tag 5796 and the
    flags from tag 731.
  - Open interest and cleared volume become `OpenInterestUpdate` and `ClearedVolumeUpdate`. The opening price, the
    indicative opening price and the fixing price become their records. Session high and low, highest bid, lowest offer and
    VWAP are not kept (2026-12-11): send nothing for them.
    The limits banding message becomes two `PriceLimitUpdate`s, one per side, with `Ticks` computed by the server. The
    server may start sending any of them; C# handles all.
  - The security status message's trading event (MDP3 `SecurityTradingEvent`, tag 1174): `NoCancel` becomes a
    `TradingStatusUpdate` with `AuctionNoCancel`; `ResetStatistics` a `TradingSessionChangeUpdate`; `ImpliedMatchingON` and
    `ImpliedMatchingOFF` an `ImpliedMatchingStatusUpdate`. Take the numbers from your MDP3 schema: CME's pages were
    unreachable from here on 2026-12-08, so C# has the names from Databento's documentation of what it maps from CME, not
    CME's numbers.
- **Lockstep.** See L18. A C# client throws on a TickType it does not know, so the settlement change ships with the band.
- **Verification (C#):** Data, Provider, Simulator, Widget, Mirror and Workspace build. A scratch harness checked every record
  and offset above, `MaySend` for every status and action, and read a real ES status file as GenericTick/TradingStatus with
  bytes 33–63 zero. Not yet run in a sim.

### P74. PORT (not lockstep): AssetClass on futures and options (C# `Data/Instrument.cs`; 2026-12-08)

- `FutureHeader` gains `AssetClass` uint8 @153 and `OptionHeader` gains it @155, each in a byte that was reserved. Nothing
  else moves.
- The value is MDP3 tag 462 `UnderlyingProduct` as CME sends it: `Agriculture` 2, `Forex` 4, `Equity` 5 (CME's crypto futures
  too), `Other` 12, `InterestRate` 14, `Energy` 16, `Metal` 17. Write 0 (`Unknown`) for 255 or a missing tag.
- For an option that comes with no class, C# takes its underlying future's class when the catalog is written. If the C++
  server builds option headers itself, do the same from the underlying's header.
- Not lockstep: an old reader ignores the byte, and an old writer leaves it 0, which reads as `Unknown`.
- **Verification (C#):** both definitions stay 32 bytes, at the offsets above.

### P75. MUST PORT: algo behaviours, the `AlgoState` region (C# `Execution/Order.cs`, `Provider/Context.cs`, `Strategy/Algo.cs`; 2026-12-09)

- **Wire.** `OrderType` gains `AlgoState = 21`. New `uint8` enums, needed only to read the row:
  - `AlgoBehaviour`: Pull 0, PullBids 1, PullAsks 2, PullExits 3, Widen 4, WidenBids 5, WidenAsks 6, WidenEntries 7,
    WidenExits 8, ReduceOnly 9, HedgeOnly 10, Wait 11, Creep 12;
  - `AlgoBehaviourReason` (**renumbered 2026-12-13**; use these values, not the 2026-12-09 ones): Initializing 0,
    InvalidQuote 1, LiquidityGone 2, VolatilitySpike 3, BidAskForecast 4, DailyPriceBands 5, SessionOpen 6, SessionClose 7
    (was EndOfSession), WeekClose 8 (was EndOfWeek), Holiday 9, FlatBy 10, EconomicEvent 11, ReportEvent 12,
    EarningsEvent 13, WeatherEvent 14, DailyStopLoss 15, RollIn 16, RollOut 17 (the last two appended 2026-12-14; not
    lockstep: an old reader leaves bits 16 and 17 unnamed). A reader of a row written by the other numbering names the
    reasons wrongly: deploy the C# and the C++ together.
- **Layout.** `Pack = 1`, 192 bytes:
  - @0 `Header<OrderType>` (4 bytes, the type in the first);
  - @4..@7 reserved;
  - @8 `Timestamp` (int64 ns): when a reason last changed;
  - @16 `ReasonsByBehaviour`: 16 × uint64, indexed by `AlgoBehaviour`, bit n set while `AlgoBehaviourReason` n holds that
    behaviour on;
  - @144..@191 reserved.
- **Region.** `<server>/AlgoStates`, `LocalPositionsCapacity` rows, made as `LocalPositionHeaders` is (sparse). The row index
  is `GetLocalPositionIndex(strategyId, instrumentId)`. The strategy's algo writes it; the server writes it only to reset it.
  In C# it is created right after `PositionOrderStates`, which moves the later array ids; that matters only to the C# Mirror's
  layout hash.
- **Allocation.** `AllocatePosition`, right after the `PositionOrderState` reset, writes a fresh `AlgoState`: the type set,
  everything else 0.
- **No message.** The row never travels on a channel, so `ReadExecution` and the clients gain no case.
- **Algo (only if C++ has a port of `Strategy/Algo.cs`).** `SetBehaviour(behaviour, reason, isActive)`:
  - returns at once when the bit already equals `isActive`;
  - otherwise sets or clears it, stamps `Timestamp` with `Clock::Now`, and writes the row (seqlock);
  - it returns `isActive`.
- **Lockstep.** See L19.
- **Verification (C#):** the offsets above were measured on the real type in a scratch harness, and a shared row driven
  through `SetBehaviour`'s body is written only on a change. Not yet run in a sim.

### P76. MUST PORT: corrections to the P71 trade rule: implied lots exclude own-side legs, one order queue per event, the wait decided (superseded by P78) (Spec.md "Implied trades"; 2026-12-09)

- **Step 4.** Implied = the aggressor entry's quantity less its outright lots **and its own-side leg lots**. The entry's
  quantity counts everyone on the aggressor's side at the price, so own-side orders filled through the spreads are inside it;
  the old step printed them twice. Example, ZL 2026-11-24 (security 42013109, TransactTime 1795502927717015287): a `Buy`
  entry of 5 lists three resting 1-lot bids and no seller traded in that book: `ImpliedBuy` 2 + `LegSell` 3 = 5 (the old
  step: 5 + 3 = 8). Every entry now prints exactly its quantity; the lots listed after the aggressor's own order (outright
  plus own-side legs, never the aggressor's own, whose LastQty is q less own-side lots) above it count as a bug. Confirmed on the wire by the ILink3 session:
  19 such entries in 40 hours of channel 340, outright 0 in each and the aggressor's LastQty exactly the remainder; none in
  5,806,331 aggressor entries on 318 over the same hours.
- **The order list is one queue per event.** `NoOrderIDEntries` is message-level, after all the entries. Per TransactTime,
  each template-48 message's entries join the end of one queue and its orders are dealt from the front, each entry taking
  the orders it is owed. A continuation can arrive in a message that carries new entries of its own (in 40 hours: 7 times on
  340 against 291 continuations with no entries, once on 318 against 504), so every channel needs the queue. Example:
  TransactTime 1796653830140115287 (ZSF7, 2026-12-07 08:30:30 CT): message 1 has 43 entries and 0 orders; message 2 has 28
  entries and 29 orders, all owed to message 1; message 3 has 0 entries and 85 orders. An overflow order is no longer refused for being at another price than the last entry. Only the
  live parser needs the queue: Databento's rows already pair each entry with its own orders, and on this event its split
  matches the ILink3 session's offline read of the raw recording at the two levels Databento quoted (4@1253.5: 4 outright,
  0 implied; 87@1253.75: 33 outright, 54 implied). No live parser exists yet.
- **Publication.** Superseded on 2026-12-11 by P78: the wait decided on 2026-12-07 is gone.
- **Step 1 verified.** The MDP3 schema (`~/cpp/CME/Schema/templates_FixBinary.xml`) has no aggressor-order field in the
  entry, so the aggressor's order is known only by position: the first order dealt to its entry. On the ILink3 session's
  recordings (40 hours, 340 and 318, 6,150,966 aggressor entries) that order is never a resting order on the opposite side;
  6,088,546 were never seen resting in the recording (no snapshot read, so a few may have rested before it) and 62,420 had
  rested on the aggressor's own side; its LastQty is q less own-side lots in every one. A check at the first production
  restart can confirm nothing changed.
- **The bug counters read 0.** On the same recordings, read as a queue: no entry whose lots after the aggressor's own order
  exceed q, no aggressor order with LastQty above q, no order left over once every entry was dealt, no entry still owed
  orders when the next TransactTime began. Live, any non-zero count is a parser bug.
- **Acceptance.** ZL 2026-11-24 (Databento, per entry): implied 32,156 (was 32,174); outright, legs and auctions unchanged.
- **Nothing built is affected:** no C++ reads the trade message's order list yet.

### P77. MUST PORT: the order-built book's default width is 131,072 ticks (Spec.md "Market by price from orders", Width; 2026-12-10)

- **The change.** `PriceLevelsByTicks::s_defaultWidth` = `1 << 17` (was `1 << 16`); the occupancy bitmap is 2,048 words.
  Nothing else in the class changes: same offsets, outlier list of 64, same failure on a 65th far level.
- **One source of truth.** CME already passes its own width of `1 << 17`: drop that constant and use the library default,
  so live and backtest run on the same number. Keep re-centring each side on CME's best after a reset.
- **Why.** NQ keeps resting asks from about 140,000 ticks up. At 65,536 (±32,768) they all fall outside when NQ trades
  near 101,000 to 105,700: live on 2026-12-07 (more than 64 rungs, the book went invalid and reloaded), and in backtests on
  5 of 29 Databento NQ sessions (2026-11-22 to 11-27, 91 to 111 far asks, invalid from the opening snapshot). At 131,072:
  0 invalid, at most 5 far asks and 9 far bids (MNQ on the same days: 10). The 64-tick book published is the same at any
  width while it stays valid.
- **Cost.** About 1 MB per instrument instead of 0.5 MB. Live measured about +4 ns a packet against 65,536 (ILink3
  session); the C# class measured the same at both widths (NKD 18.1, EMD 18.2 ns an event).
- **Acceptance.** CME's 2026-12-07 17:00-19:00 CT and 2026-12-08 08:00 replays on 318: 0 disagreements, 0 invalid books,
  with the library default and no width passed.

### P78. DONE IN C++ (record): an overflowing trade entry is published at once, its unlisted lots outright (Spec.md "Implied trades", step 6; 2026-12-11)

- **The decision** (the user's, made in the ILink3 session, replacing P76's wait). Every trade entry goes out at the end of
  the packet it is read in. Lots whose orders are not listed yet are `Buy`/`Sell` and come off the book. No relabel or
  correction follows: the continuation's orders are dealt from the event's queue (so later entries still get their own)
  and dropped. A side-N entry's unlisted lots stay `None` (`UnlistedTradeLots`).
- **Why.** On a sweep CME's book messages follow the trade by a median 0.42 to 0.58 ms (310, 318, 326; 0.9 ms on 340, 1.2 ms
  on 314); the continuation comes about 10 µs after the first packet, and waiting spent those 10 µs on the biggest sweeps.
- **Effect.** A wrong early label only removes lots: the book can be thinner for that half millisecond, never crossed. The
  event's close restates every traded price (the order-built book from its orders, the 10-level book by its message).
  Wrong early labels: 310 0 of 776 late entries, 318 3 of 6,095 (15 lots), 326 0 of 39 in 52 hours; 314 28 of 51 in 12 hours;
  340 258 of 271 in 40 hours.
- **Backtests (C#'s answer, the user's decision 2026-12-11).** They keep the full list's label: the Databento converter
  needs no packet boundaries and does not change. The simulator fills queues on outright and leg lots only, so copying
  live would fill simulated orders with implied lots that never rested in the book. Live and backtest labels differ only
  on late entries; this is recorded as a known difference.

### P79. MUST PORT: the full trading status, its per-venue rules, and the short-sale status enum (C# `Data/GenericTick.cs`, `Data/Instrument.cs`, `Provider/RiskLayer.cs`, `Provider/Server.cs`; Spec.md "Trading status"; 2026-12-12)

- **`TradingStatus`** (uint8, file and wire value) is every state the exchanges send: `Unknown` 0, `Open` 1, `Closed` 2,
  `PreOpen` 3 (was `Auction`), `Halted` 4, `AuctionNoCancel` 5, `Quoting` 6, `Paused` 7, `Suspended` 8, `PreCross` 9,
  `Cross` 10, `Rotation` 11, `NewPriceIndication` 12, `PreClose` 13, `PostClose` 14, `NotAvailableForTrading` 15. 0–5 keep
  their numbers.
- **CME mapping** (MDP3 `SecurityTradingStatus`, tag 326), which changes for five values:

| CME | was | now |
|---|---|---|
| 2 TradingHalt | Halted 4 | Halted 4 |
| 4 Close | Closed 2 | Closed 2 |
| 15 NewPriceIndication | Auction 3 | **NewPriceIndication 12** |
| 17 ReadyToTrade | Open 1 | Open 1 |
| 18 NotAvailableForTrading | Closed 2 | **NotAvailableForTrading 15** |
| 20 UnknownorInvalid, 255 | Unknown 0 | Unknown 0 |
| 21 PreOpen | Auction 3 | PreOpen 3 |
| 24 PreCross | Auction 3 | **PreCross 9** |
| 25 Cross | Auction 3 | **Cross 10** |
| 26 PostClose | Closed 2 | **PostClose 14** |
| event 1174 = 1 NoCancel | AuctionNoCancel 5 | AuctionNoCancel 5 |

  103 NoChange keeps the state. C# has no state for 201/202 (workup): report what the C++ sends for them today.
- **The gate** (C# `RiskLayer.MaySend(tradingStatus, venue, orderTargetAction)`) reads the order's venue's row of a rules
  table: per venue, a uint64 mask per question (send, modify = Replace or Reduce, cancel), bit n = state n. CME's row
  (`Venue.Own` = 0) is the old rule exactly: send and modify in Open, PreOpen, PreCross, Cross and NewPriceIndication;
  send only in AuctionNoCancel; cancel in those five and in Halted; nothing in any other state. Every stock venue's row is
  empty. Mirror it wherever the C++ gates on status; for CME only the Own row matters.
- **The session's end** runs on any closed state: Closed, PostClose or NotAvailableForTrading (C# `IsClosed`), where it ran
  on the one `Closed` before. CME's PostClose after a Close therefore runs it again, as two Closed records did before.
- **`TradingStatusUpdate`**: state @32, @33–@37 reserved zeros, reason uint16 @38. Never send the 2026-12-09 version's
  `IsTrading`, `IsQuoting` or action.
- **`ShortSaleStatus`** (uint8): `Unknown` 0, `Allowed` 1, `AboveBestBidOnly` 2, on `ShortSaleStatusUpdate` @32 and
  `StockHeader` @168, replacing the bool `IsShortSaleAllowed`. Stocks only, so nothing from CME.
- **Lockstep.** A C# client that reads 9–15 from an old C++ server never sees them (the old server sends only 0–5), and an
  old C# client reading a new server's 9–15 gates them as "nothing allowed" in its old switch, refusing CME orders in PreCross,
  Cross and NewPriceIndication. Deploy the C# and the C++ together.
- **Verification (C#):** Data, Provider, Simulator, Strategy, Testing, Widget, Mirror, Workspace, Calendar and Logging build.
  Not run in a sim.

### P80. RESERVE: generic tick type 103 `TickSize` (C# `Data/GenericTick.cs`, `Provider/Server.cs`; Spec.md "No schedule"; 2026-12-13)

- **`GenericTickType.TickSize` = 103** (was 203 until later on 2026-12-13), record `TickSizeUpdate` (64 bytes): `TickHeader` @0, `TickSize` double @32, the rest
  zero. It is the instrument's grid from now on. A file and wire value: never reuse 103.
- **Live sends none.** The C++ server reads definitions once at start and CME never changes a grid intraday (STIR halvings
  land in the Sunday gap). Nothing to write unless that changes. If the C++ ever does send one, the C# server's rule is:
  move `TickSize` and `InverseTickSize` together only when the value differs, publish the tick either way, and treat a
  change on an instrument with tick bands as a fault (its bands are counted in the old grid).
- **Catalog-only, nothing to port:** the catalog record's `Schedule` is deleted; `MatchRule` is a packed catalog field and
  `TickBands` a catalog array copied into the header at build. Neither reaches C++.
- **Front month:** unchanged live (CME's lead-month list, P47). A backtest now derives it from last-trade dates in
  `ServerSimulator.SetFrontMonths`; it can differ from CME's list in a contract's last days (accepted).
- Must deploy after P73 (generic ticks), like P79.

### P81. MUST PORT: a position order hands back to the strategy once reached (C# `Strategy/Algo.cs`, `Provider/Context.cs`; Spec.md "Position orders"; 2026-12-14)

- Changes P72's algo rule. Before: at the target the algo sent an empty ladder (cancelling every order) and held there until
  the target was cancelled. Now: the position order ends the first time the position equals the target, and from that same
  pass the strategy's own targets run, as after a cancel. No wire or layout change.
- `Algo.Target`, step 2: the position order is ended when any of these holds, and then the state is written `Done` and the
  strategy's targets go to the zipper; otherwise the ladder runs and the state is written `Active`:
  - the target row is not `Active` (none, or cancelled);
  - the algo's own state row has confirmed this revision (`state.Seq >= target.Seq`) and says `Done`;
  - the position now equals `TargetPositionQuantity`.
- So a later fill that moves the position away does not restart it; only a new revision (a new or edited target) does. A
  target the position already stands at ends at once. With no target the hot-path cost is unchanged (the first test).
- The target is clipped to the strategy's own position limit on every pass: `GetTargetPositionQuantity(max)` =
  `clamp(TargetPositionQuantity, -max, max)`, `max` = `MaxPositionQuantity` of the strategy's risk limit row; `IsReached` and
  `NewTargets` take it. A target of 10 against a limit of 3 trades to 3 and ends there.
- The GUI status text for a `Done` state on an `Active` target reads "#N: done at T, the strategy trades" (was "at T, holding
  until cancelled"); C# only.
- Deploy: with the strategies that run on the C++ library; no lockstep with the server.


### P82. MUST PORT: an algo's new order carries its real ids before the risk clip (C# `Strategy/Algo.cs` `NewOrder`; Spec.md "Algo stop"; 2026-12-14)

- The algo's Create template sets `ClientId` and `StrategyId` (the strategy's client id, both) beside `InstrumentId`; the
  client's Create stamps the same values again, unchanged.
- Why: `TryClipToRiskLimit` finds the reduce-only switch from the order's ids. With 0/0 it read strategy 0's switch, skipped
  the reduce room, and the client then refused the full-size order `PositionNotReduced` (discarded), on every pass: under a
  reduce-only switch an algo sent no new order at all. If the C++ algo builds its Create template with the instrument only,
  it has the same bug.
- No wire or layout change. Deploy: with the strategies that run on the C++ library.


### P83. MUST PORT: the instrument row in two halves, tick bands once per rule, 8-character product groups (C# `Data/Instrument.cs`, `Provider/Context.cs`, `Execution/RateLimit.cs`, `Calendar/Holiday.cs`; Spec.md "Instrument rows", "Tick bands"; 2026-12-14)

- **Why (the user's layout):** the row's first half is what the catalog fixes, its second what the server or the feed
  writes, and a rule's tick bands are the same for every instrument on it (115,000 ES options on rule 17), so they are kept
  once instead of in every row.
- **`InstrumentHeaders` row, 256 bytes** (supersedes the offsets in P54, P73 and P74; the meaning of every field is
  unchanged):

  | Offset | Field | Bytes |
  |---|---|---|
  | @0 | `Header<InstrumentType>` (the row's real type: Future 51 etc.; was `Instrument` 50 on every row) | 4 |
  | @4 | `Currency` | 1 |
  | @5 | `TickRuleType` | 1 |
  | @6-@7 | reserved | 2 |
  | @8 | `Exchange` (String8) | 8 |
  | @16 | `Root` (String8) | 8 |
  | @24 | `ProductGroupRoot` (**String8**, was String4) | 8 |
  | @32 | `ExchangeInstrumentId` (int) | 4 |
  | @36-@39 | reserved | 4 |
  | @40 / @48 / @56 | `PointValue` / `Multiplier` / `DisplayFactor` (double) | 24 |
  | @64-@127 | the type's definition: future (`LastTrade` @64, `FirstPosition` @72, `Contract` @80, `SettlementType` @88, `AssetClass` @89); option (`Strike` @64, `LastTrade` @72, `Contract` @80, option, exercise, settlement type @88-@90, `AssetClass` @91); stock; perpetual; spread (`LegCount` @64, reserved @68-@71, six 8-byte legs @72-@119) | 64 |
  | @128 | `InstrumentHeaderId` / @132 `InstrumentId` (int) | 8 |
  | @136 / @137 / @138 / @139 | `CoreGroupId` / `TradingStatus` / `ProductGroupId` / `IsImpliedMatching` | 4 |
  | @140 / @144 | `UpperTicksBound` / `LowerTicksBound` (int; `INT32_MAX` / `INT32_MIN` none) | 8 |
  | @148 | `TradingStatusTimestamp` | 8 |
  | @156 / @164 | `TickSize` / `InverseTickSize` (double) | 16 |
  | @172 / @181 / @190 | `ExchangeMakerFee` / `ExchangeTakerFee` / `ClearingFee` (9-byte `Fee`); @199 reserved | 28 |
  | @200 | the type's state: future `IsFrontMonth`; option `UnderlyingInstrumentHeaderId` (int); stock `ShortSaleStatus`; perpetual funding rate @200, next funding @208, mark @216, index @224 | to @255 |

  A pair and an index have nothing @64-@127 or @200. The C++ server builds each row this way from the CME definition:
  bytes @0-@63 once, the future's or option's definition @64, then the state @128 with both bounds unbounded.
- **Tick bands:** no longer in the row (they were its last 64 bytes, @192). A new shared array `<server>/TickBands`, created
  **last** (after `ExchangeRates`; creation order is the Mirror's array id): 256 rows of 64 bytes, indexed by `TickRuleType`,
  each up to eight `{ int FromTicks; int StepTicks }` as before. The C# server fills it at startup from
  `<server>/TickRules/<rule>.tickrule`, one static JSON `{ "TickRuleType": "Rule1", "TickBands": [ { "FromTicks": ..., "StepTicks":
  ... } ] }` per rule; a rule with no file is a fixed grid. The C++ server creates the array and writes each rule CME
  defines (tag 6350's tables) into row `TickRuleType`; until it does, every row reads as a fixed grid, which is what every
  future and spread is.
- **`MessageEfficiency` row:** `ProductGroupRoot` is a String8 @52 (after the 4-byte `Header`, the timestamps and the four
  tiers); `ProductGroupId` @60, `RawMessages` @64, `WeightedMessages` @68, `InverseQuantityTraded` @76, `QuantityTraded` @84,
  `EMTWeightedMessages` @88; 96 bytes (was 92). The `.messageefficiency` files are JSON and load unchanged.
- **`HolidayEvent` (calendar ring):** `ProductGroupRoot` is a String8 @88, in its former reserved bytes; `EndTimestamp` stays
  @96, 104 bytes. Only Calendar.exe writes it. Superseded 2026-12-15: the type and its ring were removed (C42).
- **Lockstep:** see L20.

### P84. PORT: the rest of the G20's currencies (C# `Data/Currency.cs`; Spec.md "Template server"; 2026-12-15)

- **Was:** `Currency` ended at `CNY` = 18 (then `All` = 255).
- **Now:** appended `INR` 19, `BRL` 20, `KRW` 21, `IDR` 22, `ARS` 23, `RUB` 24, `SAR` 25, `TRY` 26. Nothing moved; the
  `ExchangeRates` array is already 32 rows, so no layout changes. No instrument pays in them yet. They exist so that every
  G20 rate can have a `.exchangerate` file (the backtest template server holds one for each).
- **Port:** append the same values to the C++ `Currency` enum and its name table. Until then a C++ server that finds
  `INR.exchangerate` (or another new name) in its `ExchangeRates` folder refuses it. The production server's folder holds
  none, so nothing breaks before the port.
- **Lockstep:** none.

### P85. MUST PORT: a live server refuses to start unless its Calendar is running (C# `Provider/Allocate.cs`, `Provider/Context.cs`, `Calendar/Program.cs`; Spec.md "Calendar"; 2026-12-15)

- **Was:** Calendar.exe started after the server, attaching to its posted header, and refused to start without one.
  Nothing made the server wait for it.
- **Now (the user's):** Calendar.exe starts first. It posts its process id in a new letterbox, `<server>/CalendarHeader`.
  The region name is path-joined like `ServerHeader`'s, so it ends in `CalendarHeaderLetterBox`.
  - The record is `CalendarHeader { int32 CalendarProcessId @0 }`, 4 bytes, packed. It sits behind the usual letterbox
    header.
  - Calendar then waits for the server's header, attaches, and still exits with the server.
- **Port:** in the C++ server's start, in realtime only, before posting the server header (C# does it at the top of
  `ServerContext.Connect`):
  1. Open `<server>/CalendarHeader` read-only.
  2. Peek it: an empty box reads 0.
  3. Close it at once. The region must disappear with its last user, so that a Calendar started after a crash finds it
     empty.
  4. Refuse to start, with a message telling the operator to start `Calendar <ServerName>` first, unless the process is
     alive (`kill(pid, 0)`; 0 and below are not alive).
  - Calendar's own side is C#, nothing to port.
  - Check one thing on your side: Calendar now opens `<server>/ServerHeader` before the server exists and waits on it.
    That is already true of any client started early, but confirm the C++ server's create-or-open keeps an existing
    region instead of replacing it.
- **Deploy:** once the C++ server has the check, the box's start order is Calendar.exe, then CmeServer, on every
  restart. The deployed C# must include this Calendar.exe, or no CmeServer can start.
- **Lockstep:** deploy with a Calendar.exe from C# 94a8148 or later plus this commit, in the L20 window (P73/P79/P75/P83).



### P86. MUST PORT: the server decides whether it needs a calendar; the check leaves ServerContext.Connect (C# `Provider/Context.cs`, `Provider/Server.cs`, `Calendar/Program.cs`; Spec.md "Production calendar processes"; 2026-12-16; C# built 2026-12-16)

- **Was (P85):** every realtime server checked `<server>/CalendarHeader` inside the shared `ServerContext.Connect`.
- **Now (the user's):** the check belongs to the server, not the context. `ServerContext.Connect` checks nothing about the
  calendar.
  - A server that wants a calendar checks before posting its header, exactly as P85's steps 1 to 4: open
    `<server>/CalendarHeader` read-only, peek (empty reads 0), close it at once, refuse to start unless `kill(pid, 0)` says
    the process is alive. The message tells the operator to start `CalendarPublisher <ServerName>` first.
  - A server that does not want one skips it. C#: `Server.IsCalendarRequired`, default true, realtime only.
- **Port:** keep P85's helper (`ThrowIfCalendarNotRunning`, `Provider/Context.hpp`) as a public library function and
  drop only its call from `ServerContext::Connect` (C# does the same). CmeServer calls it at its start, before it posts the
  server header, behind its own setting: ILink3 plans `CmeServer.json` `IsCalendarRequired`, true for Production. One copy
  of the check, as ILink3 asked (2026-12-16).
- **C#-only side, nothing to port:**
  - Calendar.exe is renamed `CalendarPublisher` (`CalendarPublisher <ServerName>`) and still posts `CalendarHeader`.
  - It no longer needs the server to exist. Every second it peeks `<server>/ServerHeader`:
    - empty, or naming a dead process: it keeps waiting;
    - naming a live process: it attaches, publishes, and exits when that process exits.
- **Unchanged:** the `CalendarHeader` layout (`int32 CalendarProcessId @0`), the region name, and the start order for a
  server that requires a calendar: publisher first, then the server.
- **Deploy:** the C++ change and the C# rename go together. A box launcher must start `CalendarPublisher`, not `Calendar`.



### P87. MUST PORT: the server's cancel injection queue is `InProcessSocket<OrderTarget>`; a full queue makes the writer wait (C# `Socket/InProcessSocket.cs`, `Provider/Server.cs`; Spec.md "The injection queue is the sockets' ring"; 2026-12-16, first pushed 980b609, amended to wait the same day; replaces C50)

- **Was:** each side had its own queue for the cancels the listen thread hands to a CoreGroup thread when a client
  closes. C#'s was a single-threaded `ByteQueue` that could hand over a half-written cancel (HFT_cpp's B20). C++'s spins
  when full. C50 wrongly listed the C# fix as C# only. 980b609 overwrote the oldest value when full; the user then chose
  waiting (2026-12-16), which is what C++ did before.
- **Now:** one class in the Socket library, `InProcessSocket<T>` (`T` trivially copyable), and the server uses it.
  - **Constructor `(name, capacity)`:**
    - The ring is `Protocol::GetAlignedEntryLength(sizeof(T)) * (capacity + 2)` bytes, 64-byte aligned and zeroed (the
      ring reads sequence 0 as empty). **Why + 2:** the ring's last entry only ever holds the wrap marker, and each write
      also clears the next entry's header, so N entries hold N − 2 unread values safely. Sized at `capacity`, a full ring
      hung in C#'s test: the writer cleared the oldest unread value's header.
    - Over it sit one `WriteOnlySocket` and one `ReadOnlySocket`, through the sockets' view over a raw pointer, which frees
      nothing. The destructor frees the ring.
  - **Counts, one 192-byte block (unchanged):**
    - `bool WriteLock` @64: the writers' spinlock;
    - `int64 WrittenCount` @72: values written; writers only, under the lock;
    - `int64 ReadCount` @128: values read; written by the reader only, read by a writer waiting for room.
  - **`Write(const T&)`, any thread:**
    1. take `WriteLock`;
    2. while `WrittenCount - load_acquire(ReadCount) == capacity`: sleep 1 ms (C# `Thread.Sleep(1)`; C++
       `std::this_thread::sleep_for(1ms)`). Not a spin or a yield: the writer is the listen thread, normal priority on
       the housekeeping cores it shares with Logging and the Mirror, and a full ring means the reader has stopped, so
       speed gains nothing;
    3. write the value through the `WriteOnlySocket` (odd sequence, copy, even);
    4. store-release `WrittenCount + 1`, after the write;
    5. release the lock.
  - **`TryRead(T&)`, the one reader thread:**
    1. `readCount = ReadCount` (plain: only this thread writes it); if `load_acquire(WrittenCount) == readCount`, return
       false without touching the ring;
    2. read the next entry through the `ReadOnlySocket`. It must be `New`: the count moved only after the value was
       published, and no writer laps. If it is not, return false and leave `ReadCount` alone (no throw), so the next
       call tries again rather than reading a value that is not there;
    3. copy the value out, store-release `ReadCount = readCount + 1`, return true.
- **Server:**
  - One socket per execution CoreGroup (none for admin), with `OrdersCapacity` values, named
    `<ServerName>.OrderTargets<coreGroupId>`.
  - `EnqueueOrderTarget` writes to the socket of the instrument's CoreGroup. Its only caller is the listen thread
    (`OnClientClosed` and `IsClientReady`, through `TryCloseOutOrders`).
  - `ReadExecution` drains it first on every pass: `while (TryRead(orderTarget)) SendServerOrderTarget(orderTarget);`.
  - The sockets are destroyed after the server socket. Nothing waits on the listen thread, so a writer's wait cannot
    deadlock; the server's bounded join of the listen thread (C# `Join(500)`) bounds a shutdown while it waits.
- **Verify:** three unpaced writers and one reader that pauses 50 ms every 200,000 values, 6,000,000 values, every byte
  checked: 0 torn, 0 out of order, all read; then a 16-value ring with 60,000 values to hit the full boundary constantly.
  C#: empty `TryRead` 0.37 ns (old queue 0.18 ns, same run), one write and read 13.7 ns, 0 B allocated.
- **Not lockstep:** the memory is private to the server process, so nothing is shared with C#.



### P88. MUST PORT: `Quote::MicroPrice` in 64-bit; a `MarketByPrice` constructor that accepts a Delta (C# `Data/Tick.cs`, `Data/MarketByPrice.cs`; 2026-12-16)

- **`Quote::MicroPrice`:** C# now computes `((long)Bid.Ticks * Ask.Quantity + (long)Ask.Ticks * Bid.Quantity) * TickSize /
  ((long)Bid.Quantity + Ask.Quantity)`. The int32 products overflowed (24,000 ticks x 100,000 contracts; UB in C++). Do
  the same in int64.
- **`MarketByPrice` constructor:** C# accepted Snapshot, Update and PartialUpdate (PartialUpdate tested twice) and refused
  Delta; it now accepts Delta. C++ has no such constructor (audit DB-7): add `MarketByPrice(TickType, instrumentId,
  exchangeTimestamp, sendingTimestamp, nicTimestamp, bidsCount, asksCount)` throwing `"Invalid mbpType: <name>"` for any
  other type, and use it where C# does (OnTrade).
- **Aligned, nothing to port:** C# `MarketByPrice64.CopyToSnapshot` now takes `ref Span<byte> dst` and shortens it to the
  snapshot, as C++ `span&` already did (HFT_cpp batch 4, item 1).
- **Not lockstep.**

### P89. MUST PORT: a refused allocation replies with InstrumentId -1; the client throws (C# `Provider/Server.cs`, `Provider/Client.cs`, `Provider/Allocate.cs`; Spec.md "Refused allocation"; 2026-12-16)

- **Server `ReadAdmin`:** wrap `OnAllocateInstrument` and `OnAllocatePosition` each in try/catch. On failure, write the
  request as read from the admin channel, but with `InstrumentId = -1`, back to that client (`NewRefused()` on each
  struct), then rethrow so the caller's alert still fires.
- **Server `OnAllocateInstrument` (private, writeAdminReply):** the success reply moves to the LAST step, after the
  console line and the `AllocateInstrument` event, so a throw after it cannot add a second reply. `OnAllocatePosition`
  already replies last.
- **Client:** `GetInstrument` throws `InvalidOperationException("Client.GetInstrument: <symbol> refused by server
  <server>; see the server's log for why")` when the reply's `InstrumentId < 0`; `GetPosition` reads its reply (it
  ignored it before) and throws `"Client.GetPosition: ..."` likewise.
- **Layout:** unchanged. **Not lockstep** strictly, but a C# client against a C++ server that does not reply still hangs:
  port before the next CME deploy.

### P90. MUST PORT: names are ASCII; SIGTERM runs the exit chain (C# `Tools/Tools.cs`, `Tools/Application.cs`; Spec.md "Names are ASCII"; 2026-12-16)

- **`Tools::Sanitize`:** throw `std::invalid_argument("Tools.Sanitize: '<name>' holds non-ASCII '<char>', must be ASCII;
  rename the server, client or strategy")` on any byte above 127, before replacing. C# throws on any UTF-16 char above
  127. Before, C++ replaced per UTF-8 byte and C# per UTF-16 char, so a non-ASCII name keyed different regions (audit TLS-1).
- **SIGTERM:** C# now registers `PosixSignalRegistration(SIGTERM)` -> `OnExit`, Cancel = false (exit 143 after the chain),
  always on Linux; SIGHUP stays conditional on not being ignored. Measured on .NET 10.0.1: without it SIGTERM exits 143
  and ProcessExit never fires, so no exit action ran. C++ runs the chain on SIGTERM too (HFT_cpp finding 1). Register it
  unconditionally, even when SIGTERM was inherited ignored: .NET replaces that disposition before Main, so C# cannot see it.
- **Exit codes, measured:** Ctrl+C with Cancel = false exits 130 after the chain; SIGTERM 143. Nothing in C# sets 1.
- **Not lockstep.**

### P91. MUST PORT: `PinCurrentThreadToCore` and `SetThreadPriorityCritical` return bool (C# `Tools/LowLatency.cs`, `Strategy/Scenario.cs`; Spec.md "The strategy loop's thread"; 2026-12-16)

- **LowLatency:** `ApplyAffinityMask`, `SetThreadPriorityCritical`, `PinCurrentThreadToCore` and
  `PinCurrentThreadToCoreRange` return false when the OS refused, after printing `"LowLatency.ApplyAffinityMask: the OS
  refused affinity mask <mask>, error <errno>"` or `"LowLatency.SetThreadPriorityCritical: the OS refused real-time
  priority, error <errno>; on Linux run as root or with CAP_SYS_NICE"`. Nothing throws on a refusal (C# never did: it
  printed and ran on, audit LL-1); the thread runs on either way. `PinCurrentThreadToCore` returns affinity AND priority.
  CME alerts on false.
- **C#-only, recorded for CME:** the C# strategy's socket loop now runs on its own thread pinned to the strategy core,
  and the main thread pins to the housekeeping cores, because .NET gives each new thread the MAIN thread's affinity.
  C++ `std::thread` inherits its creator's affinity instead, so a C++ process that pins worker threads (not main) is not
  affected; one that pins and spins on main would strand every later thread the same way.
- **Not lockstep.**

---

### P92. MUST PORT: `ThrowIfCalendarNotRunning` tells the operator to start the environment's publisher (C# `Provider/Context.cs`, `Calendar/Program.cs`; Spec.md "Production calendar processes", "Session events"; 2026-12-16)

- **The message** (P86's check, text only): `"ServerContext.ThrowIfCalendarNotRunning: <server> has no running
  CalendarPublisher (posted process <id>), must have one; start its environment's CalendarPublisher first
  (CalendarPublisher Production for CME_Production, NewRelease for CME_NewRelease), then the server."`
- **Why:** the publisher now takes the CME environment, not the server's name: `CalendarPublisher Production|NewRelease`
  attaches to `CME_<environment>` and publishes that environment's sessions (C53). The old text told the operator to pass
  the server's name, which it now refuses.
- **Not lockstep:** text only; deploy with C53's C# publisher.

### P93. SHOULD MIRROR: `PositionOrderTarget` gains `TryGetReferenceTicks` and `GetRemainingQuantity` (C# `Execution/Order.cs`; Spec.md "Position orders"; 2026-12-17)

- **Structure only, no behaviour change.** The pegged ladder's reference step moved out of `NewPeggedTargets` unchanged into
  `public readonly bool TryGetReferenceTicks(int sign, in MarketByPrice64, out int referenceTicks)` (AggressiveInlining):
  our side's best price, or for `Mid` `(bestBid + bestAsk + (sign > 0 ? 0 : 1)) >> 1`; false while that side (both, for
  `Mid`) is empty. `GetRemainingQuantity(position, maxPosition)` is the clipped target less the position; `IsReached` is now
  `GetRemainingQuantity(...) == 0` and `NewPeggedTargets` Step 1 calls it.
- **Why:** the C# Send Order widget marks the reference and the ladder's order prices on its ladder from the same two
  methods the algo calls, so the marks cannot drift from what the algo does.
- **Measured (C#):** no change: Best 42.14 -> 41.78 ns, Mid 52.16 -> 52.95 ns, 0 B, within run-to-run noise.
- **Same commit (4d6733a), also a shared struct:** `ControlRiskLimit.FromRiskLimit(in RiskLimit)` (C# `Provider/Allocate.cs`),
  the control that sets a position's limits to a `RiskLimit`'s: `InstrumentId`, `MaxOrderQuantity`, `MaxPositionQuantity`,
  `MaxFillsPerSession`. The Risk Limits widget's edit and Import Requests build their controls with it. Missed in the first
  message; HFT_cpp ported it with P93 (ec514d7).
- **Not lockstep:** nothing on a wire or in shared memory.

### P94. SHOULD MIRROR: `Bitset<T>` is generic; `Bitset64`, `Bitset32`, `Bitset16`, `Bitset8` are its four widths (C# `Tools/Bitset.cs`, `HFT.targets`; Spec.md "Bitset"; 2026-12-21)

- **Structure only, no behaviour or layout change.** C# `Bitset64` is now `Bitset<ulong>`, one generic struct over an
  unsigned integer, with every member it had; `Bitset32`/`16`/`8` are `Bitset<uint>`/`<ushort>`/`<byte>`. `Bitset64` is
  still one `ulong`, 8 bytes, so no row moves. A C++ equivalent is a `template <typename T> struct Bitset` with
  `using Bitset64 = Bitset<uint64_t>` and so on; the 16- and 8-bit atomics are a compare-exchange loop.
- **Why:** the next step of the instrument-scaling design shrinks `AlgoState.ReasonsByBehaviour` to 16 × `Bitset32`; that
  is a layout change and will come as its own P item when approved. Nothing uses a narrow width yet.
- **Not lockstep:** nothing on a wire or in shared memory.

### P95. MUST PORT, LOCKSTEP: `AlgoState` is 128 bytes: the position's order slots in the first line, the behaviours and their timestamp in the second (C# `Execution/Order.cs`, `Provider/Position.cs`, `Strategy/Algo.cs`, `Tools/Array.cs`, `Tools/Bitset.cs`; Spec.md "Algo behaviours"; 2026-12-21)

- **New layout** (`OrderType` 21, `Pack = 1`, `Size = 128`):

  | Offset | Field | Bytes |
  |---|---|---|
  | 0 | `Header<OrderType>` | 4 |
  | 4 | reserved | 4 |
  | 8 | `IsOrderActive`: `Bitset64`, the client's order slots working for this position | 8 |
  | 16 | reserved | 48 |
  | 64 | `Timestamp` (when a reason last changed) | 8 |
  | 72 | `ReasonsByBehaviour`: 14 × `Bitset32`, indexed by `AlgoBehaviour`, the `AlgoBehaviourReason`s holding it on | 56 |

  Was 192 bytes: `Timestamp` @8, `ReasonsByBehaviour` @16 as 16 × `Bitset64`. Same meaning per set (bit r of behaviour b's
  set = reason r holds b on), narrower. The shared-memory entry of `<server>/AlgoStates` goes from 256 to 192 bytes
  (64-byte frame header + row).
- **`AlgoBehaviour`** at most 14 (13 used, values unchanged); **`AlgoBehaviourReason`** at most 32 (18 used, values unchanged).
- **Who writes it (C# client side):** the client's `Position` owns the row. `SetBehaviour` writes the whole row on a change,
  as before. `IsOrderActive` is set at Create and cleared at Done and stored in place into the row (one aligned 8-byte store
  in the first line, no seqlock write); it replaces the client's private `Position._isOrderActive`. A C++ `Client` that owns
  positions mirrors this; the C++ server only maps the region and resets a row at `AllocatePosition` (a fresh `AlgoState`
  with the header set, everything else zero).
- **`Bitset<T>` indexer read** for narrow widths tests the bit through `uint` with the index masked to the width: same
  behaviour as before, cheaper code. The 64-bit path is unchanged.
- **New `Array14<T>`** inline array (JSON: an array of 14 numbers).
- **Why:** 192 bytes for 13 behaviours × 18 reasons; the order slots in the row so the widget sees orders the server never
  answered; the timestamp beside the behaviours because they are written and read together.
- **Lockstep (L21):** the C++ server maps `<server>/AlgoStates` and resets its rows; it deploys with this C# commit. JSON
  changes: `IsOrderActive` is new, `ReasonsByBehaviour` has 14 entries.

### P96. MUST PORT, LOCKSTEP: positions have ids of their own, order ids carry a position, order rows belong to positions (C# `Execution/OrderIdAllocator.cs`, `Execution/Order.cs`, `Provider/*`)

The model and its reasons: Spec.md "Positions, orders and their ids". What must match, byte for byte:

- **`OrderId`** (8 bytes, low to high): `localArrayIndex 6 | positionId 18 | clientId 6 | isManual 1 | isServerPosition 1 |
  generation 32`. `StrategyId`, `InstrumentId`, `GlobalIndex`, `IsAllocated` and `NoInstrumentId` are gone.
  - `IsAlgoOrder()` = `!IsManual`. `IsSamePosition` compares positionId and isServerPosition. `IsSameOrder` compares everything
    but positionId. `NewLegOrderId(legPositionId)` replaces positionId only.
  - First generation of a process: `(milliseconds since Sunday 00:00 UTC) * 4 + 1`, truncated; then +1 per create.
    `TryAllocate(isOrderActive, orderRowCount, orderId)` takes the lowest free of the first `orderRowCount` slots.
  - JSON members, in order: `LocalArrayIndex, PositionId, ClientId, IsManual, IsServerPosition, Generation, ClientOrderId`.
- **`PositionHeader`** (128 bytes, `OrderType` 14):

  | Offset | Field | | Offset | Field |
  |---|---|---|---|---|
  | 0 | `Header<OrderType>` | | 64 | `OrderId` (the last fill's) |
  | 4 | `int StrategyPositionId` (−1 on a server position) | | 72 | `Timestamp ExchangeTimestamp` |
  | 8 | `int ServerPositionId` | | 80 | `Timestamp NicTimestamp` |
  | 12 | `int InstrumentId` | | 88 | `int Quantity` |
  | 16 | `byte StrategyId` | | 92 | `int QuantityTraded` |
  | 17 | `AlgoStatus` (byte), 18-19 reserved | | 96 | `double AvgPrice` |
  | 20 | `int OrderRowStart` | | 104 | `double RealizedProfit` |
  | 24 | `byte OrderRowCount`, 25-27 reserved | | 112 | `double ExchangeFees` |
  | 28 | `int LegPositionIds[6]`, 52-63 reserved | | 120 | `double ClearingFees` |

  `OrderHeader` left it (`Seq` had no reader). A row is allocated when byte 0 is 14 (`IsAllocated`); test that, not the row's
  sequence. After allocation the first 64 bytes change only for `AlgoStatus` (written in place, under the row's lock) and, once,
  `OrderRowStart` then `OrderRowCount`.
- **`ServerHeader`** (321 bytes): `ServerName` @0, `InstrumentsCapacity` @256, `InstrumentsCount` @260, `InstrumentIdsCapacity` @264,
  `InstrumentIdsCount` @268, `StrategyPositionsCapacity` @272, `StrategyPositionsCount` @276, `ServerPositionsCapacity` @280,
  `ServerPositionsCount` @284, `AlgoOrderRowsCapacity` @288, `AlgoOrderRowsCount` @292, `ProductGroupsCapacity` @296, `ClientIds` @300,
  `CoreGroupIds` @308, `Persistance` @316 (1 byte), `ServerProcessId` @317. Defaults 16,384 / 16,384 / 8,192 / 8,192 / 65,536 /
  1,024. `Timestamp`, `InstrumentIds` and `OrdersPerClient` are gone. The CME server's `InstrumentsCapacity` comes from its config,
  262,144, and no longer from the secdef's count, so the Mirror's layout hash stops changing.
- **Shared tables, in creation order** (the Mirror's array ids): `ClientHeaders`, `InstrumentHeaders`,
  `InstrumentHeaderIdByInstrumentId`, `ServerPositionIdByInstrumentId` (int, −1 = none; new), `ClientIdsByInstrumentId`,
  `MarketsByPrice`, `ServerPositionHeaders`, `StrategyPositionHeaders`, `ServerRiskLimits`, `StrategyRiskLimits`,
  `ServerRiskLimitRequests`, `ServerWorkingRisks`, `StrategyWorkingRisks`, `ManualOrderStates`, `ManualOrderTargets`,
  `AlgoOrderStates`, `AlgoOrderTargets`, `PositionOrderTargets`, `PositionOrderStates`, `AlgoStates`, `MessageEfficiency`, `RateLimits`,
  `CoreGroups`, `Latency`, `ExchangeRates`, `TickBands`. Per instrument in use: the three id tables and `MarketsByPrice`. `Server…`
  by `ServerPositionId`; `Strategy…`, `PositionOrder…` and `AlgoStates` by `StrategyPositionId`. `Manual…`: 4,096 rows, `clientId * 64 +
  slot`. `Algo…`: `OrderRowStart + slot`. `InstrumentIdsByClientId` and `PositionIdsByClientId` are gone.
- **Messages.** `AllocatePosition` (360 bytes): `Header` @0, `ClientId` @4 (who asks), `StrategyId` @8 (whose; 0 the server's),
  `InstrumentHeaderId` @12, `InstrumentId` @16, `OrderRowCount` @20, `OrderRowStart` @24, `StrategyPositionId` @28, `ServerPositionId` @32,
  `ExchangeInstrumentId` @36, `Symbol` @40 (String64), `StrategyName` @104 (String256). `ControlAlgoStatus` (13): `OrderId` @4,
  `AlgoStatus` @12. `ControlRiskLimit` (24): `OrderId` @4, the three limits @12, @16, @20. `RiskLimitRequest` (41): `OrderId` @4, `State`
  @12, `RiskLimit` @13. `ControlTransferPosition` (32): `FromOrderId` @4, `ToOrderId` @12, `Quantity` @20, `Price` @24. Each `OrderId` there
  is a template (generation 0): the sending client and one position.
- **Allocation** (`Server.AllocatePositionRows`, `ServerContext.AllocateServerPosition`, `AllocateStrategyPosition`), admin thread:
  - a spread's legs first, each with the spread's `OrderRowCount`, then the server's position, then the strategy's; one there
    already is returned as it is;
  - only the strategy itself makes a strategy position (a GUI's ask is refused when there is none, and never sets order rows);
  - a position made with `OrderRowCount` 0 (`LoadPositions`) gets its block at the strategy's first ask, and that is posted and saved as a
    second line with the same ids;
  - each one made is written to the server's audit (admin channel) and raises `AllocatePosition`, from which the CME server
    appends to `<server>/Positions/<Sunday>.allocateposition` (`SavePosition`);
  - write the rows, then the count: a reader that sees the count reads the rows.
- **Startup order:** `LoadClients`, `LoadInstruments`, `LoadAllocatedPositions` (the week's file, ids and order rows as written), subscribe
  `AllocatePosition`, `LoadPositions`.
- **Admission** (`Server.IsClientReady`): once `TryCloseOutOrders` returns true, `ResetStrategyPositions`: `AlgoStatus` (Stopped in
  realtime) and `PositionOrderTarget` under their rows' locks; `PositionOrderState` and `AlgoState` by `RecoveryWrite`.
  `OnControlAlgoStatus` and `OnPositionOrderTarget` therefore write in place under the lock too.
- **`TryCloseOutOrders`:** the client's 64 manual rows, then the rows of each strategy position whose `StrategyId` it is.
- **`OnFill`:** each fill moves the server position's row and, unless `IsServerPosition`, the strategy position's. A leg fill is the order's id
  with the leg's position id from the spread row's `LegPositionIds`; it never indexes a leg's order rows, so a leg with a smaller block is
  fine. Check that a fill belongs to its order with `IsSameOrder`.
- **`RiskLayer`:** limits and exposure by position in its own pool: on the server `ServerPositionId` (through the strategy position's row for a
  strategy's order), on a client `StrategyPositionId`; a spread's legs through `LegPositionIds`. A create is refused `PositionNotAllocated` when
  the id names no position and `StrategyIdIsWrong` when an algo's client is not the position's strategy. A slot reused for another
  position is `InstrumentIdIsWrong` as before.
- **The ServerStrategy** has no position rows and no detached socket: its book is the server's position less every strategy's
  (`GetBookQuantity`); a transfer from or to it is one fill.
- **iLink:** `OrderRequestID` = the order id's low 32 bits | a 31-bit counter seeded at each logon; an all-ones identity cancels everything.
  Look an instrument up with `GetInstrumentId(orderId)`; −1 is another system's order.
- **Client library:** `GetPosition(instrumentId, orderRowCount = 8)`; `Position.PositionId`, `OrderRowCount`, `HasFreeOrderSlot`, `NewOrderId()`,
  `GetOrderId(slot)`; order slots and acked seqs live on the position, a manual client's on the client. `Algo.Target` throws past the
  position's rows.

- **Added 2026-12-25, after the first port (MUST PORT; behaviour only, no layout change):**
  - `Position::TryAllocateOrderId` first sets the order's id to the position's own template (position, sender, not manual), then
    takes the slot and generation. The caller's id is not used.
  - `RiskLayer::ValidatePosition`, for an algo order, after the `StrategyIdIsWrong` check: `localArrayIndex >= OrderRowCount` sets
    `ClientOrderIdIsWrong`. Client and server both.
  - `OrderRejected::OrderRowNotOwned` = `StrategyIdIsWrong | ClientOrderIdIsWrong` (bits 11 and 13).
  - `Server::OnOrderTarget`: `isCreate` = action is Create; `isRowFree` = the state row is not Active and the reasons do not overlap
    `OrderRowNotOwned`, both read after `ValidateOrder` and before any write. Write and publish InFlight only when `isCreate && isRowFree`. On
    a refusal, `isCreate && !isRowFree` calls `Reject` (the reject alone, and the algo's stop); everything else calls `OnOrderRejected`
    as before.
  - Skipping the write only when the row is Active is not enough: an out-of-block create into an idle row left it Active for good
    whenever the target row was not that order's, and the slot's owner could never use it.

### P97. MUST PORT, LOCKSTEP: one market-data ring per product group and channel (C# `Provider/Server.cs`, `Provider/InstrumentFeed.cs`, `Socket/Socket.cs`)

- Ring name `{serverName}_{ProductGroupRoot}_{MarketDataChannelId}_data`, 16 MB (`SocketChannel.MarketDataRingLength`). Every
  instrument of the group on that channel shares it; opened, and `Recover()`ed, by the group's first instrument only.
- `InstrumentDefinition.MarketDataChannelId`: `int16` @36, in reserved bytes. The CME server stamps the instrument's MDP3 channel (tag
  1180); 0 elsewhere. Not in the catalog's JSON.
- `InstrumentState.ProductGroupId`: `int16` @10 (was `int8`); `IsImpliedMatching` moves from @11 to @71. The row stays 72 bytes.
- `MessageEfficiency` has `ServerHeader.ProductGroupsCapacity` rows.
- Readers skip messages of instruments they did not subscribe, and subscribe on a ring already being read as Spec.md "One ring per
  product group" says: apply what is drained to its own books, copy, read on, and copy again if the new instrument was in it.
- Measured worst second, in ring bytes: NQ 2.6 MB (payrolls 2026-12-04), ES 1.8 MB (Fed day 2026-10-28).
- **Added 2026-12-25 (MUST PORT):** `InstrumentFeed::Subscribe` throws while `ReadInstrumentData` or `RaiseChanged` runs (`_isInPass`, set at the
  start of each and cleared at its end), before it changes anything: it would read the ring on, over the message the callback was
  called for. Message: `InstrumentFeed.Subscribe: {symbol} asked for inside a market-data callback, must be asked for at startup or
  from a timer; move the GetInstrument out of the callback`.

### P98. MUST PORT, LOCKSTEP: records begin with their symbol and strategy (C# `Logging/LoggingServer.cs`, readers in `Widget`)

- Logging is C#. What the C++ side must do: send `AllocatePosition` replies filled in (`Symbol`, `StrategyName`, the ids), and post each position
  made to the audit's admin channel. Without them every line reads `UnknownSymbol_…`.
- Each order, fill and position line begins `"Symbol":"…","Strategy":"…",`; a client's position file adds `"ServerName"`. `LoadPositions` reads
  `ServerName` there and no longer inside `OrderHeader`.
- **Cutover:** before the new server's first start, back up the open strategy positions' `.position` files and append each one's last
  line in the new form, or `LoadPositions` skips the position until its strategy starts.

### P99. MUST PORT, WITH THE CME SERVER: a spread's header carries its legs' fees; legs are published first (C# `Provider/Context.cs`; Spec.md "Fees"; 2026-12-28)

- **Why.** The spread's header took its root's fees file as if one spread were one contract. Its position row then showed half a
  calendar's fees, and none where the spread's root has no file (NOB). Its legs' rows were always right.
- **CME server, first: publish every leg before any spread that names it**, as the C# simulator does (the user's decision, 2026-12-28).
  Today `CmeServer.WriteInstrumentHeaders` publishes in `SecDefFile` order, a spread by its nearer leg's expiry, and 101,165 of Production's
  102,183 spreads (week of 2026-12-20) come before one of their legs. **The order (the user's): hold back the spreads of all products, publish
  every other instrument of all products, then the spreads**, each group in today's order. Not product by product: 4,112 Production spreads have a
  leg of another root. HFT_cpp tried it on the real files: 101,165 to 0, and 96,744 to 0 on NewRelease (week of 2026-12-13). Every
  `LegHeader.InstrumentHeaderId` must then name a lower id
  than the spread's own. Header ids change; nothing keeps them across runs: `LoadInstruments` and `LoadAllocatedPositions` look an instrument up by
  `ExchangeInstrumentId`, `LoadPositions` by symbol. Restart the clients with the server, as on every deploy.
- **`ServerContext::OnInstrumentHeader`:** for `InstrumentType` Spread, call `NewSpreadFees(legged header)` in place of
  `GetFees(exchange, root)`. Every other type is unchanged. The root's file is not read for a spread.
- **`NewSpreadFees`.** For each leg: `ExchangeMakerFee.Rate`, `ExchangeTakerFee.Rate` and `ClearingFee.Rate` each += |weight| × the
  same rate on the leg's published header. `FeeType` stays `PerContract`.
- **Throws**, before any row is written or `InstrumentsCount` moves:
  - a leg's `InstrumentHeaderId` is not below `InstrumentsCount` (one unsigned compare): `ServerContext.NewSpreadFees: a {exchange} {root}
    spread names leg header {id}, must be below {count}; publish a spread's legs before the spread.`
  - any of a leg's three fees is `BasisPoints`: `ServerContext.NewSpreadFees: a {exchange} {root} spread's leg {exchange} {root} is charged
    in basis points, must be PerContract; a basis-point fee depends on the leg's price, which a spread's header cannot hold.`
- **Deploy order.** The CME change goes in before this port or in the same build. This port on today's CME order throws at startup.
- **`PositionHeader::OnFill` is unchanged:** a spread's row banks its own profit and fees, now equal to its legs' rows together. It is a
  second view of the same money, so nothing may add it to them: the Positions widget's totals skip legged rows (C#, 2026-12-28), as
  `ProfitSeries` does.
- **No layout, wire or fill-path change.** Live spread rows stay at one contract's fees until this is deployed. Saved rows are not restated.
- **Check.** On Production's and NewRelease's real definition files: no spread is published before a leg, and the server starts. Fees: ZC
  maker 0.40, taker 1.38, clearing 0.15; ZQ 0.16, 0.17, 0.10. ZC calendar: 0.80, 2.76, 0.30. ZC minus ZQ: 0.56, 1.55, 0.25. ZC 1 by 2:
  1.20, 4.14, 0.45. Buy 2 ZC calendars (maker) and sell them a point higher (taker): the spread's row and its two legs together both read
  91.68 realized, 7.12 exchange, 1.20 clearing.

### P100. MUST PORT, WITH THE CME SERVER: a fill the last server missed is booked when CME sends it again (C# `Provider/Server.cs`, `Provider/Client.cs`, `Execution/OrderIdAllocator.cs`; Spec.md "A fill the last server missed"; 2026-12-28)

- **`Server::OnFill`:** where the order's row does not hold the id it threw; it now calls `OnMissedFill(fills)` and returns. The rest is unchanged.
- **`OnMissedFill`,** CoreGroup thread, may allocate. First, for every fill: same order as `fills[0]`, `Generation < _firstGeneration`, `IsPositionAllocated(id)`; else throw
  `Server.OnFill: unknown order {id}, fill {fillId} of {quantity} at {price}, must be an order this server holds, or one made before it started
  on a position it restored; the fill is not booked, correct the position by hand`. Then, fill by fill:
  - strategy position, and its key not in `_bookedStrategyFills`: add it; lock, `PositionHeader::OnFill`, unlock; send the fill and the row on the strategy's channel;
  - key not in `_bookedServerFills`: add it; the server's row the same way; `RiskLayer::OnFill(fill, isReserved = false)`; audit the fill and the row; the `Fill` event;
  - print the fill, the order and which books took it. No order state is written or sent.
- **Key:** the fill's own `ClientOrderId` (a leg's holds the leg's position) and `FillId`. One lock around each add: several CoreGroup threads can book missed fills at once.
- **`_firstGeneration`:** `(uint32) OrderIdAllocator::GetFirstGeneration(utcNow)` when the server is constructed.
- **`LoadAllocatedPositions`, step 4,** after each line's rows are made: `LoadBookedFills(server directory, symbol, _bookedServerFills)`, and for a strategy position
  `LoadBookedFills(strategy directory, symbol, _bookedStrategyFills)`: every line of `Fills/<symbol>.fill` whose `NicTimestamp` is at or before the last position
  line's `NicTimestamp`; a later one is left out and printed. No position line: nothing is loaded.
- **`OrderIdAllocator::RaiseGeneration()`:** `s_generation = max(s_generation, GetFirstGeneration(utcNow))`, returns it. A C++ `Client` calls it right after its socket
  connects, keeps the result as `_firstGeneration`, and passes `isReserved = ClientId == own && Generation >= _firstGeneration` to `RiskLayer::OnFill`.
- **CME server:** keep the sequence number a restart asks from only after `OnFill` has returned. Today it moves before the fill is handed over, so a crash in between loses
  the fill for good; a repeat is now harmless. A resent fill whose position is not restored must raise an alert, not only print "unrouted".
- **Not lockstep, no layout or wire change; `position-ids` only:** `main` has the old id, which names no position. Ids of before the L22 cutover have the old layout: nothing may be owed across it.
- **Check.** Four runs, killed after their last fill, Logging live. Run 1: buy 5 Mar, 2 filled (fill 11); buy 4 spreads, 1 filled (21, legs 22 and 23). Run 2: resend both: nothing
  changes; the missed 3 (fill 12) and 2 spreads (24, 25, 26) give Mar 8, May -3, spread 3 in both books, and a live order keeps its 7 reserved; resend all: nothing changes.
  Run 3: the same resends: nothing changes. Then drop the strategy's last May line: run 4 books the resend to the strategy's May only. Then drop fill 26 and its position lines from both books: run 5 books that leg alone, in both.

### P101. MUST PORT: a spread's algo status is the strictest of its legs' (C# `Provider/Server.cs`, `Provider/Context.cs`, `Execution/Order.cs`; Spec.md "Algo stop"; 2026-12-28)

**Its status part is reversed by P113 (2026-12-29); the rest stays.**

- **Rule:** Stopped, then ReduceOnly, then Live, the strictest first; not the enum's order (0, 2, 1), which stays. A spread has no switch of its own. It holds in each book apart:
  a strategy's positions, and the server's (the master).
- **`GetStricter(a, b)`** beside `AlgoStatus`; **`Instrument::SharesLegWith(other)`**: true when a leg of one is a leg of the other, an outright being its own leg.
- **`ServerContext::TrySetAlgoStatus(OrderId, AlgoStatus)`:** under the row's lock, an outright takes the status given, a spread the strictest of `LegPositionIds`' rows from its own
  pool, read inside the lock. On a change: `ExchangeTimestamp`, `NicTimestamp` (`Clock::Now`) and `AlgoStatus` (@17). Returns whether it changed.
- **`Server::OnControlAlgoStatus(orderId, algoStatus, shouldCancelAlgoOrders = false)`:** first the outright named, or each leg of the spread named; then every allocated
  spread of the same pool and `StrategyId` that shares a leg with it. Each row through one helper: `TrySetAlgoStatus`; on a change, the row on record as before
  (now nothing is written when it did not change); then, if `shouldCancelAlgoOrders` and (it changed, or an outright was named, or the row is the one named), `CancelAlgoOrders(row)`, itself unchanged.
- **`ReadExecution`, `ControlType::AlgoStatus`:** one call, with `shouldCancelAlgoOrders = status != Live`. A refused order's stop passes false, as before; a refused spread order so stops both legs.
- **Allocation:** `AllocateServerPosition` and `AllocateStrategyPosition` set `AlgoStatus` after `LegPositionIds`: a spread's from its legs. After the count is published a spread calls
  `TrySetAlgoStatus` once more, for a click on a leg in between.
- **Position orders:** the target of one on a spread is clipped to `min(leg MaxPositionQuantity / |weight|)`, not to the spread row's limit (`Context::GetMaxPositionQuantity`); only if C++ algos work position orders.
- **Not lockstep:** no layout or wire change. The C# windows send the same controls as before, so with a server that lacks this a spread keeps its own switch: a stop on
  a month does not stop its spreads, while Stop All still stops everything.
- **Check.** ZC March, May, July and their three spreads, strategies S1 and S2, all Live with one order resting on each. S1 stops March: S1's March, Mar/May and Mar/Jul are Stopped and only those
  three orders are cancelled. S1 stops Mar/Jul: July is Stopped too, May trades. The master stops March: both strategies' March and Mar/May orders are cancelled and a Mar/May create is refused
  `AlgoIsStopped`. May ReduceOnly: May/Jul ReduceOnly. An exchange refusal of S1's Mar/May: S1's March and May are Stopped, July Live, no cancel from the server, S2 untouched.

### P102. MUST PORT: a fill after its order ended releases nothing and is booked once (C# `Provider/Server.cs`, `Provider/RiskLayer.cs`, `Execution/Order.cs`; Spec.md "A fill after its order ended"; 2026-12-28)

- **`Fill`** gains `bool IsLate` @53, the first reserved byte after `FillType` @52. 64 bytes as before. JSON: `"IsLate":false` right after `FillType`, on every fill line; a line without it reads false.
- **`Server::OnFill`,** after the repeat check: `isLate = the row's OrderStateStatus == Done`, read before the state is written, and stored on every fill of the event, both ways.
  If late, write only `QuantityFilled` to the row, under its lock, and tell the `RiskLayer` nothing of the state; else `WriteOrderState` as before. The rest is unchanged: positions, both `OnFill`s, the state and the fills on the channels.
- **`RiskLayer::OnFill`** releases nothing when `!isReserved || fill.IsLate ||` the instrument is legged.
- **`OnMissedFill`** sets `IsLate = true` on each fill and no longer passes `isReserved = false`. The client keeps its `Generation` check.
- **`Position::IsRiskEvent`:** unchanged; its comment now says it also stops the second Done.
- **Not covered, as before:** a late fill whose row already holds the slot's next order throws "unknown order".
- **Not lockstep.** A server without it sends 0, which reads as today. **Check:** your 17, and 20,000 random orders, cancels, fills and late fills against a model of both reservations and both positions.

### P103. MUST PORT: `FloorToTicks` and `CeilingToTicks` forgive 0.000001 of a tick (C# `Data/Instrument.cs`; Spec.md "Rounding to ticks"; 2026-12-28)

- `floor(price * InverseTickSize + 1e-6)`, `ceil(price * InverseTickSize - 1e-6)`; `FloorPrice` and `CeilingPrice` are those times `TickSize`. `RoundToTicks` is unchanged.
- **Check:** `TicksToPrice(x) - TicksToPrice(z)` floors and ceils to `x - z` for 200,000 random pairs at 0.1, 0.01, 0.005, 0.0005, 0.00005, 0.25 and 1 (before: 25 to 30% wrong at the first five).

### P104. MUST PORT, WITH THE CME SERVER: a product's spreads are published nearest first, or publishing throws (C# `Provider/Context.cs`, `Strategy/Strategy.cs`; Spec.md "The order of spreads"; 2026-12-28)

- **The user's rule: whoever publishes sorts; the library never sorts, it throws.**
- **`ServerContext::OnInstrumentHeader`,** for a spread, after its fees and before anything is written: the smallest and the largest `LastTradeTimestamp` of its legs (a leg that is not a future counts as 0). Less than the pair of the last
  spread of the same `Definition.Exchange` and `Definition.Root`, compared smallest first: throw, naming both. Equal is in order. Keep the pair per product, only of spreads that were published.
- **The CME server** must publish in that order, or it stops at startup. It does today: HFT_cpp ran the rule over both catalogs as CmeServer sorts them (2026-12-28), Production's 102,183 spreads and NewRelease's 102,189, and
  found none out of order. 2,707 and 2,849 equal the one before, so only a strictly nearer one may throw; about 4,000 in each have a leg on another root, so the times come from the legs' own headers.
- **`Strategy.GetSpread` (C# only):** both legs futures of the asked exchange and root, weights equal and opposite, the first that fits.
- **Check:** corn Mar/May, Mar/Jul, May/Jul is accepted; Mar/May after Mar/Jul throws and publishes nothing; a wheat Mar/May after a corn Mar/Jul is accepted; May/Jul goes on after a refusal.

### P105. MUST PORT: a position's rows are written by its CoreGroup thread alone; one read path for the injection queue and the clients (C# `Provider/Server.cs`, `Provider/Context.cs`, `Provider/Client.cs`, `Socket/InProcessSocket.cs`; Spec.md "A position has one writer"; 2026-12-28)

- **Instead of the exclusive lock you proposed** (the user's decision): the admin and listen threads inject a message, and the owner writes. `AcquireLock` stays what it is, a mark for readers.
- **`InProcessSocket`** loses its type parameter: `InProcessSocket(name, capacity, maxMessageLength)`, `Write<T>(value)` (throws when `T` is longer), `ReadStatus TryRead(span&)` as a client's socket gives it; `ReadCount` moves only on `New`. The server's hold `sizeof(PositionOrderTarget)`.
- **`Server::ReadExecution`:** first load the CoreGroup's client ids, **then** drain the injection socket, then those clients. The order matters: a client polled in this pass was announced after what was injected for it. Both go through
  `ReadMessages(source, isInjected)` and one handler, `OnExecutionMessage(bytes, isInjected)`: the old switch, except that an injected `OrderTarget` goes to `SendServerOrderTarget`, and `ControlType::PositionRows` counts only when injected.
- **`Server::Inject(orderId, message)`** replaces `EnqueueOrderTarget`.
- **`ControlPositionRows`** (`ControlType::PositionRows = 204`, in-process only): `OrderId`, `int32 OrderRowStart = -1`, `int32 OrderRowCount = 0`. Handler: with a count, write start then count under the row's lock (`SetOrderRows`); then `SetAlgoStatus` with the row's own status, which moves a spread's to its legs'.
- **`Server::ResetStrategyPositions`** (was `ServerContext`'s), listen thread, per position of the strategy: an outright whose `AlgoStatus` is not the admitted one: inject `ControlAlgoStatus`; a working `PositionOrderTarget`: inject one with status Done; then `RecoveryWrite` the two rows the algo writes, as before. It does not wait.
- **`AllocateStrategyPosition`** no longer writes to an existing row: it returns the new block's start (-1: none), and `AllocatePositionRows` replies with it and injects `ControlPositionRows`.
- **P101's second `TrySetAlgoStatus`** at allocation goes: after the count is out, a full fence, then `IsAlgoStatusStale(row)` (the legs' strictest differs from the row); if so, inject `ControlPositionRows` with no rows. `OnControlAlgoStatus` has a full fence between the legs and the walk over the spreads.
- **`Client::AllocatePosition`:** after the reply, a strategy waits until its row's `OrderRowCount` is not 0, printing every 3 s which CoreGroup thread it waits for. A C++ client must do the same.
- **`LoadAllocatedPositions`** reads the injection socket of the position's CoreGroup itself after each line (`ReadInjectionSocket`, which `ReadExecution` uses too): no CoreGroup thread runs yet, and a position's second line, with its order rows, injects them.
- **A restart does not answer `NotReady`** for its reset: a refused connect ends the strategy's start. The new process may read `Live` until the core thread's next pass; its orders are read after the reset, so they are refused.
- **Your trap, an event with two fills for one position,** is unaffected: nothing here waits for a row.
- **Not lockstep.** **Check:** your 200,000 meetings, with the listen side calling the new reset: no odd sequence, no wrong status; a Live strategy with a working position order restarted: Stopped, none working, and an order sent at once is refused.

### P106. MUST PORT: a position with no CoreGroup thread stops the server's start (C# `Provider/Server.cs`; Spec.md "A position has one writer"; 2026-12-28)

- **`Server::ThrowIfNotServed(instrument)`,** called first in `AllocatePositionRows`, before its spread's legs are walked: so for every line of the week's file, every position file and every ask. It throws when
  - the instrument's CoreGroup has no injection socket (0, or one not in `ServerHeader::CoreGroupIds`): `Server.ThrowIfNotServed: {symbol} has a position but is in CoreGroup {id}, must be in one with a thread; configure its segment and market-data channel on {server}, the server does not start without them`;
  - a leg's CoreGroup is not its spread's: `... {symbol} is in CoreGroup {id}, its leg {leg} in {id}, must be in one; configure the leg's segment and market-data channel with the spread's`.
- **At startup nothing catches it:** `LoadAllocatedPositions` and `LoadPositions` let it through, and **CmeServer must end the process with the message.** It throws in the middle of `LoadPositions`, so whoever went on would lack every
  position file after that one. A caller may catch only the unlisted-contract exception, which `LoadPositions` throws at its end with the rest loaded; in C++ the two have different types (`std::logic_error` here, `std::runtime_error` there). In `ReadAdmin` it is any failed allocation: the ask is answered refused and the server goes on.
- **Flat positions count.** The week's file names every position made this week, so a segment taken out in mid-week stops the start until it is back.
- **CoreGroup 0 stays without an injection socket**; `ReadAdmin` is unchanged.
- **Check:** a week's file with a position in CoreGroup 0: no start, the message names it; the same for a held position's file; at run time a strategy asking for one is refused, as is a spread with a leg in CoreGroup 0; one whose legs are served is not.
### P107. MUST PORT: every path allocates a spread's legs before the spread (C# `Provider/Server.cs`; 2026-12-28)

- The walk over the legs moves from the public `OnAllocateInstrument(clientId, ref)` into the private one with `writeAdminReply`, which calls itself with false for each leg. The public one checks the client id and calls it with true.
- **Why:** `LoadPositions` calls the private one, so at the first start of a week (no instruments file yet) a held spread whose legs were not allocated ended the start.
- **Check:** a held calendar alone, and with both legs, its file read first: the start holds 3 positions in each book.
### P108. MUST PORT, WITH THE CME SERVER: a missed fill of an earlier week is refused; an unlisted held position stops the start (C# `Provider/Server.cs`, `Execution/OrderIdAllocator.cs`; Spec.md "A fill the last server missed"; 2026-12-28)

- **`OrderIdAllocator::GetWeekBegin(utc)`:** the Sunday 00:00 UTC at or before it; `GetFirstGeneration` uses it.
- **`Server::_weekBegin`:** `GetWeekBegin(now)` at construction, then `GetWeekBegin(date)` first in `LoadAllocatedPositions(date)`, also when the week has no file. Not the clock's: a server may start on a Saturday for the week to come, or run past
  Sunday 00:00 UTC. It is read only for orders this run does not know, so a running server's own fills never meet it.
- **`OnMissedFill`,** in its first loop, after the unknown-order check: `ExchangeTimestamp < _weekBegin` throws `Server.OnFill: fill {fillId} of {quantity} at {price}, order {id}, traded {time}, must be of this week (from {weekBegin}): an earlier week's ids name
  other positions (this one is {symbol} now); the fill is not booked, correct the position by hand`. Nothing is booked. An exchange time of 0 is refused too: nothing shows that it is this week's.
- **The fill's own contract** is known to the adapter only (its SecurityID): **the CME server must raise an alert that names it,** with quantity, price and time, and go on.
- **An unlisted held position:** `LoadPositions` throws at its end, as it did, and **CmeServer must not catch it**: every exception of `LoadAllocatedPositions` and `LoadPositions` ends the start. No type of its own is needed (this replaces P106's note on two types).
- **Check:** in P100's second run, a fill of the first run's order dated seven days back: throws, nothing moves; the same fill dated today books. A held position in a contract that is not listed: the others load, then the start ends.
### P109. SHOULD MIRROR: an error reading a server's file names the file (C# `Tools/Json.cs`, `Provider/Server.cs`, `Provider/Context.cs`, `Execution/Order.cs`; 2026-12-28)

- `Json::Deserialize<T>(json, path)` calls the one without a path; on any failure it throws `Json.Deserialize: {path}, must hold JSON of {type name}; correct the file or restore it: {the original message}` (C#: `InvalidDataException`, the original inside).
- Used at the 14 reads of a server's start: core group, rate limit, exchange rate, tick rule, fees, message efficiency, `ReadPositionHeader`; `RiskLimit::FromFile`; the week's clients, instruments and positions; the position line and the fills in
  `LoadBookedFills`; the position line in `TryGetLoadableInstrumentHeaderId`.
- **Check:** each kind of file cut short: the start ends with a message that begins with that file's path.
### P110. MUST MIRROR: a fill that cannot be right stops the algo on its position (C# `Provider/Server.cs`; 2026-12-29)

The user's rule: "we dont stop everything on a mysterious fill we only stop the position". See Spec.md "A fill after its order ended".

- `public Action<string>? Alert`: raised on a CoreGroup thread with a finished text. CmeServer subscribes and only enqueues.
- `Server.OnFill`, last statement: `if (isLate) OnLateFill(in fills[0], existingOrderState.OrderStateReason)`.
- `OnLateFill(in Fill fill, OrderStateReason orderStateReason)`, not inlined: `OnControlAlgoStatus(fill.OrderHeader.OrderId, Stopped, shouldCancelAlgoOrders: true)` directly, as this thread owns the rows; then print and `Alert`. The text:
  `Server.OnLateFill: {symbol} fill {fill id} of {quantity} at {price}, order {client order id}, traded {exchange time}, came after its order had ended ({reason}); it is booked and the algo is stopped on its position: find out why before resuming`.
- `ThrowFillRefused(in Fill fill, OrderId orderId)`, noreturn and not inlined, `orderId` the event's order: when `IsPositionAllocated(orderId)`, **`Inject`** a `ControlAlgoStatus { OrderId = orderId, AlgoStatus = Stopped }`, whose
  handler cancels the algo orders too; then throw. Never write the rows here: an unknown id can name a position of another CoreGroup. It builds the text itself, so `OnFill`'s frame does not grow. Two callers:
  - `OnFill`, a fill that is not of its event's order;
  - `OnMissedFill`, an unknown order (generation not below `_firstGeneration`, or a position not allocated, or not of the event's order).
- `OnMissedFill`, the order of the tests changes: first `IsPositionAllocated(fillOrderId) && fill.OrderHeader.ExchangeTimestamp < _weekBegin`, which throws as before and stops nothing, as the id names another position now; then the unknown-order test.
- **CmeServer:** its own stop after an exception from `OnFill` is then redundant for these two, and harmless.
- **Check:** two strategies on March corn, one of them also on May, the March/May spread and wheat, all with working orders, and a manual order on March. A late fill of strategy 1's March order: booked, 1 stopped on March and the spread, those two orders cancelled,
  one alert, all else trades on; the same fill again: no alert, nothing booked. A late spread fill: 1 stopped on March, May and the spread. An unknown order of this run on wheat: throws, 1 stopped on wheat only. A fill nine days old, with a low and with a high generation: throws, nobody stopped.

### P111. MUST MIRROR: a close is handled on the CoreGroup thread (C# `Provider/Server.cs`, `Provider/Allocate.cs`; 2026-12-29)

Found by HFT_cpp. `OnGenericTick` runs on the market-data thread, and on a closed status it wrote the `WorkingRisk` row and the CoreGroup's audit channel, which the CoreGroup thread writes: P105's fault. Two writers at once can leave the row's
sequence odd, and every reader then waits for good.

- `ControlType.SessionClosed = 205`, never on a socket. `ControlSessionClosed { Header<ControlType> @0; int InstrumentId = -1 @4; Timestamp ExchangeTimestamp @8 }`, 16 bytes.
- `Inject(int instrumentId, in T message)`; the `OrderId` one calls it with `GetInstrumentId(orderId)`.
- `OnTradingStatusUpdate`: the status is stored as before; when closed, only `Inject(instrumentId, ControlSessionClosed)`, still before the tick is published.
- `OnExecutionMessage`, `SessionClosed` only when `isInjected`: `OnControlSessionClosed`: `EndMessageEfficiencyDay(in state, exchangeTimestamp)`, then `_riskLayer.OnSessionClosed(instrumentId)`. `EndMessageEfficiencyDay` takes the close's `Timestamp` in place of the update.
- An instrument in CoreGroup 0 has no socket: the injection throws. CmeServer gives one no market data.
- **Check:** one thread sends a close every 25 microseconds while the CoreGroup thread books fills on that instrument: the row's sequence is even after each batch and the count is 0 after the last close.

### P112. MUST MIRROR: a refusal says whether its lots were reserved (C# `Provider/Server.cs`, `Provider/RiskLayer.cs`; 2026-12-29)

Found by HFT_cpp and ILink3. The risk layer took every refusal with its own side's source for one of `ValidateOrder`'s, which reserves nothing. The adapter's refusal inside the `OrderTarget` callback (session down) has the source Server too, but the
server had accepted the target and reserved it. Example: 2 working, an amend to 9 refused: the firm's row stayed at 9 until the order ended, and each such refusal kept one of the order's 29 target slots.

- `RiskLayer.OnOrderRejected(in orderRejected, bool isReserved = true)`: returns when `!isReserved` or the target is a cancel. The source is no longer looked at.
- `Server.OnOrderRejected(ref orderRejected, message, bool isReserved = true)` passes it on. Only the server's own refusal in `OnOrderTarget` passes false; the client and the adapter use the default.
- **Check:** an order of 2, on an outright and on a spread; the callback refuses an amend to 9, one to 1, and 40 more: the firm's row says 2 after each, on both legs; the next amend goes out.

### P113. MUST MIRROR: a spread has its own algo status; reverses P101's status part (C# `Provider/Server.cs`, `Provider/Context.cs`, `Provider/Allocate.cs`, `Execution/Order.cs`; 2026-12-29)

The user's: a failed order of a spread's algo must not halt the outright algos, nor the other way round. See Spec.md "Algo stop". P101's other parts stay (a position order's target is clipped to the legs' limits, the Risk Limits window lists outrights).

- `Server.OnControlAlgoStatus(orderId, algoStatus, shouldCancelAlgoOrders)` sets that one row, records it if it changed, and cancels that position's algo orders when asked. No legs, no spreads on a leg.
- Removed: `GetRowAlgoStatus`, `IsAlgoStatusStale`, `GetStricter`, `Server.SetAlgoStatus`, `OnControlPositionRows`' status part. `TrySetAlgoStatus` writes the status it is given. A new position starts at `AdmittedAlgoStatus`, a server's at Live, a spread's too.
- `ControlPositionRows` is sent only when there are order rows to give. `ResetStrategyPositions` resets a spread's switch too.
- `Server.StopAlgosSharingLeg(orderId)` (public: CmeServer calls it for a trade no position shows): every position of the same book (`StrategyId`, and the same pool) that shares a contract with it is stopped, its algo orders cancelled. Called by `OnLateFill`, and by the CoreGroup thread for the new injected
  `ControlFillRefused { Header @0 (ControlType 206), OrderId @4 }`, 12 bytes, which `ThrowFillRefused` now sends instead of a `ControlAlgoStatus`. Never on a socket: from a client it is ignored.
- `ReduceOnly` reads the order's own two switches; its room stays per leg (`RiskRoom.Reduce`).
- **Check:** resume Mar/May with both legs stopped: it alone is Live and may trade; a refused Mar/May order stops it alone; a refused May order May alone; a late Mar/May fill stops March, May, Mar/May and Mar/Jul, not July. Legs +1/-5 reduce only: sell 1 goes, sell 2 is refused.

### P114. MUST MIRROR: tick limits and the moving band (C# `Data/GenericTick.cs`, `Data/Instrument.cs`, `Execution/Order.cs`, `Provider/Server.cs`, `Provider/RiskLayer.cs`; 2026-12-29)

See Spec.md "Tick limits".

- **Names: ticks, not price** (the user's: a price is a double, ticks an int). `GenericTickType.PriceLimit` (17) is now `TickLimit` and `PriceLimitUpdate` is `TickLimitUpdate`, values and layout unchanged. `UpperTicksBound` and `LowerTicksBound` keep their names.

- **Layout, all together (L23):** `InstrumentState` is 80 bytes (was 72): `TickBandWidth` int32 @72 (row @200), `INT32_MAX` for none, a new row starts with that; 4 free bytes @76. Each type's own state moves from row @200 to @208:
  `FutureHeader.IsFrontMonth` @208, `OptionHeader.UnderlyingInstrumentHeaderId` @208, `StockHeader.ShortSaleStatus` @208, `PerpetualHeader` `FundingRate` @208, `NextFundingTimestamp` @216, `MarkPrice` @224, `IndexPrice` @232. The row stays 256 bytes, so no size check catches a mismatch.
- **`GenericTickType.TickBandWidth` = 104**, `TickBandWidthUpdate` (64 bytes): `TickHeader` @0, `Ticks` int32 @32, in grid ticks rounded down. Source: CME's `MaxPriceVariation` in the definitions, the snapshot (52) and the banding message (50); sent on a change. Absent: `INT32_MAX`.
- **`TickLimitUpdate.Ticks` is rounded into the band:** an upper limit down, a lower limit up, below zero too. CME's limits are not always on the tick (found by ILink3).
- `Server.OnGenericTick` stores it in `TickBandWidth` (volatile) before publishing; 0 or less is stored as `INT32_MAX`.
- **`OrderRejectedReason.OutsideTickLimits` = 61**, not discarded: it stops the algo and alerts, as a strict `Target` must fail loudly; `TryTarget` checks first and never sends one.
- `RiskLayer.ValidateOrder`, once the reasons so far are empty and before the rate limit: a create or a replace whose ticks are above `UpperTicksBound` or below `LowerTicksBound` is refused with `OutsideTickLimits`, an algo's and a manual order's alike. Reduce and Cancel are never checked.
  The band is checked by a client's risk layer only, so the server needs no reference price.
- **Client only (a C++ strategy, if there is one):** `Instrument.IsWithinTickBand(sign, ticks)`: reference = the last trade's last level, raised to the best bid, then lowered to the best offer; before the first trade the best offer for a buy, the best bid for a sell; `sign * (ticks - reference) <= TickBandWidth`; true with no band, or no price on the side it needs.
  `GetBestTicks`: its own book, INT32_MIN for no bid and INT32_MAX for no offer. A spread whose `IsImpliedMatching` is set and whose legs share its root takes on each side the better of that and its legs': implied bid = sum of weight x (leg bid if bought, leg offer if sold), implied offer the reverse; a side a leg lacks is not implied.
  **Amended later on 2026-12-29:** each leg's price counts times weight x the spread's `DisplayFactor` / the leg's (worked out once, at construction: `_legPriceWeights`), and the sum goes to ticks with `FloorToTicks` for the bid and `CeilingToTicks` for the offer, not `RoundToTicks`.
  Check: euro Dec/Mar, spread tick 0.00002, legs 0.00005: a sum of 0.00425 is a bid of 0.00424 and an offer of 0.00426. ZQ Jan/Feb, `DisplayFactor` 1 against 0.01: legs 96.500 and 96.450 make 5.0, which is 10 ticks of 0.5.
- **Check:** limits 1890/1610: 1890 and 1610 are taken, 1891 and 1609 refused on both sides with `OutsideTickLimits`, which stops the algo; a manual 1891 the same reason, stopping nothing; a resting order above a lowered limit may shrink and be cancelled, not grow.

### P115. MUST MIRROR: the tick-size tables say so in their names (C# `Data/Instrument.cs`, `Provider/Context.cs`; 2026-12-29)

The user's: "tick band" now means the band around the exchange's reference (P114), and what sets the tick size says "tick size". Names only: no layout, value or behaviour changes.

- `TickRuleType` -> `TickSizeRuleType`, `TickRule` -> `TickSizeRule`, `TickBand` -> `TickSizeBand`, `TickBands` -> `TickSizeBands`, `GetTickBands` -> `GetTickSizeBands`, `TickRulesDirectoryPath` -> `TickSizeRulesDirectoryPath`.
- **Shared memory:** the array `<server>/TickBands` is now `<server>/TickSizeBands`, at the same place in the creation order. Both ends must agree, so it deploys with L23.
- **Files:** `<server>/TickRules/<rule>.tickrule` is now `<server>/TickSizeRules/<rule>.ticksizerule`, its JSON keys `TickSizeRuleType` and `TickSizeBands`. None existed on 2026-12-29, on the box or the PC; the empty `TickRules` folders can be deleted.
- **Unchanged on purpose:** the catalog record's JSON key stays `"TickRuleType"` (`InstrumentDefinition` @5), as every catalog file was written with it.

---

## 8. Do not port (C#-only)

Nothing below needs C++ code. Where a C#-only feature put a value on a shared wire or into shared memory, the value is
listed.

- **C1. The `Mirror` project** (`Mirror/LocalMirror.cs`, `RemoteMirror.cs`, `TcpLink.cs`, `MirrorPacket.cs`,
  `MirrorConfig.cs`, `Program.cs`): remote desks run the normal Workspace against a copy of the CME server. Its TCP protocol
  (`MirrorPacketType` 1..11: `Row`, `Message`, `Heartbeat`, `GuiList`, `AllocatedClientId`, `ServerHeader`, `Ping`, `Pong`,
  and the folder sync's `FileAnnounce`, `FileRequest`, `FileChunk`, C24), `MirrorConfig.json` (role, server name, ports,
  `IPWhitelist`, `DirectoriesRoot`, `IsFolderSyncOn`; the clock mode was removed 2026-10-21) and the layout hash are
  between two C# ends only. What touches the C++ server on the CME box:
  - The **Local Mirror** reads the C++ server's regions and publishes changed rows. It copies rows with
    `SharedArray.TryCopy`, which never waits and never writes. Like every C# process, it does stamp row frames when it
    opens the regions (P14), and it never writes a row's content. So C++ row layouts and region names must stay byte-identical to C#'s, as they
    already must. Measured cost to the server: a line the server wrote since the last pass costs its next write to that line
    about +330 ns (a cross-chiplet ownership recall on Zen 4), once per hot line per pass; the Local Mirror runs on the
    housekeeping cores.
  - Each remote Workspace gets a **stand-in**, a C# `ManualClient` under the same name, connected to the C++ server like any
    client. It relies on P1, P2, P5 and P9 (§10, L7).
  - The Local Mirror publishes when a stand-in reads an order state. It relies on the server writing a fill's state and
    position rows **before** it sends the client the state message (as C# `Server.OnFill` does).
  - A remote desk's clock is the newest `NicTimestamp` among its principal's copied book rows (P34); it no longer reads
    `ServerHeader.Timestamp`.
- **C2. `Provider/RemoteClient.cs` and `IManualClient`.** On a remote desk the Workspace's manual client is a pass-through:
  each call (`OrderTarget`, `AllocateInstrument`, `ControlAlgoStatus`, `ControlRiskLimit`, all existing message types) goes
  up its admin channel to the Remote Mirror's `ServerSocket`, and the Local end makes the same call on the stand-in. It
  never reaches a C++ process. **Shared value: `ConnectRefusal::RemoteDesk = -7`** (P1), returned only by the Remote
  Mirror's `ServerSocket` to a plain `ManualClient`, which then opens a `RemoteClient` instead.
- **C3. New shared array `<server>/Latency`.** `SharedArray<Duration>` (one int64 of nanoseconds per row; below 0 =
  disconnected), capacity `ServerHeader.CoreGroupIds.Length` (64), region name `serverName / "Latency"`, opened by every C#
  `Context` right after `WorkingRisks` (`Context.GetLatency(coreGroupId)`). Only the C# Remote Mirror writes it, on the
  remote copy (row 0, the Mirror link). **The C++ server neither creates nor writes it**: on the CME box the first C#
  process to open it creates the region, and its rows stay unwritten, so they are never published over a remote copy's.
  Port the accessor only if a C++ context should read it.
  - **C# array ids** (creation order; used only between the two C# Mirror ends, which ship together): since 2026-10-16
    grouped by concept: 0 `ClientHeaders`, 1 `InstrumentHeaders`, 2 `InstrumentHeaderIdByInstrumentId`,
    3 `InstrumentIdsByClientId`, 4 `ClientIdsByInstrumentId`, 5 `MarketsByPrice`, 6 `ServerPositionHeaders`,
    7 `LocalPositionHeaders`, 8 `ServerRiskLimits`, 9 `LocalRiskLimits`, 10 `ServerWorkingRisks`, 11 `LocalWorkingRisks`,
    12 `OrderStates`, 13 `OrderTargets`, 14 `MessageEfficiency`, 15 `RateLimits`, 16 `CoreGroups`, 17 `Latency`
    (`OrderRisks` left shared memory the same day, P29). Until then new arrays were appended last to keep ids stable,
    which bought nothing, since the layout hash already refuses two different builds. C++ has no array ids, so nothing
    changes there.
- **C4. `Context.GetLayoutHash()`**: FNV-1a over each C# array's row size and capacity, in id order. The Local end sends it
  in every server-header packet and the Remote refuses to start when its own differs. It changes whenever a row size or
  capacity changes, so a C++/C# layout change will also require redeploying both Mirror ends (they already deploy together).
- **C5. `Timestamp.StopwatchNow`** (`Tools/Timestamp.cs`): the machine's monotonic `Stopwatch` as a `Timestamp`, for Mirror
  timing (ping, GuiList timer, timeouts). Never on a message.
- **C6. `SharedArray`**: `TryCopy(index, bytes)` (copy unless unwritten or mid-write; never waits), byte-level
  `RecoveryWrite(index, bytes)` beside `Write`, both through `AsValue` (length check). Used by the Mirror only.
- **C7. `Context`**: `GetSharedArray(arrayId)` replaces `Mirror()` and `EnumerateSharedArray()`; `SharedArrayEnumerable`
  deleted. `TryGetClientId(name, out id)` (P10, optional). `EnumerateOrders(instrumentId, strategyId, inFlightClientId)` is
  now one method on `Context`, walking every slot by its **target** row: a strategy workspace lists every order booked to its
  strategy whichever client sent it, an order the server has not answered is shown as `NewInFlight(target)` only for the
  workspace's own GUI client, and a slot mid-write is skipped (it used to spin forever on a row a dead client left
  mid-write). `CompositeOrderEnumerable` and the per-context overrides are deleted. GUI only.
- **C8. `ManualClient`**: `Open(principal, server)` takes the lowest free `_GUI<n>` (skips `AlreadyConnected`; asks a
  `NotReady` name again once a second for up to 5 s; at most 8; on `RemoteDesk` reopens as a `RemoteClient`), `GetGuiName`,
  `TryParseRemoteGuiName`; the constructor takes the GUI name and the principal explicitly instead of adding or stripping
  `_GUI`.
- **C9. Row struct code generation** (`OrderRejected`, `OrderState`, `OrderTarget`, `Fill`, `TickHeader`, `Header<T>`):
  `fixed` padding became plain `byte` fields (`Fill` pads with `Size = 64`), static constructors became constants or moved
  into the instance constructor, parameterless constructors are `AggressiveInlining`. Layout byte-identical (sizes,
  offsets, constructor bytes and JSON checked). .NET-only fixes.
- **C10. `Context.DirectoriesRoot`** (static, default `S:\`, which is `/mnt/S/` on Linux) replaces the hard-coded root in
  `ClientContext`/`ServerContext.DirectoriesPath`; only a Windows remote desk overrides it (Workspace `-d`,
  `MirrorConfig.json`). Paths are unchanged without an override. The C++ server keeps `/mnt/S/`.
- **C11. Workspace and widgets**: the latency display beside the clock and "Connection broken – reconnecting…", a
  `StateReason` column in the orders grid, the instrument-headers grid following the server's allocated instruments, no
  `AlertManager` on a remote desk, the simulation clock holding while a remote copy's header reads 1970.
- **C12. Projects**: `Provider` is a library; `Provider/Program.cs`, `Provider/TCPServer.cs` and
  `Provider/Properties/launchSettings.json` are deleted; `Mirror` is in `HFT.slnx` and `Build.csproj`.
- **C13. Harness algo** (`Testing/Test.cs`): `Target` → `TryTarget`, test-only.
- **C14. Wording and local renames**: `Simulator/spec.txt` and comments in `Simulator/ServerSimulator.cs`,
  `Provider/Position.cs`, `Socket/Protocol.cs` and `Socket/SharedArray.cs` (`PendingNew` → `InFlight`, `CancelAllOrders` →
  `TryCloseOutOrders`). The local `sameOrder` is renamed `isSameOrder` in `Position` and `Client::OnOrderRejected`, with the
  same logic. Mirroring these renames is optional.
- **C15. 2026-10-13, Mirror, Workspace and Logging** (C# processes only; what the C++ side must do for them is in P22):
  the Local Mirror checks `ServerProcessId` right after attaching and every pass and exits with the server; it takes its
  config's absolute path as its only argument (`MirrorConfig.json` in the working directory without one); the Remote writes
  -1 into `Latency[0]` as soon as its link drops; a Local Mirror restart over the same server is a link drop, and a server
  restart (a new `ServerProcessId` in the copied header) makes the Remote wipe its copy and every remote Workspace rebuild
  itself in place (the heartbeat no longer carries a Local start time: both C# ends deploy together); a Workspace on the CME box shows
  "Disconnected – server stopped, close this Workspace" once the server's process has exited; the C# Logging server polls
  each ring once per 100 ms live (§12).
- **C16. 2026-10-13, simulator: a crossed book in session is `Auction`.** `InstrumentSimulator` publishes
  `TradingStatus::Auction` while its exchange's session is open and its book is crossed (CME's pre-open), Open/Closed
  otherwise. Port it only if the C++ side has its own simulator; live, the status comes from the exchange.
- **C17. 2026-10-13, Workspace, widgets and Mirror** (C# processes only, nothing to port): the search widget is deleted;
  Instrument Headers opens Create Order and a ladder from its right-click menu for an instrument allocated to the
  Workspace's principal; widgets still restore by `InstrumentId`; the Local Mirror's alerts connect to Logging as
  `<server>/LocalMirror.alert`, since the C++ server holds `<server>.alert` (on the box, the C++ server must keep that
  name); `SharedArray.Clear(index)` (sequence 0, payload zeroed) is used by the Remote to wipe its copy on a server
  restart; a remote Workspace's `RemoteClient` sends no close message once the server it connected to has restarted
  (2026-10-14). Later on 2026-10-14, all C#-only: a Remote Mirror restart rebuilds the open remote Workspaces (the Remote
  posts its process id in `<server>/RemoteMirrorProcessId`, a desk-only letterbox); the desk's latency text; the GUI
  refactor. Its shared-type helpers (`OrderState.NewCancel()`, `Instrument.TicksToPriceString`, `Instrument.TickDecimals`,
  spelled `TicKDecimals` before) are GUI conveniences: port only if a C++ GUI or tool builds the same things.
- **C18. 2026-10-16, a strategy's own book is a field of its `Instrument`** (C# strategies and GUI only, nothing to port):
  each C# strategy kept its replica of the book in a shared region under its own directory (`<strategy>/MarketsByPrice`),
  written under sequence bumps because a strategy workspace's P&L read it. Now the replica is a plain `MarketByPrice64`
  field of `Instrument`, written by the feed thread with no sequence bumps; a strategy marks its P&L to it, a GUI to the server's book.
  `<server>/MarketsByPrice` (the server's book, which the C++ server writes) is unchanged: same name, same rows, same
  sequence bumps. A C++ strategy, if there is one, may keep its replica wherever it likes.
- **C19. 2026-10-17, Workspace, widgets and the risk-desk package** (C# processes only, nothing to port, one thing to
  check): Positions' Pause/Resume now sends `ControlAlgoStatus.StrategyId` = the Workspace's own strategy id, as Edit
  RiskLimit already did, instead of the strategy id in the row's `PositionHeader.OrderHeader` (which `OnFill` overwrites
  with the last fill's, so after an algo fill a server desk's Pause reached that algo's own switch, not the master). A
  server workspace therefore always sends `ServerStrategyId` (0). **Check:** the C++ server's `OnControlAlgoStatus` turns
  the master row for strategy id 0 (P25); no wire or layout change. Also C#-only: the Risk Limits menu lost "Copy
  .risklimit File Path" and "Open RiskLimits Folder"; File > "New Global Workspace" is "New Server Workspace"; the desk's
  `MirrorConfig.json` and `WorkspaceConfig.json` carry `//` comments (the C# reader skips them; neither file is read by C++).
- **C20. 2026-10-19 and 2026-10-20, Mirror, Workspace and the simulator** (C# only, nothing to port):
  `MirrorConfig.IPWhitelist` entries may be CIDR ranges (`"10.10.0.0/16"`) for desks whose VPN address changes;
  `LowLatency.StartBackgroundThread` spins instead of waiting on an event and `Workspace.Disconnect` polls instead of
  `Join` (a kernel wait on a GUI's STA thread pumps messages under NativeAOT and lost a wake-up, freezing a multi-window
  desk); startup windows go through one queue; the simulator's `CrossMask` is merged into the per-side masks and Ghost
  decays against the current depth; recorded TradingStatus tick histories are carried through but not yet applied. If a
  C++ GUI or tool ever blocks on its UI thread, the same rule applies.
- **C21. 2026-10-20, the Message Efficiency widget's colours** (C# only, nothing to port; display, `CanSend` unchanged):
  Efficiency is coloured against the MEP tiers and the new EMTEfficiency cell against the EMT (P32), each in four bands
  (green, yellow from 75%, orange from 90%, red at or over) of a warning ratio, `MessageEfficiencyTier.GetWarningRatio`:
  once a tier applies, the score's share of its benchmark; before that, if the score is already over the benchmark, the
  raw messages' share of the tier's threshold, so a day heading into a tier it would breach warns early. The MEP cell takes
  the highest of Tier1-3 (`MessageEfficiency.GetMEPWarningRatio`). A continuous gradient was tried and declined. If a C++
  tool ever displays the row, it should colour the same way.
- **C22. 2026-10-20, the simulator applies recorded TradingStatus** (C# only, nothing to port): a contract with a
  `.TradingStatus` tick history takes its status from it, not from the session schedule or the crossed-book guess, so a
  simulation sees the halts, early closes and pre-opens the live server hears from the exchange feed. Fills and targets read
  only that status; the schedule and the crossed-book guess remain as the fallback for data without status. Also: the
  simulator's level-update lists are sized from the update (a 305-level reopen message overflowed the old 128), and a feed
  message that fails ends the simulation run instead of being retried.
- **C23. 2026-10-21, a strategy's quote removes only the order states its book already shows** (C# only, nothing to port;
  `Position` is client code): `Position.TryGetQuote` subtracts an order only once the exchange has answered its latest
  target and the state's `OrderHeader.ExchangeTimestamp` is at or before the book's `ExchangeTimestamp`; otherwise it holds
  the last such quote. It reads the book in place through the new C#-only `SideByPrice64.TryGetBestLevelExcluding`. The
  simulator's republish of a user order's book change now crosses the exchange-to-NIC leg like its ack. **Check in C++
  (live correctness depends on it):** the `OrderState` the server writes carries the iLink TransactTime in
  `OrderHeader.ExchangeTimestamp`, and the book the server publishes carries the MDP TransactTime in `ExchangeTimestamp`,
  the same matching-engine clock for the same event. If either is a local receive time, a strategy's quote holds after
  every order change until a later book update, or subtracts states the book does not show yet.
- **C24. 2026-10-21/22, Mirror folder sync and timer resolution** (C# only, nothing to port; one file contract to keep):
  a desk whose `MirrorConfig.IsFolderSyncOn` is true (default false) copies the box's files under the folders of its open
  Workspaces (each GUI's principal folder and the GUI's own, never `Workspaces`), over the existing Mirror link: the desk's
  `GuiList` packet carries one byte, `IsFolderSyncOn`, the Local Mirror derives the folders from the listed GUI names and
  announces each file's length and write time every 100 ms, and the desk pulls what its copy lacks (`Mirror/FileSync.cs`).
  `FileSubscribe` existed for a day and was removed before shipping; the file packets are 9..11. **What touches the C++
  side:** the Local Mirror only reads files the C++ server and the C# Logging write (shared read; it never writes on the box).
  It treats a file bigger than 64 KB as append-only and fetches only what was appended, so a C++ writer that rewrites a big
  file in place (same or longer length) is copied wrongly until it shrinks: keep audits, fills, series and logs
  append-only, as they are. On Windows only, `LowLatency.RaiseTimerResolution` (`timeBeginPeriod(1)` plus the Windows 11
  `PROCESS_POWER_THROTTLING_IGNORE_TIMER_RESOLUTION` opt-out) keeps a hidden Mirror's 1 ms loop at 1 ms; Linux needs nothing.
- **C25. 2026-10-23, the simulator hands a target to the exchange at its own time** (C# only, nothing to port; the
  simulator is not ported): `ExchangeSimulator.FromClientToExchange_OrderTarget` offers each target's exchange time to the
  clock, so a target is no longer judged after the next market event (Simulator/spec.txt).
- **C28. 2026-10-27, the phone app and the ladder's instrument picker** (C# only, nothing to port; the GUI, the Mirror's Remote
  end and the phone are C#): `Phone/` runs a desk's Remote Mirror and GUI in one Android process over `Memory.IsInProcess`
  (plain blocks found by name, no shared memory), dialling the Threadripper desk's relay; ARM64 and Android guards in Tools
  (`Pause`, `ProcessId.IsAlive`, `Application`'s signal hooks, `FileSystemPath.OSType`). Every ladder picks its instrument in
  its header. The box and the C++ server see the phone as one more GUI of a desk (`<principal>_GUI<n>@<model>`).
- **C27. 2026-10-27, the Local Mirror's one publish cadence, and the relay** (C# only, nothing to port; the Local Mirror on
  the box is the C# one): the box's Local Mirror now reads every server row 10 times a second whatever the number of
  desks (it was 10 per desk plus one per remote trader's order), so the server's per-pass reader cost (P-series "+330 ns
  per hot line") is fixed, not per desk. A desk may relay its copy to a phone; the box sees one more GUI of that desk.
- **C26. 2026-10-23, a strategy ends when its server goes** (C# only, nothing to port; strategies are C#): a realtime
  `Scenario` checks once a second whether its server's process has exited or the header names another one
  (`Client.IsServerAlive` false), then alerts once and ends. It relies on what P22 already requires of the C++ server: post its
  own `ServerProcessId` in the header at startup, and a restarted server posts its new one.
- **C29. 2026-11-20, `StackList` and `ArrayList` sorts allocate nothing** (C# only, nothing to port): the flaw was .NET's
  span sort wrapping a comparer in a new delegate on every call; `std::sort` has no such cost. `StackList.Sort<TComparer>`
  is now a stable insertion sort over a struct comparer, and `ArrayList.Sort` takes a `Comparison<T>`. No caller, layout or
  wire value changed. Only if the C++ side ever sorts a short stack list by a comparer and needs the same order for equal
  keys: the C# sort is stable.
- **C30. 2026-11-21, the GC monitor checks on the Clock thread** (C# only, nothing to port; there is no collector in C++):
  `GCMonitor` no longer uses a thread-pool timer, so a live C# strategy has no .NET thread pool. No shared layout, wire
  value or timing a C++ process can observe changed.
- **C31. 2026-11-22, `Correl`, `Statistic<TPoint>` and `FileType.Correl = 15`** (C# only, nothing to port; statistics
  belong to C# strategies and `FileType` only names a file extension for the C# Logging): a strategy can make and save
  an exponentially-weighted correlation. Likewise `FileType.Markout = 14` (2026-11-20). If the C++ side ever mirrors
  `FileType`, these two values are taken.
- **C32. 2026-11-22, statistics start as a plain average** (C# only, nothing to port): `Mean`, `StdDev`, `Factor` and
  `Correl` weight each of their first 1 / alpha values by 1 / (values so far), and a seed counts as one half-life of
  observations. No layout or wire value changed; the saved point structs are the same.
- **C33. 2026-11-22, `FactorPoint.Score` is computed, `FastFactor`/`FastStdDev` deleted** (C# only, nothing to port): the
  struct a C# strategy sends its own C# Logging shrinks from 64 to 56 bytes; no C++ process reads it.
- **C34. 2026-11-22, statistics' points carry a `Timestamp`; the chart plots them** (C# only, nothing to port): the
  points a C# strategy sends its C# Logging grow by 8 bytes each (16 for a factor); no C++ process reads them.
- **C35. 2026-11-23, `Markout` names its fill and carries a fair value** (C# only, nothing to port): the record a C#
  strategy sends its C# Logging is now `MarkoutId` (the fill's `FillId`), `ExchangeTimestamp`, `BidPrice`, `AskPrice`,
  `FairValuePrice`, `MarkoutDuration`, `MarkoutTag`, 49 bytes where it was 58; no C++ process reads it. `Fill` and
  `FileType.Markout = 14` are unchanged. If the C++ side ever writes markouts, the fill is joined by `FillId` with
  `OrderHeader.ExchangeTimestamp`, and the symbol is the file's folder, not an `InstrumentId`.
- **C36. 2026-11-24, Logging reads a closed link to its end** (C# only, nothing to port): `ServerSocket.TryReadToEnd`
  (`TryRead` without the status gate; a close message still requests the close) exists for Logging's reader alone, with
  `LoggingServer.OnDirectClosed` and the locked `LoggingSocketReader.Dispose`. It is why the message-efficiency rows the
  C++ server posts at stop (P24) now reach the files: until this they were lost at every restart, with nothing wrong on
  the C++ side. Do not give the trading server an ungated read: nothing a dead strategy left unread may be processed.
  P50 and P51, in the same change, are the parts in shared socket code.
- **C37. 2026-12-02, Telegram's config is one file per server** (C# only, nothing to port): the C# Logging server reads
  `<server>/Telegram/Alert.telegramconfig` (whole-file JSON, `{ "ApiToken", "ChatId" }`) and sends every alert of that
  server there, the C++ server's among them (its `<server>.alert` link is unchanged). `S:\Telegram.json` is no longer
  read. Deploy: create the file in the server's folder on the CME box before starting the new Logging: a Realtime Logging
  throws at startup without it (done 2026-12-02 for `CME_NewRelease` and `CME_Production`).
- **C38. 2026-12-07, revised 2026-12-08: the calendar** (C# only; no C++ code to port. There is a layout change to deploy
  with, a new C# process to run beside the live server, and two enum numbers to reserve). See Spec.md "Calendar".
  - **The 2026-12-07 array is gone.** `<server>/CalendarEvents` (1,024 rows × 128 bytes, right after
    `InstrumentHeaderIdByInstrumentId`) was replaced the next day. The array ids after it are back where they were before
    2026-12-07. If anything on the C++ side was changed for that array, undo it.
  - **Five rings instead:** `<server>/EconomicEvents`, `ReportEvents`, `HolidayEvents`, `ContractEvents` and
    `WeatherEvents`.
    - The server allocates none of them. Whichever C# process opens one first creates it by name.
    - The C++ server neither creates, reads nor writes them.
    - Both Mirror ends open them right after the server's arrays, so the layout hash covers them (L17).
  - **Who writes them.** Live, `Calendar.exe` (`Calendar <ServerName>`), a new C# process beside the server.
    - It attaches read-only to the posted `ServerHeader` and the instrument headers the C++ server writes. From those
      headers it reads `ProductGroupRoot` and the futures' dates.
    - It downloads Forex Factory, NASS and CME's trading schedules (the Reference Data API credentials file under
      `S:\CME\Config`, already on the box).
    - It files events under `<server>/CalendarEvents/<type>/`, publishes them into the rings, and exits when the server's
      process exits.
    - The C# LoggingServer no longer has a calendar thread.
  - **The currency enum.** `Currency` keeps `CNY = 18` and `All = 255`. Only the economic calendar uses them; no
    instrument or rate does. Reserve both numbers in the C++ enum, so that a later C++ currency does not reuse them.
- **C39. 2026-12-15, the backtest's file reading and merge** (C# only, nothing to port; no wire, layout or deploy change).
  `Data.TickQueueManager` fills each tick file's ring on a thread of its own, and `Data.TickMerge` finds the earliest
  front by scanning a small array instead of a locked heap; `Tools/Collections/LockedArrayList.cs` is deleted. The merge
  order is unchanged (`TickMergeKey`, P53; at an equal key the queue keyed first). See Spec.md "Backtest file reading and
  merge".
- **C40. 2026-12-15, a backtest's economic events come from `Z:\EconomicEvent`** (C# only, nothing to port; no ring,
  layout or deploy change). In a backtest, `CalendarPublisher` reads `Z:\EconomicEvent\<yyyy-MM-dd>.economicevent` (a
  JSON array of `EconomicEvent` per day, Forex Factory history 2024-01-02 to 2026-12-14) instead of the server's
  `CalendarEvents/Economic`. Live Calendar.exe (C38) is unchanged. See Spec.md "Calendar", "Economic history".
- **C41. 2026-12-15, every backtest server starts from a template server** (C# only, nothing to port; simulation only).
  `Scenario.TemplateServerName` (default `CME_Template`) names a folder under `S:\Servers\Simulation`. `Scenario.Start`
  copies in each of its files that the backtest's server lacks: fees for 495 CME Group roots, 21 exchange rates and 244
  message-efficiency files. Live servers are untouched. The currencies it needs are P84. See Spec.md "Template server".
- **C42. 2026-12-15, holidays are economic events; the `HolidayEvents` ring is gone** (C# only, nothing to port; a C#
  layout change to deploy together). The C++ server never created, read or wrote the calendar rings (C38), so nothing on
  the C++ side changes.
  - `<server>/HolidayEvents` and `HolidayEvent` are removed, so there are four rings. The Mirror's two ends, the
    workspaces and Calendar.exe must be rebuilt together, because the ring list is part of the Mirror layout.
  - The P83 note on `HolidayEvent`'s `ProductGroupRoot` @88 no longer applies.
  - A Forex Factory "Holiday" row is now an `EconomicEvent` with `ImpactType.Holiday = 3`, filed at 00:00 New York on its
    date. Reserve `CalendarEventType` 2 (was Holiday) so nothing reuses it.
  - Calendar.exe no longer downloads CME's trading schedules. See Spec.md "Calendar", "Holidays are economic events".
    (Superseded 2026-12-15 by C43: the API downloader is deleted, and sessions come from TradingSessionList.dat.)
- **C43. 2026-12-15, session events from TradingSessionList.dat; spans per folder; a download never changes the past** (C#
  only, nothing to port to HFT C++). `CalendarEventType.Session = 8`: reserve it. `SessionEvent` (112 B) is filed under
  `Z:\SessionEvent\CME\ProductGroup\<root>\` and `...\MarketSegment\<id>\<yyyy-MM-dd>.sessionevent`, one JSON line per
  version, no ring. The CME server's reader of the segment folders belongs to the CME repo, not this port. Calendar day
  files are now `.<type>event` (were `.calendarevent`). See Spec.md "Calendar", "Session events".
- **C44. 2026-12-16, calendar events are 64 or 128 bytes; `Name` left the header** (C# only, nothing to port; a C# layout
  change to deploy together, as C42). `CalendarEventHeader` is 24 bytes; `EconomicEvent` 128 B with `Title` @44; the other
  types 64 B (`SessionEvent`: `ProductGroupRoot` @24, `TradeDate` @32, `MarketSegmentId` @40, `TradingStatus` @41). The
  CME server's future reader of `.sessionevent` files reads JSON by field name, so offsets do not reach it. See Spec.md
  "Calendar", "Sizes are 64 or 128 bytes".
- **C45. 2026-12-16, live and backtests read the same calendar files** (C# only, nothing to port; supersedes C40 and the
  `<server>/CalendarEvents/<type>/` folder of C38). Each type has one folder, `Z:\<type>Event` (`Z:\EconomicEvent`,
  `Z:\ReportEvent`): CalendarDownloader appends to it (C46) and every server, live or backtest, reads it. `Z:\EconomicEvent` is
  now one JSON line per version, like every calendar file, not a JSON array per day; Forex Factory history 2023-12-31 to
  2026-12-18. On the box `Z:` is `/mnt/Z`. See Spec.md "Calendar", "Files".
- **C46. 2026-12-16, CalendarDownloader.exe downloads; Calendar.exe only publishes** (C# only, nothing to port; a new C#
  process to deploy). `CalendarDownloader.exe` runs 24/7 on one machine and files Forex Factory, NASS and CME's
  TradingSessionList.dat on Z:, including `Z:\SessionEvent\CME\MarketSegment\<id>\` that the CME server's future reader
  reads. Calendar.exe (C38) no longer downloads; it reads the files each hour. P85's start order is unchanged. See Spec.md
  "Calendar", "CalendarDownloader".
- **C47. 2026-12-16, every calendar type from Z:, a fifth ring `<server>/SessionEvents`** (C# only, nothing to port). Weather
  runs are now filed (`Z:\WeatherEvent`, CalendarDownloader every 5 minutes: the timetable, then the public buckets' landing
  times); history was built for weather, NASS reports (`Z:\ReportEvent`) and CME sessions (`Z:\SessionEvent\CME`, from the
  recorded Databento status). The publisher puts the allocated product groups' and their segments' session changes into a
  new ring, `<server>/SessionEvents` (4,096 slots of `SessionEvent`, 64 B), created by whoever opens it first: the C++
  server allocates nothing for it. The Mirror opens it on both ends, after the other four rings, so its layout hash changes:
  box and desks deploy together. The `.sessionevent` layout the CME server's future reader reads is unchanged. See Spec.md
  "Calendar".
- **C48. 2026-12-16, sessions skip test groups on real segments; a failing calendar source retries each pass** (C# only,
  nothing to port). CalendarDownloader skips a group whose product complex (tag 1227) names TEST or AUTOCERT, so segment 64
  no longer opens at 22:01 UTC in maintenance; the CME server's reader (CME 75a8699) needs no rule of its own, since it
  reads the filed segments. A failed source is tried again at every one-minute pass. The box's CalendarDownloader
  must be built from this commit or later. See Spec.md "Sessions", "CalendarDownloader".
- **C49. 2026-12-16, fixed-size strings hold their bytes in an inline array** (C# only, nothing to port; HFT_cpp's
  reconciliation item D). A C# struct's parameterless constructor never zeroed a `fixed byte` buffer, so `new() { ... }`
  in a reused slot kept the last value's strings. `String4`..`String512` now hold an `ArrayN<byte>`. Sizes and layouts are
  unchanged. See Spec.md "Fixed-size strings hold their bytes in an inline array".
- **C50. Moved to P87 (MUST PORT).** It was wrongly listed here: C++ must use the same `InProcessSocket` as C#.
- **C51. 2026-12-16, C# reserves instrument id 16383 as C++ does** (nothing to port: C# now matches C++). C#
  `OrderIdAllocator.NoInstrumentId = 16383` (CME iLink 3's mass-cancel `OrderRequestId` sentinel) and
  `MaxInstrumentId = NoInstrumentId - 1`, as C++ `BusinessLayer.hpp`. See Spec.md "Instrument id 16383 is reserved".
- **C52. 2026-12-16, C# `Json`'s resolver walks its registered contexts with no lock** (nothing to port: C++ has no
  runtime resolver; glaze is compile time). The walk held a lock while calling the contexts, and an assembly's module
  initializer takes that lock to register its context, so a thread touching a new assembly and a thread serialising
  deadlocked (C# Logging, open item A30). See Spec.md "Json resolver".
- **C53. 2026-12-16, session events one folder per CME environment; `CalendarPublisher Production|NewRelease`** (C# only,
  nothing to port to HFT C++; P92 is its message text). `Z:\SessionEvent\CME\Production` and `...\CME\NewRelease`, each
  from its own TradingSessionList.dat (`SBEFix/Production`, `SBEFix/NRCert`), same layout under each
  (`MarketSegment/<id>`, `ProductGroup/<root>`). CalendarDownloader files both; the publisher takes the environment and
  attaches to `CME_<environment>`; backtests read Production. The CME server's reader is CME's (ILink3, CME 68ade25:
  default `/mnt/Z/SessionEvent/CME/<Production|NewRelease>`). The old `Z:\SessionEvent\CME\{MarketSegment,ProductGroup}`
  are retired. See Spec.md "Session events".
- **C55. 2026-12-29, a spread's ladder shows its implied volume** (C# GUI only): `Spread.NewImpliedMarketByPrice` and
  `GetTicksPerWholeTick`, `LadderWidget`. It reads the server's books and `IsImpliedMatching`; nothing on a wire or in shared
  memory changes. What it corrected in `GetBestTicks` is in P114.
- **C56. 2026-12-30, a spread's legs are added to the profit series with it** (C# strategy library only): `ProfitSeries.Add`. A
  strategy that got only a spread's position had an empty `Profit` series. The position rows and fills it reads are unchanged.
- **C57. 2026-12-30, the menus' icons are drawings, and Instrument Headers has an IsFrontMonth column** (C# GUI only):
  `Widget/EmojiIcons.axaml`, `WidgetMenus.NewEmojiIcon`, `InstrumentHeadersWidget`. The column reads the future header's
  existing `IsFrontMonth`; nothing on a wire or in shared memory changes.
- **C58. 2026-12-30, strategies build against the PRODUCTION snapshot in place of Staging** (C# build files only): `Strategy.targets`'
  properties `ProductionBin` and `ProductionNativeDlls`. No code, layout or wire change.
- **C59. 2026-12-30, profit is marked at the implied quote, and an outright's ladder shows its implied volume** (C# strategy library
  and GUI only): `Instrument.Spreads`, `Instrument.TryGetImpliedQuote`, `ImpliedQuote`, `Position.ImpliedProfit`,
  `Spread.AddImpliedMarketByPrice`. They read the books and `IsImpliedMatching` as they are; nothing on a wire or in shared memory
  changes. `LeggedHeader.IsOneToOne()` is the check C++'s `Client` already makes, given a name. The C# simulator books a spread fill's
  legs at the implied quote; the CME server books the leg prices CME sends, as before.
  **Corrected the same day (HFT_cpp found it):** one change is in code C++ also has. `Context.TryGetQuote` reads the server's row again
  while it is being written, up to 1,000 tries (`ReadTopOfBook`), where it returned false at once. Ported with `IsOneToOne` on C++'s
  branch `position-ids` (its report, section 68). The CME server calls neither, so it needs no rebuild.
- **C60. 2026-12-30, the ladder has a button for the real and one for the illustrative implied volume** (C# GUI only):
  `LadderWidget`. `Spread.NewImpliedMarketByPrice` and `AddImpliedMarketByPrice` no longer look at `IsImpliedMatching`; the ladder does.
- **C61. 2026-12-30, a backtest strategy can limit its fills per session** (C# strategy library only): `Strategy.SetRiskLimit` writes the
  existing `RiskLimit.MaxFillsPerSession` in a simulation. No layout, wire or server change.
- **C62. 2026-12-30, a new ladder is 548 high, so two stack in a maximized workspace** (C# GUI only): `LadderWidget.DefaultHeight`.
- **C63. 2026-12-30, the risk limit window says whether it edits or requests** (C# GUI only): `RiskLimitsWidget.EditRiskLimit`.
- **C64. 2026-12-30, a strategy workspace imports risk limits, and has no Requests tab** (C# GUI only): `RiskLimitsWidget.ImportRiskLimits` sends the
  existing `ControlRiskLimit` per file. No layout, wire or server change.
- **C65. 2026-12-30, one implied button on the ladder, and one to collapse the empty prices** (C# GUI only): `LadderWidget`, `WidgetContainer`. Replaces C60's two buttons.
- **C66. 2027-01-01, broken tick data is refused, not replayed** (C# backtests and the Databento converter only): `TickHistoryWriter`, `TickHistory`,
  `TickQueue`, the new `RecordedMarket` and `TickHistoryCheck`, and the simulator. No layout, wire or server change; tick files exist in C# only.
- **C67. 2027-01-02, the simulator fills each contract by its own match rule** (C# backtests only; live, CME matches): `MatchRules`, `MatchAllocator`, `TopOrder`,
  `MatchRuleState`, `MatchRuleQueueManager`, and `MarketByOrderBook.EnumerateOrders`, which only they use. No layout, wire or server change.
- **C68. 2027-01-02, a tick file's end is found from its end** (C# only, as tick files are): `TickHistory.Navigate` and `RestoreEnd`. The file format is unchanged.

---

## 9. Reverted / superseded (do not port these instructions)

- **R1. `cpp_alignment_report_2026-10-07.md` §4f, `DeallocateOrder` and `isCreateRejectedByClient`: REVERTED.** It was added
  for remote GUIs that ran their own `Client`; a remote Workspace now runs a `RemoteClient` (C2), so nothing refuses a
  Create on a client's behalf after it was sent. If it was ported, undo it:
  `Client::OnOrderRejected` is `if isTargetDone: target.OrderTargetStatus = Done` plus the unchanged `RiskLayer` line (C#
  now names the shared test `isSameOrder`; behaviour as at the baseline), and the deallocation is inline in the `Done`
  branch of `OnOrderState`, its only caller.
- **R2. The "client-side Create refusal matched by id alone, not id and seq" rule** in `Client::OnOrderRejected`
  (patch log 2026-10-08): reverted with R1. Every refusal again needs the same id **and** seq.
- **R3. `HasActiveOrders` / `IsOrderActive` as separate functions, and "`IsClientReady = !HasActiveOrders`, then
  `CancelAllOrders`"** (2026-10-07 drafts §3.1, §3.2): superseded by P6. `IsClientReady` is just `TryCloseOutOrders`; the
  name `CancelAllOrders` is gone.
- **R4. The client-side restart check**: `cpp_alignment.md` "A client refuses to start while a previous process's order is
  still Active", `cpp_alignment_report_2026-10-04.md` §4.6 step 1, and the "ctor-time startup check + 100 ms + Recover" item
  of `csharp_alignment_report_2026-10-05.md`: superseded by P5 + P11. Only `Recover` survives.
- **R5. `cpp_alignment_report_2026-10-04.md` §1.8 "TCP mirror"**: obsolete; `Provider/TCPServer.cs` is deleted (C12).
- **R6. Mirror mechanisms named in the 2026-10-07 drafts, all deleted or renamed** (none was ever for C++; listed so
  nobody ports them from an old draft): `ConnectionBroken` rejects sent by the Mirror (the enum value
  `OrderRejectedReason::ConnectionBroken = 30` stays, unused by the Mirror), `WriteRejectToGui`,
  `MirrorPacket.NewConnectionBrokenReject`, `ReconcileGui`, `CloseOutGui`, the per-GUI "forwarded" and readiness bits, the
  Local end's 1 s age check (with `MirrorMessageHeader.CopyTimestamp` / `CopyStopwatchTimestamp`,
  `MirrorHeartbeat.PublishTimestamp`), the 100 ms publish timer, `HasQueuedPackets` (now `IsPublishDue`).
  Renames: `MirrorPublisher` → `LocalMirror`, `MirrorSubscriber` → `RemoteMirror`, packet `GuiReply` →
  `AllocatedClientId`.
- **R7. 2026-10-07 drafts §5, "the Mirror reads the server's shared memory read-only; a C++ server needs nothing for it
  beyond what already exists"**: corrected. It still never writes the server's rows, but its stand-ins are ordinary clients
  of the C++ server and need the connect handshake (§10, L7).
- **R8. 2026-10-07 drafts §1.1, `RemoteDesk` described as "a live Remote Mirror … `ManualClient.Open` opens one on this
  answer"**: still true; it is now P1 and C2. Unchanged, listed only because the surrounding design changed.

---

## 10. Deploy in lockstep

- **L1. Connect handshake (P1, P2, P9, P10): the server and every client, C# and C++, in one deploy.** An old client takes
  the reply's `ClientId` as its own id. `OrderId.ClientId` keeps 6 bits, so a refusal becomes another client's slot
  (-1 → 63, -3 → 61, -6 → 58) and the old client carries on writing there. A new client against an old server behaves as
  today when accepted, and still hangs when it would be refused. "Every client" includes the client sockets a server
  process opens itself. In C# these are the trading server's own `.server` / `.audit` links to the C# Logging server, the
  `AlertManager` and strategy logging. The C# Logging server's `ServerSocket` now answers refusals too
  (`AlreadyConnected`, `Closing`, `NoClientIdAvailable`, `ServerError`).
- **L2. Restart admission (P5, P6 before P11).** The server's `IsClientReady` must be live no later than any client drops
  its own previous-orders check; otherwise a restarted client whose previous order is still working is admitted and counts
  its fills twice.
- **L3. Cancels on the execution channel (P8): clients first, or together.** Every client that reads its execution channel
  must ignore `OrderType::OrderTarget` (11) before the server starts writing one there. An old C# client throws
  `NotImplementedException("Unknown message type")` on its read thread.
- **L4. `InFlight` (P16): the C++ writer and the C# readers together.** Audit JSON writes enums by name; the C# Audit Trail
  silently skips lines it cannot parse.
- **L5. Shared-memory rows: no lockstep from this set** (the header is L9). No row layout changed. The new region `<server>/Latency` is
  created and written by C# only. The C# array-id shift (C3) matters only between the two C# Mirror ends, and the layout
  hash (C4) refuses a mismatch at startup.
- **L6. C#-only, for completeness:** both Mirror ends and the remote Workspaces deploy together (the server-header packet
  grew 4 bytes for the layout hash, the message and heartbeat packets shrank 8 bytes, and a remote Workspace's ring now
  carries only the admin channel).
- **L7. Remote desks need the handshake on the CME box.** Do not run the C# Local Mirror against a C++ server without P1,
  P2, P5 and P9 at least. A stand-in that such a server would refuse (its name already `Open`, still `Closing`, or an old
  order still working) waits forever in `Connect`, and the stand-in is started on the Local Mirror's only loop thread, so
  every remote desk freezes with it.
- **L8. Within the C++ change: P14 with or before P6.** This is not a cross-process lockstep, but `TryCloseOutOrders` reads
  the server's lock-edited `OrderState` rows through the seqlock, and those rows read `Empty` without the stamp (P6).
- **L9. `ServerHeader` grew to 177 bytes (P22): the C++ server and every C# process in one deploy.** The C# static check
  throws on any other size, and a 173-byte header posted by an old C++ server leaves the C# readers' last 4 bytes
  unwritten (or the reverse). Both Mirror ends deploy with it too: the server-header packet carries the whole header.
- **L10. Message efficiency (P24): the C++ server and the C# processes on the box together; the C# Logging no later.**
  C# clients read their row from `InstrumentHeader.ProductGroupId`: against an old C++ server those bytes are 0, so every
  instrument counts into row 0, and an empty `ProductGroupRoot` means no row was ever loaded for it. The shared
  `MessageEfficiency` row grew from 80 to 84 bytes (the header): both sides must agree on it, or each reads the other's
  counts 4 bytes off. An old C# Logging writes
  a type-18 record as an empty line and never appends the row. The new C# processes on the box (Mirror, Workspace) no
  longer append at all.
- **L11. Risk limits (P26, P27, P28): the C++ server and every C# process on the box together.** `RiskLimit` grew to 28 bytes and
  `WorkingRisk` to 24, both shared rows; `ControlRiskLimit` grew 8 bytes (`StrategyId`, `MaxFillsPerSession`); the region
  `RiskLimits` is now `ServerRiskLimits`, and `LocalRiskLimits` is new; the per-directory `WorkingRisks` regions are now
  `ServerWorkingRisks` and the new `LocalWorkingRisks`. Old C# strategies throw on the `RiskLimit` the
  server now sends on their execution channel. Before trading, set `MaxFillsPerSession` on every instrument (old lines
  load 0) and each strategy's limits (no file means Min in realtime). Both Mirror ends deploy with it (the layout hash
  changes).
- **L12. 256-byte names (P30): the C++ server, the C# Local Mirror on the box and every desk package together, at a week
  start with fresh shared memory.** The `SocketHeader` and `ServerHeader` sizes change, so the Mirror's layout hash
  changes and old and new ends refuse each other.
- **L13. The EMT tier (P32): the C++ server, every C# process on the box and every desk package together, with fresh
  shared memory and the rebuilt `MessageEfficiency` files copied to the box first.** The row grows to 92 bytes (the
  Mirror's layout hash changes), and a file still saying `"Tier0"` leaves the EMT off for that group.
- **L14. The 256-byte instrument row (P33): the C++ server, every C# process on the box and every desk package together,
  with fresh shared memory (remove the old `InstrumentHeaders` region under `/dev/shm`).** Every type-specific header
  field moves, so an old reader of a new row, or the reverse, misreads it; the Mirror's layout hash changes, so old and
  new ends refuse each other.
- **L15. Withdrawn (2026-10-22).** The Mirror's link hello was replaced the next day by the folder sync on the one row link
  (C24). Nothing in the C++ server changes. C#-only, as L6: both Mirror ends deploy together, since `GuiList` grew one byte
  and an old end would misread the GUI names after it.
- **L16. Position orders (P72): the C++ server, every C# process on the box and every desk package together.**
  - Every C# context maps the two new regions, which an old C++ server never creates.
  - A C# GUI's type-19 target reaches an old server's `ReadExecution` as an unknown type.
  - The Mirror's layout hash changes, so old and new ends refuse each other.
- **L17. The calendar (C38), C#-only: both Mirror ends and every desk package (the phone too) together, and
  `Calendar <ServerName>` started after the live server.**
  - The removed array and the five rings change the Mirror's layout hash, so old and new ends refuse each other.
  - `Calendar.exe` refuses to start before the server's process is alive, and exits with it. So it must be started again
    after every server start. Nothing on the box starts it yet: whatever starts the server and its C# Logging must start it
    next.
  - Without it the rings stay empty: the strategies and the widget show no calendar, and nothing else is affected.
- **L18. The price band in the header (P73): the C++ server, every C# process on the box and every desk package together,
  with fresh shared memory (remove the old `InstrumentHeaders` region under `/dev/shm`).**
  - Six header fields move 4 bytes, so an old reader of a new row, or the reverse, misreads the tick size, the fees and the
    status time.
  - **The Mirror's layout hash does NOT change.** It covers array element sizes and capacities, and the header is still 128
    bytes. So an old and a new end connect and silently misread each other: deploy them together.
  - The settlement moves with it: a new C# client throws on the old TickType 7, so the C++ server must send
    GenericTick/Settlement (P73) from the same deploy. Trading status messages keep their layout, but C# now reads their
    bytes 33–39, which must be zero.
  - `IsImpliedMatching` @67 was a reserved byte, so an old server leaves it false; nothing reads it yet.
  - C#-only, for completeness: the Databento migration rewrites every status file as `.GenericTick.Tick.zstd`. Until it lands,
    no backtest runs from the new C# code (decided 2026-12-09).
- **L19. Algo behaviours (P75): the C++ server, every C# process on the box and every desk package together.**
  - Every C# context maps the new `AlgoStates` region, which an old C++ server never creates or resets at allocation.
  - The Mirror's layout hash changes (one more array), so old and new ends refuse each other.
- **L20. Instrument rows in two halves (P83): the C++ server, every C# process on the box, Calendar.exe and every desk
  package together, with fresh shared memory (remove the old `InstrumentHeaders`, `MessageEfficiency` and calendar regions
  under `/dev/shm`).**
  - Every field of the row moves, so an old reader of a new row, or the reverse, misreads everything after the definition.
  - The Mirror's layout hash changes (the `MessageEfficiency` row grows to 96 bytes and the `TickBands` array is new), so old
    and new ends refuse each other.
  - Strategy code built on the library must rename: `InstrumentHeader256` is `InstrumentHeader`, `x.AsInstrumentHeader().Y`
    is `x.Definition.Y` or `x.State.Y`, `instrument.Header.TickSize` is `instrument.Header.State.TickSize`.
- **L21. AlgoState 128 bytes (P95): the C++ server, every C# process on the box and every desk package together, with the
  old `AlgoStates` region removed under `/dev/shm`.**
  - Each entry shrinks from 256 to 192 bytes and `Timestamp` and the reason sets move, so an old reader of a new region, or
    the reverse, misreads every row.
  - The Mirror's layout hash changes (the row size is in it), so old and new ends refuse each other.
- **L23. TickBandWidth in the instrument rows, and the renamed `TickSizeBands` array (P114, P115): the CME server, every strategy, Logging, the Calendar publisher, every GUI, desk, phone and Mirror together.** `InstrumentState` grew to 80 bytes and the types' own state moved to @208, while the row stays 256: a process built before reads `IsFrontMonth` from the band's bytes and nothing complains. No file changes.
- **L22. Position ids, order rows and product-group rings (P96, P97, P98): the CME server, every strategy, Logging, every GUI, desk, phone and Mirror
  together,** on a weekend, with nothing resting at CME (confirmed by a mass status) and every old shared-memory region removed. Order: stop
  everything; deploy; back up and append the open positions' last lines in the new form (P98); start the server; then the rest. Every table's
  layout changes, so the Mirror's layout hash refuses any end left behind. Going back means the old build on every end and the backed-up position files.

---

## 11. Verification

**C# evidence.** 2026-10-07 to 2026-10-09 (Windows, .NET 10): a scratchpad harness hosting a real `ServerSimulator`
(simulation clock) and spawning every client as a separate OS process; the server's state was read, and order rows
seeded, through shared memory. Scenarios 1, 2 (on a `Persistance = false` `ServerSocket`), 3 (seeded, and through the real
close path with the exchange's cancel fed through `Server::OnOrderState`: three restarts all admitted, no extra cancel),
4, 6, 12 passed; 5 skipped (Linux only). A negative control showed scenario 1's check catches the old bug (a process
running `Close` at exit on a live name ended that session within 10 ms). Scenario 3 failed before the "working" rule of
P6 item 1 and passed after it. 2026-10-12: a loopback smoke run of the remote-desk path against a simulation server
passed 14 of 16 checks; the two failures are by design (a reject does not reach a remote Workspace's screen; it reaches
Telegram from the CME box). Observed: a process that reconnects itself immediately is refused `AlreadyConnected` until a
server reader has seen its close message (answered, not hung).

**Scenarios for C++** (server and clients built with this report applied):

1. **Second process under a live name** → `AlreadyConnected`, thrown promptly. The live process keeps trading, its session
   is not closed, its orders untouched (P2, P9).
2. **Restart within the close window** → `Closing`, asked again every 100 ms, then connected (P2, P9).
3. **Restart while a previous order is still working** (its cancel rejected) → `NotReady`, the cancel re-sent and the
   target's `Seq` lifted by 1,000,000 again. Once the order's state row is `Done`, the next attempt connects, and the
   backlog is skipped: no fill counted twice (P5, P6, P11). Run it once with only C++ processes attached since the server
   created its regions, so no C# opener has stamped them. The attempt must still be `NotReady` after the drain (P6
   needs P14, L8).
4. **A client named after the server** (the reserved leaf) → `ReservedClientName`; the server keeps running. A clients file
   with such a name stops startup with `Server.LoadClients: <name> refused: ReservedClientName.` (P10).
5. **Linux: kill a client between the server's reply and its read**; the next connect under the name succeeds (P3).
6. **A throw in a `ClientClosed` handler** → logged and raised on `Exception`; dead-client detection and connects continue
   (P4).
7. **A request carrying another client's `ClientId`** → ignored; the name gets its own id (P2 step 1).
8. **Unread Create at a gone client.** Seed a target row `Active` + `Create` whose state row holds the slot's previous,
   `Done` order, then close the client. Before every execution CoreGroup thread has finished a pass, a reconnect is
   `NotReady` and the target stays `Active` + `Cancel`. After every execution CoreGroup thread has finished one pass, the
   next reconnect stamps the target `Done` and is accepted in that same attempt. Its cancel is still sent, and the server
   refuses it harmlessly because the state row is another order's (P6 item 2, P7). With the simulation clock paused the
   reconnect stays `NotReady` and the listen thread keeps answering.
9. **Torn idle target row.** Leave a target row's seq odd with its slot not working, close the client: the row is
   re-based to an even seq and stamped `Done`, and no cancel is enqueued (P6 item 3).
10. **The server's cancel is audited.** Kill a client with a working order: its server-to-client execution channel holds
    the injected `OrderTarget` cancel before the order's `Done`/`Canceled` (or the reject); a client reading that channel
    does not throw (P8).
11. **A refused connect never closes.** After scenario 1, the refused process's exit runs no close: the live session is
    still `Open` (P9).
12. **Constructor failure after `Connect`** (inject a throw after `Connect`, before the constructor ends) → the process can retry
    under the same name and connects; the server saw a close, not a stuck `Open` (P12).
13. **A client with all 64 slots working disposes**: its socket closes and the server cancels all 64 (P12).
14. **Stamp.** Open a region freshly created by the server, before any full `Write` to an order-state row the server then
    edits under the lock: a seqlock `TryRead` of that row returns `New`, not `Empty`; an unwritten row still reads `Empty`;
    a live row's `Sequence` is unchanged by a second opener (P14).
15. **Reader without latch.** A reader of a client-to-server ring reads `Closed` once at the close message, then the next
    session's first message after a reconnect under the same name (P15).
16. **`InFlight` in the audit.** A Create's first state, written to the audit by C++, reads `"OrderStateReason":"InFlight"`
    and parses in the C# Audit Trail (P16, L4).
17. **Remote-desk name.** A C# stand-in named `<strategy>_GUI0@<machine>` connects to the C++ server, trades, and is
    cancelled out on close like any client; its regions are named with `_` for `@` on both sides (P21, C1).
18. **Server process id.** A C# process reading the header of a running C++ server sees `ServerProcessId` equal to the
    server's pid. Kill the server with a C# Local Mirror attached: the Local Mirror exits within a pass and its remote shows
    "Connection broken" at once. Start a second server under a live one's name: it throws "already running as process
    <pid>". Kill the server while an algo still maps its regions and restart it: it throws "previous server … has exited";
    close the algo and it starts (P22, L9).
19. **Better-price delete.** On one side, set the best at 13230 and a level at 13190, then delete 13254: 13190 keeps its
    quantity and the call reports no change (false, delta 0). A fuzz that applies random updates, including such deletes,
    to a server book and forwards its deltas to a replica book ends with the two identical (P23).

---

## 12. Open items

- **Port this report in C++.** The C# Local Mirror must not run on the CME box until at least P1, P2, P5 and P9 are deployed
  there (L7).
- **Confirm on the C++ side** (C# relies on both, and does not know the C++ behaviour): the server rewrites
  `ServerHeader.Timestamp` every pass (a remote desk's clock); the server writes a fill's state and position rows before it
  sends the client the state message (the Local Mirror's publish trigger, C1).
- **Check the C++ `OrderDiscarded` set** has all eight reasons (P18).
- **Confirm on the C++ side** (C# processes already stamp the C++ server's regions whenever they open them): every row
  the C++ server writes is framed with the same `Magic` and `Length = sizeof(T)` (P14). Also confirm that no C++ region is
  already named `<server>/Latency` (C3).
- **Accepted, not capped:** each refused reconnect re-sends the cancels and lifts the target's `Seq` by 1,000,000 again
  (P5).
- **Measure first, then consider:** a server idle-loop prefetch of hot lines (would cut the Local Mirror's per-pass recall
  cost of about 330 ns per hot line, and the recall a writer pays when it comes round to a ring line the C# logging server
  read on the previous lap). The C# logging server now polls each ring once per 100 ms live instead of continuously
  (2026-10-13, C#-only, nothing to port), so the server pays that recall on at most one or two writes per ring per 100 ms
  instead of on nearly every message.
- **C#-only, for context:** Mirror links are not yet encrypted or authenticated (an `IPWhitelist` and a firewall rule
  only); a reject does not show on a remote Workspace's screen (it reaches Telegram from the CME box).
- **Not planned** (decided 2026-10-07): a workspace registering a strategy whose algo has not connected, or adding
  instruments to a strategy's book. Emergencies are covered by the server workspace, which trades any instrument at any time
  on the ServerStrategy (strategy 0).

---

## 13. 2026-11-12: the C++ side's seven currencies, carried in C#

Reply to the C++ patch log of 2026-11-12 and §21 of its `csharp_alignment_report_2026-10-12.md`. This section is an
acknowledgement, not an instruction: the change originates on the C++ side.

- **Ported in C#.** `Data/Currency.cs` has `GBP = 7`, `CHF = 8`, `CAD = 9`, `AUD = 10`, `NZD = 11`, `MXN = 12`,
  `ZAR = 13`, appended after `NOK` with nothing renumbered, and `Currencies.s_capacity` is 32. Both sides now agree on
  every name, every number and the capacity, so `<server>/ExchangeRates` is `double` x 32 (4096 bytes) at both ends.
- **Deploy.** The layout hash moves again, but the currency work of `ff74822` had not been deployed anywhere, so one
  release covers both changes rather than two. A server holding a 16-row `ExchangeRates` region needs it deleted while
  stopped; on the C# side only throwaway simulation servers have one.
- **Confirmed, as asked: a mixed-currency spread needs no rule in C# either.** A fill posts under its own leg's
  `InstrumentId`, and `Server.OnFill` reads the instrument for each fill in the batch and passes that leg's
  `UsdMultiplier` to both `PositionHeader.OnFill` calls (`Provider/Server.cs:742-745`). The position transfer does the
  same for its one instrument (`:388`). So NKD-NIY banks its USD leg in dollars and its JPY leg through the yen rate,
  and the spread's own tag 15 currency only has to be valid when the spread is allocated.
- **Confirmed: P47 and P48 need nothing further in C#.** Noted that the message-efficiency weighting stays C#-only and
  that the header writer setting `Currency` from the catalog is still open on the CME side, so NIY, MNI, TPY, ECF, CNH,
  ENK and ESK must not be allocated on a C++-fed server until it is.
- **A difference that is correct on both sides, not a divergence to fix.** `Currencies.FromString` throws in C# on a
  currency the enum does not name, where `CmeServer` keeps such a contract in the catalog and off the served channels
  (`CmeServer.hpp:661`). The C++ server reads one security-definition file for the whole exchange and cannot refuse it
  over one contract; C# only builds a header for an instrument somebody is allocating, where pricing it silently in the
  wrong currency is worse than refusing it. Leave both as they are.
- **The grains.** Still 100x on both sides, still a Databento import bug, still not to be "fixed" in C++.
  **Superseded 2026-12-04 by P57:** profit is valued by `PointValue`.
