//BEGIN_FILE HFT/Socket/Socket.cs
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net.Quic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using System.Threading;
using Tools;

namespace Socket;

public static class SocketChannel
{
    public const int ChannelLength = Tools.Memory.HugePageLength;   // every channel, admin and execution alike, is one hugepage
    public const int ChannelCount = 8;                               // channel index == CoreGroupId: 0 admin, 1..7 execution; a SocketHeader holds at most 8 per direction (Array8)
    public static readonly int Admin = 0;

    // The per-direction channel lengths of every ring on every server: one channel per possible CoreGroupId, whether the server has
    // that group or not. Why constant: a ring is mapped by its client, the server, Logging and the week's replay at different times,
    // and a layout computed from the server's groups was computed differently by each once a group was added mid-week (see Spec.md
    // "The ring's channel layout is constant"). Who reads which channel is decided by allocation, not by the layout.
    public static readonly int[] ChannelLengths = NewChannelLengths();

    private static int[] NewChannelLengths()
    {
        int[] channelLengths = new int[ChannelCount];
        Array.Fill(channelLengths, ChannelLength);
        return channelLengths;
    }

    // Broadcast ring of one product group's data on one exchange channel: one writer (the server's thread for that channel), many
    // readers (subscribed processes). Every instrument of the group shares it, spreads included, so a thousand of them cost one ring.
    // Named "{serverName}_{productGroupRoot}_{marketDataChannelId}_data"; Tools.Memory sanitizes the name (spaces/dashes are fine).
    // Its length holds over a second of the busiest group's worst recorded burst: a reader never notices being lapped (see Spec.md "One ring per product group").
    public static readonly int MarketDataRingLength = 8 * Tools.Memory.HugePageLength;

    public static string GetMarketDataRingName(string serverName, string productGroupRoot, int marketDataChannelId) => $"{serverName}_{productGroupRoot}_{marketDataChannelId}_data";
}

public static class SocketUtils
{
    public static string GetSocketName(string clientName, string serverName)
    {
        return $"Socket_{clientName}_{serverName}";
    }

    public static string GetChannelName(string socketName, int channelId, ChannelDirection direction)
    {
        return $"{socketName}_{direction}_Channel_{channelId}";
    }
}

[RegisterJson]
public enum ChannelDirection
{
    ClientToServer,
    ServerToClient,
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
public struct SocketHeader
{
    public String256 ServerName;
    public String256 ClientName;
    public Timestamp Timestamp;
    public int ClientId = -1;
    public int ClientProcessId;
    public int ClientToServerChannelCount;
    public int ServerToClientChannelCount;
    public Array8<int> ClientToServerLengths;
    public Array8<int> ServerToClientLengths;

    public SocketHeader(string serverName, string clientName, int[] clientToServerLengths, int[] serverToClientLengths, int clientProcessId)
    {
        ServerName = new String256(serverName);
        ClientName = new String256(clientName);
        Timestamp = Timestamp.UtcNow;
        ClientProcessId = clientProcessId;

        ClientToServerChannelCount = Math.Min(8, clientToServerLengths.Length);
        for (int i = 0; i < ClientToServerChannelCount; i++)
        {
            ClientToServerLengths[i] = clientToServerLengths[i];
        }

        ServerToClientChannelCount = Math.Min(8, serverToClientLengths.Length);
        for (int i = 0; i < ServerToClientChannelCount; i++)
        {
            ServerToClientLengths[i] = serverToClientLengths[i];
        }
    }

    public string Name => SocketUtils.GetSocketName(ClientName.ToString(), ServerName.ToString());

    public SharedMemory CreateOrOpenSharedMemory()
    {
        long length = 0;
        unsafe
        {
            for (int i = 0; i < ClientToServerChannelCount; i++)
            {
                length += ClientToServerLengths[i];
            }
            for (int i = 0; i < ServerToClientChannelCount; i++)
            {
                length += ServerToClientLengths[i];
            }
        }
        return SharedMemory.CreateOrOpen(Name, length);
    }

    public override string ToString() => Json.Serialize(this);
}

// Renumbered to insert Closing (Closed 3→4). This lives only in ServerSocket's per-client
// bookkeeping — it is never written to shared memory, so the renumber is not a wire change; keep
// both sides (C++/C#) identical anyway.
// Detached means: the socket exists and is writable, but no client process is attached.
// Closing means: a reader saw the client's close and REQUESTED it; only the listen thread performs
// transitions — see Spec.md "Socket close protocol".
//
//   Persistance = true                       Persistance = false
//   Disposed --connect--> Open               Disposed --connect--> Open
//   Open --close msg--> Closing              Open --close msg--> Closing
//   Open|Closing --listen--> Detached        Open|Closing --listen--> Closed
//   Detached --reconnect--> Open             Closed --1s--> Disposed
//
// Under Persistance, Closed and DisposeClient are never reached — so ClientDeallocated never fires
// and the logging server's audit tap is never torn down (which is the point: the tap must survive
// a client restart to catch the fills an iLink3 retransmit delivers while the client is away).
public enum ClientStatus : byte
{
    Disposed = 0,
    Detached = 1,
    Open = 2,
    Closing = 3,
    Closed = 4
}

// Why a connect was refused: the reply's SocketHeader.ClientId, which is the client's id when 0 or more.
public enum ConnectRefusal : int
{
    NoClientIdAvailable = -1,   // the allocators' existing "no id" return
    ServerError = -2,
    AlreadyConnected = -3,
    Closing = -4,               // the name's previous session is still closing: Connect asks again
    ReservedClientName = -5,
    NotReady = -6,              // the server's admission rule refused it for now (Server: orders a previous process left are still working)
    RemoteDesk = -7,            // a live Remote Mirror, not a server: only a RemoteClient attaches here (ManualClient.Open then opens one)
}

// The server's rule for whether a name no live process holds may connect now; false refuses it as NotReady.
public delegate bool IsClientReady(int clientId);

// A connect the server refused, with its reason.
public sealed class ConnectRefusedException(string message, ConnectRefusal connectRefusal) : InvalidOperationException(message)
{
    public ConnectRefusal ConnectRefusal { get; } = connectRefusal;
}

// Reads one ring. It keeps no "closed" state, deliberately: a close message in the ring ends the writer's session, not the
// ring, so TryRead returns Closed for that one message and reads on after it, where a reconnect under the same name writes
// its next session. Whoever owns a session decides what Closed means: the ServerSocket ends the client's session (its
// reads are gated on the client being Open), and Logging's audit tap records straight through, so the session after a
// reconnect is audited too (see Spec.md "A reader never latches closed").
public sealed class ReadOnlySocket : IDisposable
{
    public static readonly int BufferSize = 64 * 1024;
    public readonly string Name;

