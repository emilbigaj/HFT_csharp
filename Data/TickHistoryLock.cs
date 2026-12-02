using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace Data;

/// The lock between backtests and the dataset update on a product folder of tick history (see Spec.md "Tick history lock"):
/// two empty files in the folder, held as open handles, so a process that dies lets go. Update.lock is the gate: the updater
/// holds it alone from the moment it wants to write the folder, and no backtest enters while it does. Backtests.lock is the
/// room: every running backtest holds it shared, and the updater writes only once it holds it alone. An instance holds its
/// handles until Dispose. Cold path: a backtest's start and end, and the update.
public sealed class TickHistoryLock : IDisposable
{
    private const string s_gateFileName = "Update.lock";
    private const string s_roomFileName = "Backtests.lock";
    private const int s_sharingViolation = 32;   // ERROR_SHARING_VIOLATION, the low word of the IOException's HResult
    private static readonly TimeSpan s_retryInterval = TimeSpan.FromSeconds(1);

    private readonly List<FileStream> _lockFileStreams = new();

    /// A backtest's entry to these folders: waits while any of them is being updated, then holds each one's room shared.
    /// All or none on each try, so a backtest never waits while it holds a folder an updater waits for.
    public static TickHistoryLock EnterBacktest(IReadOnlyCollection<string> directoryPaths)
    {
        bool _hasWaited = false;
        while (true)
        {
            // Step 1: every folder's gate is open and its room lets this backtest in
            TickHistoryLock tickHistoryLock = new();
            string? _updatedDirectoryPath = null;
            foreach (string directoryPath in directoryPaths)
            {
                using FileStream? gateFileStream = TryOpen(directoryPath, s_gateFileName, FileShare.ReadWrite);
                FileStream? roomFileStream = gateFileStream == null ? null : TryOpen(directoryPath, s_roomFileName, FileShare.Read);
                if (roomFileStream == null)
                {
                    _updatedDirectoryPath = directoryPath;
                    break;
                }
                tickHistoryLock._lockFileStreams.Add(roomFileStream);
            }
            if (_updatedDirectoryPath == null)
                return tickHistoryLock;

            // Step 2: a folder is being updated: let go of the others and try again
            tickHistoryLock.Dispose();
            if (!_hasWaited)
                Console.WriteLine($"TickHistoryLock.EnterBacktest: {_updatedDirectoryPath} is being updated; the backtest starts once it is done");
            _hasWaited = true;
            Thread.Sleep(s_retryInterval);
        }
    }

    /// The updater's first step on a folder: closes its gate, so no new backtest enters. Null while another process holds the gate.
    public static TickHistoryLock? TryCloseGate(string directoryPath)
    {
        FileStream? gateFileStream = TryOpen(directoryPath, s_gateFileName, FileShare.None);
        if (gateFileStream == null)
            return null;
        TickHistoryLock tickHistoryLock = new();
        tickHistoryLock._lockFileStreams.Add(gateFileStream);
        return tickHistoryLock;
    }

    /// The updater's second step, its gate closed: true once no backtest is left in the folder; it then writes until Dispose.
    public bool TryEnterUpdate(string directoryPath)
    {
        FileStream? roomFileStream = TryOpen(directoryPath, s_roomFileName, FileShare.None);
        if (roomFileStream == null)
            return false;
        _lockFileStreams.Add(roomFileStream);
        return true;
    }

    /// Opens a lock file with this sharing, making it if it is missing; null while another process's handle forbids it.
    private static FileStream? TryOpen(string directoryPath, string fileName, FileShare fileShare)
    {
        // Why the catch: a sharing violation is how Windows says another process holds the file; anything else is a real failure and throws
        try { return new FileStream(Path.Combine(directoryPath, fileName), FileMode.OpenOrCreate, FileAccess.Read, fileShare); }
        catch (IOException exception) when ((exception.HResult & 0xFFFF) == s_sharingViolation) { return null; }
    }

    /// Lets go of every handle: a backtest leaves its folders, an updater opens its gate again. Safe to call twice.
    public void Dispose()
    {
        foreach (FileStream lockFileStream in _lockFileStreams)
            lockFileStream.Dispose();
        _lockFileStreams.Clear();
    }
}
