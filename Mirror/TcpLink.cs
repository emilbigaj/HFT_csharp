using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using Provider;
using Tools;

namespace Mirror;

/// One TCP connection carrying length-prefixed packets, zlib-compressed each way, the same whichever end dialled. A reader thread queues every
/// received packet, so TryRead never blocks; a writer thread sends what Write queues, so a slow peer never blocks the
/// owner. A failed read or write, 10 s of silence, or a send queue that overflows marks it disconnected for good, and
/// the connector makes a new one. Cold path: allocates per packet, in a process that holds no hot path.
public sealed class TcpLink : IDisposable
{
    private static readonly int s_silenceTimeoutMilliseconds = (int)RemoteClient.s_silenceTimeout.TotalMilliseconds;  // Why: both ends send at least once a second; 10 s rides out a Wi-Fi blip
    private const int s_maximumPacketLength = 1 << 20;
    private const int s_maximumQueuedPackets = 1 << 20;       // Why: a peer that cannot keep up is dropped, and re-snapshots on its next link

    private readonly TcpClient _tcpClient;
    private readonly NetworkStream _networkStream;
    private readonly ConcurrentQueue<byte[]> _receivedPackets = new();
    private readonly BlockingCollection<byte[]> _sendPackets = new(s_maximumQueuedPackets);
    private readonly ConcurrentQueue<byte[]> _priorityPackets = new();   // sent before whatever is already queued: timing probes, which carry no state
    private static readonly byte[] s_priorityWakeUp = [];                // queued on _sendPackets so a writer waiting on it wakes for a priority packet
    private volatile bool _isConnected = true;

    public string RemoteEndPoint { get; }
    public bool IsConnected => _isConnected;

    public TcpLink(TcpClient tcpClient)
    {
        _tcpClient = tcpClient;
        // Why: the link owns the socket from here, so a throw below must close it, not leak it
        try
        {
            // Step 1: a read that waits 10 s means the peer is gone. Why no send timeout: a write that blocks is a peer reading
            // slowly, not a dead one, and a first snapshot over a mobile link takes longer than 10 s; the reader fails a silent
            // peer within the timeout anyway, and the Dispose that follows throws the writer out of its blocked Write
            tcpClient.NoDelay = true;
            tcpClient.ReceiveTimeout = s_silenceTimeoutMilliseconds;
            _networkStream = tcpClient.GetStream();
            RemoteEndPoint = tcpClient.Client.RemoteEndPoint?.ToString() ?? "";

            // Step 2: one thread each way
            LowLatency.StartBackgroundThread($"TcpLink.Read({RemoteEndPoint})", ReadPackets);
            LowLatency.StartBackgroundThread($"TcpLink.Write({RemoteEndPoint})", WritePackets);
        }
        catch
        {
            tcpClient.Dispose();
            throw;
        }
    }

    /// Returns the next received packet, the caller's to read or modify; false when none is waiting.
    public bool TryRead(out Span<byte> packet)
    {
        bool isRead = _receivedPackets.TryDequeue(out byte[]? receivedPacket);
        packet = receivedPacket;
        return isRead;
    }

    /// Queues one packet for the writer thread; it is copied, so the caller may reuse its buffer. Dropped once disconnected.
    public void Write(ReadOnlySpan<byte> packet)
    {
        if (_isConnected && !_sendPackets.TryAdd(packet.ToArray()))
            Disconnect("send queue full");
    }

    /// Queues one packet ahead of everything already waiting, and flushes it. Only for a packet whose meaning does not depend on
    /// where it sits in the stream (a Pong): rows, their heartbeat and a GUI's id are read in order and must keep it.
    public void WritePriority(ReadOnlySpan<byte> packet)
    {
        if (!_isConnected)
            return;
        _priorityPackets.Enqueue(packet.ToArray());
        if (!_sendPackets.TryAdd(s_priorityWakeUp))
            Disconnect("send queue full");
    }