    private SharedMemoryView _view;
    private SharedMemory? _ownedMemory;
    private unsafe byte* _startPtr = null;
    private unsafe byte* _readPtr = null;
    private unsafe byte* _endPtr = null;
    private ulong _readSeq = 0;
    private byte[] _buffer = null!;
    private bool _isDisposed = false;

    public ReadOnlySocket(string name, SharedMemoryView view)
    {
        Name = name;
        _view = view;
        unsafe
        {
            _startPtr = _view.GetPtr();
            _readPtr = _startPtr;
            _endPtr = _startPtr + _view.Length;
        }
        _buffer = new byte[BufferSize];
    }

    /// <summary>
    /// Takes ownership of <paramref name="memory"/>: maps the whole region read-only and disposes the
    /// SharedMemory when this socket is disposed. Use this when the socket owns its backing region
    /// (e.g. a per-instrument broadcast ring); use the view ctor when the region is owned elsewhere.
    /// </summary>
    public ReadOnlySocket(string name, SharedMemory memory)
        : this(name, memory.GetView(0, memory.Length, Access.Read))
    {
        _ownedMemory = memory;
    }

    public bool IsDisposed { get { return _isDisposed; } }

    public int Length
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            unsafe { return (int)(_endPtr - _startPtr); }
        }
    }

    // Attaches to a ring already in use: park at the head rather than replay the backlog.
    // The backlog is deliberately discarded — the client's authoritative state was never in the
    // ring. Server.OnFill/OnOrderState write PositionHeader and OrderState straight into the
    // SharedArray, ungated by client status, so those stay current the whole time a client is
    // Detached; only the notification is gated. Replaying would double-count anything a strategy
    // accumulates from Fill callbacks.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Recover()
    {
        if (_isDisposed) throw new ObjectDisposedException(Name);
        unsafe
        {
            Protocol.SkipRing(ref _readPtr, _startPtr, _endPtr, ref _readSeq);
        }
    }

    // Closed for a close message (that one read only: see the class comment), otherwise the ring's status.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public unsafe ReadStatus TryRead(out ReadOnlySpan<byte> rdst)
    {
        if (_isDisposed) throw new ObjectDisposedException(Name);
        ReadStatus status = Protocol.TryReadFromRing(ref _readPtr, _startPtr, _endPtr, _buffer, out rdst, ref _readSeq);
        // Why: no latch: the close message ends the writer's session, not the ring; the next read continues after it
        return Socket.IsCloseMessage(rdst) ? ReadStatus.Closed : status;
    }

    // Closed for a close message (that one read only: see the class comment), otherwise the ring's status.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public unsafe ReadStatus TryRead<T>(ref T value) where T : unmanaged
    {
        if (_isDisposed) throw new ObjectDisposedException(Name);
        Span<byte> dst = MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref value, 1));
        ReadStatus status = Protocol.TryReadFromRing(ref _readPtr, _startPtr, _endPtr, dst, out ReadOnlySpan<byte> rdst, ref _readSeq);

        // Why: no latch: the close message ends the writer's session, not the ring; the next read continues after it
        if (Socket.IsCloseMessage(rdst))
        {
            value = default!;
            return ReadStatus.Closed;
        }

        if (status != ReadStatus.New)
        {
            return status;
        }

        if (rdst.Length != dst.Length)
        {
            throw new ArgumentException($"Payload length mismatch.");
        }

        return ReadStatus.New;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public unsafe ReadStatus GetReadStatus()
    {
        if (_isDisposed) throw new ObjectDisposedException(Name);
        return Protocol.GetReadStatusFromRing((Protocol.Header64*)_readPtr, _startPtr, _endPtr, _readSeq);
    }

    // Ends this ring for a writer whose process is gone: writes the close message it could not, over a record it left half-written,
    // so no reader waits on that record for ever. Only once the writer is dead: a ring has one writer (see Spec.md "Socket close protocol").
    public unsafe void CloseForDeadWriter()
    {
        if (_isDisposed) throw new ObjectDisposedException(Name);

        // Step 1: find the ring's head as a restarting writer does; the walk stops at a record left half-written
        byte* writePtr = _startPtr;
        ulong writeSeq = 0;
        Protocol.SkipRing(ref writePtr, _startPtr, _endPtr, ref writeSeq);

        // Step 2: write the close message there
        Protocol.WriteToRing(Socket.CloseMessage, ref writePtr, _startPtr, _endPtr, ref writeSeq);
    }

    public void Dispose()
    {
        unsafe
        {
            if (_isDisposed) return;
            _isDisposed = true;
            _view.Dispose();
            _ownedMemory?.Dispose();
            _startPtr = null;
            _readPtr = null;
            _endPtr = null;
            _buffer = Array.Empty<byte>();
        }
    }
}

public sealed class WriteOnlySocket : IDisposable
{
    public readonly string Name;

    private SharedMemoryView _view;
    private SharedMemory? _ownedMemory;
    private unsafe byte* _startPtr = null;
    private unsafe byte* _endPtr = null;
    private unsafe byte* _writePtr = null;
    private ulong _writeSeq = 0;
    private bool _isClosed = false;
    private bool _isDisposed = false;

    public WriteOnlySocket(string name, SharedMemoryView view)
    {
        Name = name;
        _view = view;
        unsafe
        {
            _startPtr = _view.GetPtr();
            _writePtr = _startPtr;
            _endPtr = _startPtr + _view.Length;
        }
    }

    /// <summary>
    /// Takes ownership of <paramref name="memory"/>: maps the whole region writable and disposes the
    /// SharedMemory when this socket is disposed. Use this when the socket owns its backing region
    /// (e.g. a per-instrument broadcast ring); use the view ctor when the region is owned elsewhere.
    /// </summary>
    public WriteOnlySocket(string name, SharedMemory memory)
        : this(name, memory.GetView(0, memory.Length, Access.Write))
    {
        _ownedMemory = memory;
    }