    public void Dispose()
    {
        Disconnect("disposed");
        _sendPackets.CompleteAdding();
        _networkStream.Dispose();
        _tcpClient.Dispose();
    }

    // Reader thread: [int32 length][packet] frames until the connection fails or falls silent.
    private void ReadPackets()
    {
        try
        {
            using ZLibStream decompressedStream = new(_networkStream, CompressionMode.Decompress, leaveOpen: true);
            Span<byte> packetLength = stackalloc byte[sizeof(int)];
            while (_isConnected)
            {
                // Step 1: the length prefix
                decompressedStream.ReadExactly(packetLength);
                int length = BinaryPrimitives.ReadInt32LittleEndian(packetLength);
                if (length <= 0 || length > s_maximumPacketLength)
                    throw new InvalidDataException($"TcpLink.ReadPackets: packet length {length}");

                // Step 2: the packet, for the owner's thread
                byte[] packet = new byte[length];
                decompressedStream.ReadExactly(packet);
                _receivedPackets.Enqueue(packet);
            }
        }
        catch (Exception exception)
        {
            Disconnect(exception.Message);
        }
    }

    // Writer thread: priority packets first and at once, then the queued stream, flushing whenever the queue runs empty so a
    // pass goes out in few segments.
    private void WritePackets()
    {
        try
        {
            // Why compressed: a first snapshot is mostly empty rows, 22x smaller (51 MB of instruments in 2.4 MB); a flush still sends at once (see Spec.md "Remote workspaces")
            using ZLibStream compressedStream = new(_networkStream, CompressionLevel.Fastest, leaveOpen: true);
            BufferedStream bufferedStream = new(compressedStream, 64 * 1024);
            Span<byte> packetLength = stackalloc byte[sizeof(int)];
            foreach (byte[] packet in _sendPackets.GetConsumingEnumerable())
            {
                // Step 1: anything queued ahead of the stream, flushed on its own. Why flushed: a probe held in the buffer behind
                // a snapshot's rows would time the buffer, not the link, which is what it is there to measure
                bool isPriorityWaiting = !_priorityPackets.IsEmpty;
                while (_priorityPackets.TryDequeue(out byte[]? priorityPacket))
                    WritePacket(bufferedStream, priorityPacket, packetLength);
                if (isPriorityWaiting)
                    bufferedStream.Flush();

                // Step 2: the stream itself; a zero-length packet is only the wake-up a priority packet queued
                if (packet.Length > 0)
                    WritePacket(bufferedStream, packet, packetLength);
                if (_sendPackets.Count == 0)
                    bufferedStream.Flush();
            }
        }
        catch (Exception exception)
        {
            Disconnect(exception.Message);
        }
    }

    // One framed packet into the buffer: [int32 length][packet].
    private static void WritePacket(BufferedStream bufferedStream, byte[] packet, Span<byte> packetLength)
    {
        BinaryPrimitives.WriteInt32LittleEndian(packetLength, packet.Length);
        bufferedStream.Write(packetLength);
        bufferedStream.Write(packet);
    }

    private void Disconnect(string reason)
    {
        if (_isConnected)
            MirrorConsole.WriteLine($"TcpLink {RemoteEndPoint}: disconnected ({reason})");
        _isConnected = false;
    }
}

/// Makes TcpLinks in whichever directions it is given: listens on listenPort for a peer in ipWhitelist that dials in, and
/// dials each of connectAddresses every second until it has a live link to it. New links queue for the owner's thread.
/// Cold path: one listen thread and one dial thread.
public sealed class TcpLinkConnector(int listenPort, string[] ipWhitelist, string[] connectAddresses)
{
    private const int s_dialIntervalMilliseconds = 1_000;
    private const int s_connectTimeoutMilliseconds = 2_000;

    private readonly ConcurrentQueue<TcpLink> _newTcpLinks = new();