    public bool IsClosed { get { return _isClosed; } }
    public bool IsDisposed { get { return _isDisposed; } }

    public int Length
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            unsafe { return (int)(_endPtr - _startPtr); }
        }
    }

    // Attaches to a ring already in use: resume the existing sequence space. Restarting at 0 makes
    // everything this writer publishes read as stale to any reader parked higher — permanently.
    // Also clears the _isClosed latch: a latched writer emits close messages instead of payloads.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Recover()
    {
        if (_isDisposed) throw new ObjectDisposedException(Name);
        unsafe
        {
            Protocol.SkipRing(ref _writePtr, _startPtr, _endPtr, ref _writeSeq);
        }
        _isClosed = false;
    }

    public unsafe void Close()
    {
        if (_isDisposed) throw new ObjectDisposedException(Name);
        if (_isClosed) return;
        _isClosed = true;
        Protocol.WriteToRing(Socket.CloseMessage, ref _writePtr, _startPtr, _endPtr, ref _writeSeq);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public unsafe void Write(ReadOnlySpan<byte> src)
    {
        if (_isDisposed) throw new ObjectDisposedException(Name);
        if (_isClosed)
        {
            Protocol.WriteToRing(Socket.CloseMessage, ref _writePtr, _startPtr, _endPtr, ref _writeSeq);
            return;
        }
        Protocol.WriteToRing(src, ref _writePtr, _startPtr, _endPtr, ref _writeSeq);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public unsafe void Write<T>(in T value) where T : unmanaged
    {
        if (_isDisposed) throw new ObjectDisposedException(Name);
        if (_isClosed) return;
        Protocol.WriteToRing(in value, ref _writePtr, _startPtr, _endPtr, ref _writeSeq);
    }

    public void Dispose()
    {
        unsafe
        {
            if (_isDisposed) return;
            _isDisposed = true;
            _view.Dispose();
            _ownedMemory?.Dispose();
            _startPtr = null;
            _writePtr = null;
            _endPtr = null;
        }
    }
}

public sealed class Socket : IDisposable
{
    public const byte CloseMessageByte = 0;
    public static readonly byte[] CloseMessage = [CloseMessageByte];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsCloseMessage(ReadOnlySpan<byte> bytes) => bytes.Length == 1 && bytes[0] == CloseMessageByte;

    public readonly string Name;
    public readonly int ReadChannelCount;
    public readonly int WriteChannelCount;

    private readonly SharedMemory _sharedMemory;
    private readonly ReadOnlySocket[] _readOnlySockets;
    private readonly WriteOnlySocket[] _writeOnlySockets;
    private bool _isDisposed = false;
    private bool _isClosed = false;

    public Socket(string name, SharedMemory sharedMemory, SharedMemoryView[] writeViews, SharedMemoryView[] readViews)
    {
        Name = name;
        ReadChannelCount = readViews.Length;
        WriteChannelCount = writeViews.Length;
        _sharedMemory = sharedMemory;
        _writeOnlySockets = new WriteOnlySocket[writeViews.Length];
        _readOnlySockets = new ReadOnlySocket[readViews.Length];

        // Recover() each sub-socket rather than assuming a virgin region. Nothing clears shared
        // memory any more, so a socket may be attaching to a ring that is already in use — by a
        // previous incarnation of this process, or by the peer that never went away. Reset() cannot
        // serve as the synchronisation mechanism: it clears the region and *one* side's cursors,
        // but the other side's cursors live in another process and are unreachable.
        for (int i = 0; i < writeViews.Length; i++)
        {
            if (writeViews[i] != null)
            {
                _writeOnlySockets[i] = new WriteOnlySocket(SocketUtils.GetChannelName(Name, i, ChannelDirection.ServerToClient), writeViews[i]);
                _writeOnlySockets[i].Recover();
            }
        }
        for (int i = 0; i < readViews.Length; i++)
        {
            if (readViews[i] != null)
            {
                _readOnlySockets[i] = new ReadOnlySocket(SocketUtils.GetChannelName(Name, i, ChannelDirection.ClientToServer), readViews[i]);
                _readOnlySockets[i].Recover();
            }
        }
    }

    public bool IsDisposed { get { return _isDisposed; } }
    public bool IsClosed { get { return _isClosed; } }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int GetReadChannelLength(int channelId)
    {
        if (HasReader(channelId)) return _readOnlySockets[channelId].Length;
        return 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int GetWriteChannelLength(int channelId)
    {
        if (HasWriter(channelId)) return _writeOnlySockets[channelId].Length;
        return 0;
    }

    // Re-attach to a socket whose peer has restarted, keeping the ring. Same work the constructor
    // does: park every cursor at the head and drop the closed latch, so the dead incarnation's
    // close message cannot terminate the new one. Nothing clears a ring: its other end's cursors
    // live in another process, and an audit reader may still be walking it.
    public void Recover()
    {
        if (_isDisposed) throw new ObjectDisposedException(Name);
        _isClosed = false;

        foreach (WriteOnlySocket writer in _writeOnlySockets)
        {
            if (writer != null) writer.Recover();
        }
        foreach (ReadOnlySocket reader in _readOnlySockets)
        {
            if (reader != null) reader.Recover();
        }
    }

    public void Close()
    {
        if (_isDisposed) throw new ObjectDisposedException(Name);
        _isClosed = true;
        // Why: only the writers close: a close is a message to the other side; a reader keeps no closed state (see ReadOnlySocket)
        foreach (WriteOnlySocket writer in _writeOnlySockets) writer?.Close();
    }

    // Ends every ring this socket reads, for a peer whose process is gone (see ReadOnlySocket.CloseForDeadWriter).
    public void CloseForDeadPeer()
    {
        if (_isDisposed) throw new ObjectDisposedException(Name);
        foreach (ReadOnlySocket reader in _readOnlySockets) reader?.CloseForDeadWriter();
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        foreach (ReadOnlySocket reader in _readOnlySockets) reader?.Dispose();
        foreach (WriteOnlySocket writer in _writeOnlySockets) writer?.Dispose();
        _sharedMemory.Dispose();
    }

    public bool HasReader(int channelId) => channelId >= 0 && channelId < ReadChannelCount && _readOnlySockets[channelId] != null;
    public bool HasWriter(int channelId) => channelId >= 0 && channelId < WriteChannelCount && _writeOnlySockets[channelId] != null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write(int channelId, ReadOnlySpan<byte> bytes)
    {
        if (HasWriter(channelId)) _writeOnlySockets[channelId].Write(bytes);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write<T>(int channelId, in T value) where T : unmanaged
    {
        if (HasWriter(channelId)) _writeOnlySockets[channelId].Write(in value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadStatus TryRead(int channelId, out ReadOnlySpan<byte> bytes)
    {
        if (!HasReader(channelId))
        {
            bytes = default;
            return ReadStatus.Empty;
        }
        return _readOnlySockets[channelId].TryRead(out bytes);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadStatus TryRead<T>(int channelId, ref T value) where T : unmanaged
    {
        if (!HasReader(channelId)) return ReadStatus.Empty;
        return _readOnlySockets[channelId].TryRead(ref value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadStatus GetReadStatus(int channelId)
    {
        if (!HasReader(channelId)) return ReadStatus.Empty;
        return _readOnlySockets[channelId].GetReadStatus();
    }
}

public sealed class SocketListener : IDisposable
{
    public readonly SocketHeader SocketHeader;
    public readonly string ClientName;
    public readonly string ServerName;
    public readonly string Name;
    public readonly int ClientToServerChannelCount;
    public readonly int ServerToClientChannelCount;

    private readonly SharedMemory _sharedMemory;
    private readonly ReadOnlySocket[] _clientToServer;
    private readonly ReadOnlySocket[] _serverToClient;
    private bool _isDisposed = false;

    public SocketListener(SocketHeader header)
    {
        SocketHeader = header;
        ClientName = SocketHeader.ClientName.ToString();
        ServerName = SocketHeader.ServerName.ToString();
        Name = SocketHeader.Name;
        ClientToServerChannelCount = SocketHeader.ClientToServerChannelCount;
        ServerToClientChannelCount = SocketHeader.ServerToClientChannelCount;

        _sharedMemory = SocketHeader.CreateOrOpenSharedMemory();
        _clientToServer = new ReadOnlySocket[ClientToServerChannelCount];
        _serverToClient = new ReadOnlySocket[ServerToClientChannelCount];

        unsafe
        {
            int offset = 0;
            for (int i = 0; i < ClientToServerChannelCount; i++)
            {
                int len = SocketHeader.ClientToServerLengths[i];
                if (len > 0)
                {
                    _clientToServer[i] = new ReadOnlySocket(SocketUtils.GetChannelName(Name, i, ChannelDirection.ClientToServer), _sharedMemory.GetView(offset, len, Access.Read));
                    offset += len;
                }
            }
            for (int i = 0; i < ServerToClientChannelCount; i++)
            {
                int len = SocketHeader.ServerToClientLengths[i];
                if (len > 0)
                {
                    _serverToClient[i] = new ReadOnlySocket(SocketUtils.GetChannelName(Name, i, ChannelDirection.ServerToClient), _sharedMemory.GetView(offset, len, Access.Read));
                    offset += len;
                }
            }
        }
    }

    public bool IsDisposed { get { return _isDisposed; } }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        for (int i = 0; i < ClientToServerChannelCount; i++) _clientToServer[i]?.Dispose();
        for (int i = 0; i < ServerToClientChannelCount; i++) _serverToClient[i]?.Dispose();
        _sharedMemory.Dispose();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool HasClientToServerChannel(int channelId) => channelId >= 0 && channelId < ClientToServerChannelCount && _clientToServer[channelId] != null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool HasServerToClientChannel(int channelId) => channelId >= 0 && channelId < ServerToClientChannelCount && _serverToClient[channelId] != null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadStatus GetServerToClientReadStatus(int channelId) => HasServerToClientChannel(channelId) ? _serverToClient[channelId].GetReadStatus() : ReadStatus.Empty;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadStatus GetClientToServerReadStatus(int channelId) => HasClientToServerChannel(channelId) ? _clientToServer[channelId].GetReadStatus() : ReadStatus.Empty;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadStatus TryReadServerToClient(int channelId, out ReadOnlySpan<byte> bytes)
    {
        if (!HasServerToClientChannel(channelId))
        {
            bytes = default;
            return ReadStatus.Empty;
        }
        return _serverToClient[channelId].TryRead(out bytes);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadStatus TryReadClientToServer(int channelId, out ReadOnlySpan<byte> bytes)
    {
        if (!HasClientToServerChannel(channelId))
        {
            bytes = default;
            return ReadStatus.Empty;
        }
        return _clientToServer[channelId].TryRead(out bytes);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadStatus TryReadServerToClient<T>(int channelId, ref T value) where T : unmanaged
    {
        if (!HasServerToClientChannel(channelId)) return ReadStatus.Empty;
        return _serverToClient[channelId].TryRead(ref value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadStatus TryReadClientToServer<T>(int channelId, ref T value) where T : unmanaged
    {
        if (!HasClientToServerChannel(channelId)) return ReadStatus.Empty;
        return _clientToServer[channelId].TryRead(ref value);
    }
}

public sealed class ClientSocket : IDisposable
{
    public readonly string ClientName;
    public readonly string ServerName;
    public readonly string Name;
    public readonly int ClientToServerChannelCount;
    public readonly int ServerToClientChannelCount;

    private SocketHeader _socketHeader;
    private readonly Socket _socket;
    private readonly Application.ExitAction _closeOnExit;

    public ClientSocket(string clientName, string serverName, int[] clientToServerLengths, int[] serverToClientLengths)
    {
        ClientName = clientName;
        ServerName = serverName;
        Name = SocketUtils.GetSocketName(clientName, serverName);
        ClientToServerChannelCount = clientToServerLengths.Length;
        ServerToClientChannelCount = serverToClientLengths.Length;

        for (int i = 0; i < clientToServerLengths.Length; i++)
        {
            if (clientToServerLengths[i] > 0 && (clientToServerLengths[i] & 63) != 0)
            {
                throw new ArgumentException($"ClientSocket ClientToServer length {clientToServerLengths[i]} must be multiple of 64");
            }
        }
        for (int i = 0; i < serverToClientLengths.Length; i++)
        {
            if (serverToClientLengths[i] > 0 && (serverToClientLengths[i] & 63) != 0)
            {
                throw new ArgumentException($"ClientSocket ServerToClient length {serverToClientLengths[i]} must be multiple of 64");
            }
        }

        _socketHeader = new SocketHeader(serverName, clientName, clientToServerLengths, serverToClientLengths, Environment.ProcessId);

        if (ClientToServerChannelCount > 8 || ServerToClientChannelCount > 8)
        {
            throw new ArgumentException("Max 8 channels");
        }

        SharedMemory sharedMemory = _socketHeader.CreateOrOpenSharedMemory();

        SharedMemoryView[] clientToServer = new SharedMemoryView[ClientToServerChannelCount];
        SharedMemoryView[] serverToClient = new SharedMemoryView[ServerToClientChannelCount];

        int offset = 0;
        for (int i = 0; i < ClientToServerChannelCount; i++)
        {
            if (clientToServerLengths[i] > 0)
            {
                clientToServer[i] = sharedMemory.GetView(offset, clientToServerLengths[i], Access.Write);
                offset += clientToServerLengths[i];
            }
        }
        for (int i = 0; i < ServerToClientChannelCount; i++)
        {
            if (serverToClientLengths[i] > 0)
            {
                serverToClient[i] = sharedMemory.GetView(offset, serverToClientLengths[i], Access.Read);
                offset += serverToClientLengths[i];
            }
        }

        _socket = new Socket(Name, sharedMemory, clientToServer, serverToClient);
        _closeOnExit = Application.AddExitAction($"Close ClientSocket {Name}", Close);
    }

    public bool IsDisposed { get { return _socket == null || _socket.IsDisposed; } }
    public bool IsClosed { get { return _socket == null || _socket.IsClosed; } }

    // Asks the server for this client's id; returns it, or throws naming the server's refusal. Waits while no server listens.
    public int Connect()
    {
        // Step 1: a closed socket cannot connect
        if (_socket == null) throw new InvalidOperationException("No socket");
        if (IsClosed) throw new InvalidOperationException($"ClientSocket.Connect: {ClientName} is closed.");

        // Step 2: ask until the answer is final. Why: Closing settles within one listen pass (Persistance) or 1 s (without)
        using LetterBox<SocketHeader> clientBox = new LetterBox<SocketHeader>(ClientName, Access.Read);
        using LetterBox<SocketHeader> serverBox = new LetterBox<SocketHeader>(ServerName, Access.Write);
        int clientId = RequestClientId(clientBox, serverBox);
        while (clientId == (int)ConnectRefusal.Closing)
        {
            Thread.Sleep(100);
            clientId = RequestClientId(clientBox, serverBox);
        }

        // Step 3: refused: release without writing a close. Why: these rings may carry a live process's session under this name
        if (clientId < 0)
        {
            Dispose();
            throw new ConnectRefusedException($"ClientSocket.Connect: server {ServerName} refused {ClientName}: {(ConnectRefusal)clientId}.", (ConnectRefusal)clientId);
        }
        Console.WriteLine($"{ClientName}: Connected.");
        return clientId;
    }

    // Posts one request under a fresh timestamp; returns the ClientId of the reply to it.
    private int RequestClientId(LetterBox<SocketHeader> clientBox, LetterBox<SocketHeader> serverBox)
    {
        // Step 1: stamp and post; the timestamp tells this request's reply from an earlier one's
        _socketHeader.Timestamp = Timestamp.UtcNow;
        while (!serverBox.TryStore(in _socketHeader))
            Thread.Sleep(1);

        // Step 2: wait for the reply to this request: same name, timestamp and process
        Timestamp waitingSince = Timestamp.UtcNow;
        while (true)
        {
            if (clientBox.TryPeek(out SocketHeader reply) && reply.ClientName == _socketHeader.ClientName
                && reply.Timestamp == _socketHeader.Timestamp && reply.ClientProcessId == _socketHeader.ClientProcessId)
            {
                clientBox.TryEmpty(out _);
                return reply.ClientId;
            }
            Timestamp now = Timestamp.UtcNow;
            if ((now - waitingSince).TotalSeconds > 3)
            {
                waitingSince = now;
                Console.WriteLine($"{ClientName}: Waiting for server {ServerName}...");
            }
            Thread.Sleep(1);
        }
    }

    public void Close() => _socket?.Close();

    public void Dispose()
    {
        // Why: once released there is nothing to close at exit; the exit action would also throw on a disposed socket
        _closeOnExit.Cancel();
        _socket?.Dispose();
    }

    // Park every cursor at the head of the ring: whatever is queued is skipped.
    public void Recover()
    {
        _socket.Recover();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write(ReadOnlySpan<byte> src) => Write(0, src);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write<T>(in T value) where T : unmanaged => Write(0, in value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write(int channelId, ReadOnlySpan<byte> src) => _socket.Write(channelId, src);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write<T>(int channelId, in T value) where T : unmanaged => _socket.Write(channelId, in value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadStatus TryRead(out ReadOnlySpan<byte> rsrc) => TryRead(0, out rsrc);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadStatus TryRead<T>(ref T value) where T : unmanaged => TryRead(0, ref value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadStatus TryRead(int channelId, out ReadOnlySpan<byte> rsrc) => _socket.TryRead(channelId, out rsrc);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadStatus TryRead<T>(int channelId, ref T value) where T : unmanaged => _socket.TryRead(channelId, ref value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadStatus GetReadStatus(int channelId = 0) => _socket.GetReadStatus(channelId);
}

public delegate int ClientIdAllocator(in SocketHeader socketHeader);
public delegate SocketHeader ClientDeallocator(int clientId);

public delegate void ClientAllocated(in SocketHeader socketHeader);

public sealed class ServerSocket : IDisposable
{
    [StructLayout(LayoutKind.Sequential, Size = 64)]
    private struct ClientHeader()
    {
        // {status, epoch} in one word: readers request Open -> Closing with a CAS against the
        // snapshot they read the close under, so a reader that slept through a close+reconnect
        // cannot mark the NEW session Closing off the OLD session's evidence.
        public AtomicEnum<ClientStatus> Status = new(ClientStatus.Disposed);

        private long _closedTimestamp = Timestamp.MaxValue.NanosSinceEpoch;
        public Timestamp ClosedTimestamp
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => new Timestamp(Volatile.Read(ref _closedTimestamp));
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set => Volatile.Write(ref _closedTimestamp, value.NanosSinceEpoch);
        }
        public int ClientProcessId;
        public Socket? ClientSocket;
    }

    // Client sockets outlive their client process. Set from ServerHeader.Persistance before Listen().
    public bool Persistance = false;

    public readonly int Capacity;
    public readonly string ServerName;

    // ClientAllocated means "a socket was created for this client" and fires once per socket.
    // ClientOpened/ClientClosed fire on every attach/detach. Anything that needs a live socket must
    // hang off ClientOpened: at ClientAllocated time the socket exists but no process is attached to it yet.
    public event ClientAllocated? ClientAllocated;
    public event ClientAllocated? ClientDeallocated;
    public event Action<int>? ClientOpened;
    public event Action<int>? ClientClosed;
    public event Action<Exception>? Exception;
    public ClientIdAllocator AllocateClientId;
    public ClientDeallocator DeallocateClient;
    public IsClientReady? IsClientReady;


    private readonly LetterBox<SocketHeader> _letterBox;
    private SocketHeader[] _clientSocketHeaders;
    private readonly ClientHeader[] _clientHeaders;
    private Bitset64 _clientIds;  // replace with IBitset so it can handle any capacity
    private readonly Dictionary<int, bool> _isAliveByProcessId = new(64);   // PollPids' answers of one pass; listen thread only
    private Thread? _listenThread;
    private volatile bool _isRunning;

    public ServerSocket(string name, int capacity)
    {
        ServerName = name;
        Capacity = capacity;
        _letterBox = new LetterBox<SocketHeader>(ServerName, Access.Write);
        _clientSocketHeaders = new SocketHeader[capacity];
        _clientHeaders = new ClientHeader[Capacity];
        AllocateClientId = DefaultClientIdAllocator;
        DeallocateClient = DefaultClientDeallocator;

        for (int i = 0; i < Capacity; ++i)
        {
            _clientHeaders[i] = new ClientHeader();  // runs field initializers
        }
        Application.AddExitAction($"Close ServerSocket {ServerName}", Dispose);
    }

    // Only availalbe if the capacity is 64 or less, otherwise returns garbage.
    public Bitset64 ClientIds() => new Bitset64(_clientIds.AtomicLoad());

    public void Listen()
    {
        if (_isRunning) return;
        _isRunning = true;
        _listenThread = LowLatency.StartBackgroundThread($"{ServerName}.Listen()", () =>
        {
            while (_isRunning)
            {
                // Why: one bad request or event handler must not end this thread; it is what notices every dead client and cancels its orders
                try
                {
                    PollPids();
                    PollLetterBox();
                }
                catch (Exception exception)
                {
                    Console.WriteLine($"{ServerName}.Listen: {exception}");
                    Exception?.Invoke(exception);
                }
                Thread.Sleep(1);
            }
        });
    }

    private int DefaultClientIdAllocator(in SocketHeader socketHeader)
    {
        for(int i = 0; i < _clientSocketHeaders.Length; i++)
        {
            if (_clientSocketHeaders[i].ClientName == socketHeader.ClientName)
                return i;
        }

        if (_clientIds.IsFull)
            return -1;

        SocketHeader socketHeaderCopy = socketHeader;
        socketHeaderCopy.ClientId = _clientIds.LowestClear;
        _clientSocketHeaders[socketHeaderCopy.ClientId] = socketHeaderCopy;

        return socketHeaderCopy.ClientId;
    }
    private SocketHeader DefaultClientDeallocator(int clientId)
    {
        SocketHeader socketHeader = _clientSocketHeaders[clientId];
        _clientSocketHeaders[clientId] = default;
        return socketHeader;
    }

    private void DisposeClient(int clientId)
    {
        ref ClientHeader clientHeader = ref _clientHeaders[clientId];
        if (clientHeader.Status.State != ClientStatus.Disposed)
        {
            SocketHeader socketHeader = DeallocateClient(clientId);
            if (ClientDeallocated != null)
            {
                ClientDeallocated(in socketHeader);
            }

            Console.WriteLine($"{ServerName}: {socketHeader.ClientName.ToString()} Disconnected id {clientId}");

            clientHeader.Status.Store(ClientStatus.Disposed);
            clientHeader.ClientSocket?.Dispose();
            clientHeader.ClientSocket = null;
        }
    }

    // Rebuilds a persisted client's socket at startup without a connecting process: it comes up
    // Detached, so the server can already write into its ring and the audit tap can already read.
    public void CreateDetatchedClient(in SocketHeader socketHeader)
    {
        if (!Persistance)
            throw new InvalidOperationException($"{GetType().Name}.CreateDetatchedClient: Persistance is disabled.");

        if (socketHeader.ClientId < 0 || socketHeader.ClientId >= Capacity)
            throw new ArgumentOutOfRangeException(nameof(socketHeader), $"{GetType().Name}.CreateDetatchedClient: invalid clientId {socketHeader.ClientId}.");

        CreateClient(in socketHeader);
        _clientHeaders[socketHeader.ClientId].Status.Store(ClientStatus.Detached);
    }

    private void CreateClient(in SocketHeader socketHeader)
    {
        int clientId = socketHeader.ClientId;
        string socketName = socketHeader.Name;
        SharedMemory sharedMemory = socketHeader.CreateOrOpenSharedMemory();

        SharedMemoryView[] clientToServer = new SharedMemoryView[socketHeader.ClientToServerChannelCount];
        SharedMemoryView[] serverToClient = new SharedMemoryView[socketHeader.ServerToClientChannelCount];

        int offset = 0;
        for (int i = 0; i < socketHeader.ClientToServerChannelCount; i++)
        {
            int len = socketHeader.ClientToServerLengths[i];
            if (len > 0)
            {
                clientToServer[i] = sharedMemory.GetView(offset, len, Access.Read);
            }
            offset += len;
        }
        for (int i = 0; i < socketHeader.ServerToClientChannelCount; i++)
        {
            int len = socketHeader.ServerToClientLengths[i];
            if (len > 0)
            {
                serverToClient[i] = sharedMemory.GetView(offset, len, Access.Write);
            }
            offset += len;
        }

        ref ClientHeader clientHeader = ref _clientHeaders[clientId];
        clientHeader.ClientSocket = new Socket(socketName, sharedMemory, serverToClient, clientToServer);
    }

    private void OpenClient(in SocketHeader socketHeader)
    {
        int clientId = socketHeader.ClientId;
        ref ClientHeader clientHeader = ref _clientHeaders[clientId];

        // A reconnect re-enters here from Detached holding the PREVIOUS incarnation's cursors and
        // closed latch: the client wrote a close message into the ring on its way out, and that
        // byte outlives it. Unhandled, the server either reads it again and tears the new session
        // down, or — if it already consumed it — short-circuits every read on the latch and can
        // never accept this client again. The client side gets this for free by building a fresh
        // Socket, whose constructor recovers; the server reuses the object, so it must ask.
        clientHeader.ClientSocket?.Recover();

        clientHeader.ClosedTimestamp = Timestamp.MaxValue;
        clientHeader.ClientProcessId = socketHeader.ClientProcessId;

        ReplyToClient(in socketHeader);

        clientHeader.Status.Store(ClientStatus.Open);
        _clientIds.AtomicSet(clientId);

        ClientOpened?.Invoke(clientId);

        Console.WriteLine($"{ServerName}: {socketHeader.ClientName.ToString()} Connected id {clientId}");

    }

    private void CloseClient(int clientId)
    {
        _clientIds.AtomicClear(clientId);
        ref ClientHeader clientHeader = ref _clientHeaders[clientId];
        // Why: a dead process cannot end its own rings; ending them here completes a record it left half-written (see Spec.md)
        if (!ProcessId.IsAlive(clientHeader.ClientProcessId))
            clientHeader.ClientSocket?.CloseForDeadPeer();
        if (Persistance)
        {
            // Socket outlives the client process: the server keeps writing into its ring, so fills
            // the exchange retransmits while the client is away still land somewhere, and the audit
            // tap on the same region still sees them.
            clientHeader.Status.Store(ClientStatus.Detached);
        }
        else
        {
            clientHeader.ClosedTimestamp = Timestamp.UtcNow;
            clientHeader.Status.Store(ClientStatus.Closed);
        }
        ClientClosed?.Invoke(clientId);

        Console.WriteLine($"{ServerName}: Closed id {clientId}");

    }

    // Takes one connect request and answers it exactly once: the client's id, or a negative ConnectRefusal.
    private void PollLetterBox()
    {
        // Step 1: read the request, left posted until it is answered. Why: a listener that dies deciding leaves it for the next one (see Spec.md)
        if (!_letterBox.TryPeek(out SocketHeader socketHeader))
            return;
        string clientName = socketHeader.ClientName.ToString();
        Console.WriteLine($"{GetType().Name}::{ServerName}: Received connection request from {clientName}");

        // Step 2: decide. Why: a throw used to end the listen thread and leave the client waiting forever; it is answered too
        try
        {
            DecideConnect(ref socketHeader);
        }
        catch (Exception exception)
        {
            Console.WriteLine($"{GetType().Name}::{ServerName}: Client {clientName} connect failed: {exception.Message}");
            Exception?.Invoke(exception);
            socketHeader.ClientId = (int)ConnectRefusal.ServerError;
        }

        // Step 3: emptied first, so no request is answered twice; a refused client is told why, an accepted one is attached and OpenClient sends its id
        _letterBox.TryEmpty(out _);
        if (socketHeader.ClientId < 0)
        {
            Console.WriteLine($"{GetType().Name}::{ServerName}: Client {clientName} refused: {(ConnectRefusal)socketHeader.ClientId}.");
            ReplyToClient(in socketHeader);
            return;
        }
        OpenClient(in socketHeader);
    }

    // Sets ClientId to the client's id, building its socket on its first attach, or to a negative ConnectRefusal.
    private void DecideConnect(ref SocketHeader socketHeader)
    {
        // Step 1: the name's id. Why: a request never chooses its own id; one that did could take another client's slot
        socketHeader.ClientId = -1;
        socketHeader.ClientId = AllocateClientId(in socketHeader);
        if (socketHeader.ClientId < 0)
            return;

        // Step 2: one process per name. Why: a close is finished on this thread (PollPids); opening now would swallow it
        ClientStatus status = _clientHeaders[socketHeader.ClientId].Status.State;
        if (status == ClientStatus.Open)
        {
            socketHeader.ClientId = (int)ConnectRefusal.AlreadyConnected;
            return;
        }
        if (status == ClientStatus.Closing || status == ClientStatus.Closed)
        {
            socketHeader.ClientId = (int)ConnectRefusal.Closing;
            return;
        }

        // Step 3: no live process holds the name; the server may still refuse it for now
        if (IsClientReady != null && !IsClientReady(socketHeader.ClientId))
        {
            socketHeader.ClientId = (int)ConnectRefusal.NotReady;
            return;
        }

        // Step 4: a first attach builds the socket, then announces it, as LoadClients does; a Detached client keeps its ring and read cursors
        if (status == ClientStatus.Disposed)
        {
            CreateClient(in socketHeader);
            ClientAllocated?.Invoke(in socketHeader);
        }
    }

    // Stores a reply in the client's letterbox, where Connect matches it to its request.
    private static void ReplyToClient(in SocketHeader socketHeader)
    {
        using LetterBox<SocketHeader> clientBox = new LetterBox<SocketHeader>(socketHeader.ClientName.ToString(), Access.Write);
        while (!clientBox.TryStore(in socketHeader))
        {
            // Why: a client that died before reading its reply leaves it behind (Linux keeps the region), and this loop would spin
            // forever; only this thread stores here, so the box holds that reply or nothing
            if (clientBox.TryPeek(out SocketHeader leftoverReply) && !ProcessId.IsAlive(leftoverReply.ClientProcessId))
                clientBox.TryEmpty(out _);
            Thread.Sleep(1);
        }
    }

    private void PollPids()
    {
        Timestamp now = Timestamp.UtcNow;
        _isAliveByProcessId.Clear();   // Why: each process is asked about once a pass, a system call, however its clients are spread; Clear keeps its memory
        for (int clientId = 0; clientId < Capacity; ++clientId)
        {
            ref ClientHeader clientHeader = ref _clientHeaders[clientId];
            ClientStatus status = clientHeader.Status.State;

            // The listen thread owns every transition; readers only request Closing.
            if (status == ClientStatus.Closing)
            {
                CloseClient(clientId);
            }
            else if (status == ClientStatus.Open)
            {
                int processId = clientHeader.ClientProcessId;
                if (!_isAliveByProcessId.TryGetValue(processId, out bool isAlive))
                {
                    isAlive = ProcessId.IsAlive(processId);
                    _isAliveByProcessId.Add(processId, isAlive);
                }
                if (!isAlive)
                {
                    CloseClient(clientId);
                }
            }
            else if (status == ClientStatus.Closed)
            {
                if ((now - clientHeader.ClosedTimestamp).TotalSeconds > 1)
                {
                    DisposeClient(clientId);
                }
            }
        }
    }

    public void Stop()
    {
        if (_isRunning)
        {
            _isRunning = false;
            _listenThread?.Join(500);
        }
    }

    public void Dispose()
    {
        Stop();
        for (int clientId = 0; clientId < Capacity; ++clientId)
        {
            DisposeClient(clientId);
        }
        _letterBox.Dispose();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadStatus GetReadStatus(int clientId, int channelId)
    {
        if (clientId < 0 || clientId >= Capacity) return ReadStatus.Empty;
        ref ClientHeader client = ref _clientHeaders[clientId];

        // The snapshot the close is read under is the snapshot the CAS must use: a fresh Load()
        // at the transition would adopt a newer epoch and let stale evidence close a new session.
        AtomicEnum<ClientStatus>.Snapshot snapshot = client.Status.Load();
        if (snapshot.State != ClientStatus.Open) return ReadStatus.Closed;

        try
        {
            Socket clientSocket = client.ClientSocket!;
            if (clientSocket != null && clientSocket.HasReader(channelId))
            {
                ReadStatus result = clientSocket.GetReadStatus(channelId);
                if (result == ReadStatus.Closed)
                {
                    client.Status.TryTransition(snapshot, ClientStatus.Closing);
                }
                return result;
            }
        }
        catch(Exception exception)
        {
            Exception?.Invoke(exception);
        }
        return ReadStatus.Empty;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadStatus TryRead(int clientId, int channelId, out ReadOnlySpan<byte> rdst)
    {
        rdst = default;
        if (clientId < 0 || clientId >= Capacity) return ReadStatus.Empty;

        ref ClientHeader clientHeader = ref _clientHeaders[clientId];
        Socket clientSocket = clientHeader.ClientSocket!;

        // Same snapshot discipline as GetReadStatus; TryTransition replaces the old
        // recheck-then-store, which two threads could interleave into a double close.
        AtomicEnum<ClientStatus>.Snapshot snapshot = clientHeader.Status.Load();
        if (snapshot.State != ClientStatus.Open || clientSocket == null) return ReadStatus.Closed;

        try
        {
            if (!clientSocket.HasReader(channelId)) return ReadStatus.Empty;

            ReadStatus result = clientSocket.TryRead(channelId, out rdst);
            if (result == ReadStatus.Closed)
            {
                clientHeader.Status.TryTransition(snapshot, ClientStatus.Closing);
            }
            return result;
        }
        catch (Exception ex)
        {
            Exception?.Invoke(ex);
        }
        return ReadStatus.Empty;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadStatus TryRead(int clientId, out ReadOnlySpan<byte> rdst) => TryRead(clientId, 0, out rdst);

    // TryRead without the status check, for a reader that records everything written (Logging); a close message read while the client is
    // Open still requests the close. The caller stops reading before the ring is unmapped (see Spec.md "Socket close protocol").
    public ReadStatus TryReadToEnd(int clientId, int channelId, out ReadOnlySpan<byte> rdst)
    {
        rdst = default;
        ref ClientHeader clientHeader = ref _clientHeaders[clientId];
        AtomicEnum<ClientStatus>.Snapshot snapshot = clientHeader.Status.Load();
        Socket? clientSocket = clientHeader.ClientSocket;
        if (clientSocket == null) return ReadStatus.Closed;

        ReadStatus result = clientSocket.TryRead(channelId, out rdst);
        if (result == ReadStatus.Closed && snapshot.State == ClientStatus.Open)
            clientHeader.Status.TryTransition(snapshot, ClientStatus.Closing);
        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write<T>(int clientId, int channelId, in T value) where T : unmanaged
    {
        if (clientId < 0 || clientId >= Capacity) return;
        ref ClientHeader client = ref _clientHeaders[clientId];

        // Detached is writable: this is the change that lets the server buffer fills for a client
        // whose process is gone. Reads stay Open-only — nothing writes to a detached client's
        // inbound ring, and refusing to act on a dead client's last unread order target is
        // deliberate (TryCloseOutOrders is about to cancel it anyway).
        // Persistance keeps the ≤1ms Closing window writable too — a fill landing there must not
        // vanish from the very ring persistence exists to preserve (Spec.md "Socket close protocol").
        ClientStatus status = client.Status.State;
        bool canWrite = status == ClientStatus.Open || status == ClientStatus.Detached || (Persistance && status == ClientStatus.Closing);
        if (!canWrite) return;
        Socket clientSocket = client.ClientSocket!;

        try
        {
            if (clientSocket != null && clientSocket.HasWriter(channelId))
            {
                clientSocket.Write(channelId, in value);
            }
        }
        catch (Exception ex)
        {
            Exception?.Invoke(ex);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write(int clientId, int channelId, ReadOnlySpan<byte> src)
    {
        if (clientId < 0 || clientId >= Capacity) return;
        ref ClientHeader client = ref _clientHeaders[clientId];

        ClientStatus status = client.Status.State;
        bool canWrite = status == ClientStatus.Open || status == ClientStatus.Detached || (Persistance && status == ClientStatus.Closing);
        if (!canWrite) return;
        Socket clientSocket = client.ClientSocket!;

        try
        {
            if (clientSocket != null && clientSocket.HasWriter(channelId))
            {
                clientSocket.Write(channelId, src);
            }
        }
        catch (Exception ex)
        {
            Exception?.Invoke(ex);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write<T>(int clientId, in T value) where T : unmanaged => Write(clientId, 0, in value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write(int clientId, ReadOnlySpan<byte> src) => Write(clientId, 0, src);
}
//END_FILE HFT/Socket/Socket.cs