    /// Starts the listen thread when a port is configured, and the dial thread when addresses are.
    public void Start()
    {
        if (listenPort > 0)
            LowLatency.StartBackgroundThread($"TcpLinkConnector.Listen({listenPort})", AcceptTcpLinks);
        if (connectAddresses.Length > 0)
            LowLatency.StartBackgroundThread("TcpLinkConnector.Dial", DialTcpLinks);
    }

    /// Hands the owner a link that connected since the last call.
    public bool TryTakeNewLink([MaybeNullWhen(false)] out TcpLink tcpLink) => _newTcpLinks.TryDequeue(out tcpLink);

    // Listen thread: accepts connections from IPWhitelist for as long as the process runs, closes any other at once;
    // a failure is logged, never fatal.
    private void AcceptTcpLinks()
    {
        IPNetwork[] ipNetworks = Array.ConvertAll(ipWhitelist, entry => MirrorConfig.TryParseIPNetwork(entry, out IPNetwork ipNetwork) ? ipNetwork : throw new InvalidDataException($"TcpLinkConnector: IPWhitelist entry {entry} is no address or range"));
        TcpListener tcpListener = new(IPAddress.Any, listenPort);
        tcpListener.Start();
        while (true)
        {
            try
            {
                TcpClient tcpClient = tcpListener.AcceptTcpClient();
                IPAddress peerAddress = ((IPEndPoint)tcpClient.Client.RemoteEndPoint!).Address;
                if (!Array.Exists(ipNetworks, ipNetwork => ipNetwork.Contains(peerAddress)))
                {
                    MirrorConsole.WriteLine($"TcpLinkConnector: refused {peerAddress}, not in IPWhitelist");
                    tcpClient.Dispose();
                    continue;
                }
                _newTcpLinks.Enqueue(new TcpLink(tcpClient));
            }
            catch (Exception exception)
            {
                MirrorConsole.WriteLine($"TcpLinkConnector: accept failed ({exception.Message})");
            }
        }
    }

    // Dial thread: every second with no live link, dials the addresses in order and keeps the first that answers; the rest are
    // fallbacks (a phone: the relay desk, then the box). The link is kept until it dies, then the order starts again. Why no
    // switch back when a preferred address recovers: a new link replaces the live one, and the server cancels every remote order.
    private void DialTcpLinks()
    {
        TcpLink? _dialedTcpLink = null;
        bool[] _isFailureLogged = new bool[connectAddresses.Length];
        while (true)
        {
            for (int addressIndex = 0; addressIndex < connectAddresses.Length && _dialedTcpLink is not { IsConnected: true }; addressIndex++)
            {
                string connectAddress = connectAddresses[addressIndex];
                try
                {
                    _dialedTcpLink = DialTcpLink(connectAddress);
                    _isFailureLogged[addressIndex] = false;
                }
                catch (Exception exception)
                {
                    if (!_isFailureLogged[addressIndex])
                        MirrorConsole.WriteLine($"TcpLinkConnector: {connectAddress} unreachable ({exception.Message}); retrying every second");
                    _isFailureLogged[addressIndex] = true;
                }
            }
            Thread.Sleep(s_dialIntervalMilliseconds);
        }
    }

    // Connects to "host:port" and queues the link; throws when the peer is down, giving up after 2 s so one dead address cannot hold up the others.
    private TcpLink DialTcpLink(string connectAddress)
    {
        TcpClient tcpClient = new();
        try
        {
            int portSeparatorIndex = connectAddress.LastIndexOf(':');
            // Why a cancelled connect, not an abandoned one: an abandoned task faults unobserved, and the AlertManager would alert each one
            using CancellationTokenSource connectTimeout = new(s_connectTimeoutMilliseconds);
            tcpClient.ConnectAsync(connectAddress[..portSeparatorIndex], int.Parse(connectAddress[(portSeparatorIndex + 1)..]), connectTimeout.Token).GetAwaiter().GetResult();
            TcpLink tcpLink = new(tcpClient);
            _newTcpLinks.Enqueue(tcpLink);
            return tcpLink;
        }
        catch
        {
            tcpClient.Dispose();
            throw;
        }
    }
}
