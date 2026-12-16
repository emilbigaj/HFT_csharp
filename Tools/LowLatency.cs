//BEGIN_FILE HFT/Tools/LowLatency.cs
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace Tools;

public static class LowLatency
{
    public static int[] HouseKeepingCores = Platform.IsLinux ? new int[] { 0, 1, 2, 3 } : Enumerable.Range(0, Environment.ProcessorCount).ToArray();

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll")]
    private static extern UIntPtr SetThreadAffinityMask(IntPtr hThread, UIntPtr mask);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetThreadPriority(IntPtr hThread, int nPriority);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetPriorityClass(IntPtr hProcess, uint dwPriorityClass);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessAffinityMask(IntPtr hProcess, out UIntPtr lpProcessAffinityMask, out UIntPtr lpSystemAffinityMask);

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint periodMilliseconds);

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessPowerThrottlingState
    {
        public uint Version;        // PROCESS_POWER_THROTTLING_CURRENT_VERSION
        public uint ControlMask;    // the throttling kinds this call decides
        public uint StateMask;      // which of them are on: 0 turns them off
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessInformation(IntPtr hProcess, int processInformationClass, ref ProcessPowerThrottlingState processInformation, int processInformationSize);

    private const int s_processPowerThrottling = 4;                    // PROCESS_INFORMATION_CLASS.ProcessPowerThrottling
    private const uint s_powerThrottlingIgnoreTimerResolution = 0x4;   // PROCESS_POWER_THROTTLING_IGNORE_TIMER_RESOLUTION

    /// Makes Thread.Sleep(1) sleep about 1 ms in this process on Windows, where it otherwise sleeps a 15.6 ms timer tick; nothing elsewhere.
    public static void RaiseTimerResolution()
    {
        if (!OperatingSystem.IsWindows())
            return;
        // Why: Windows 11 stops honouring the request of a process with no visible window of its own (a console) after a few seconds
        ProcessPowerThrottlingState processPowerThrottlingState = new() { Version = 1, ControlMask = s_powerThrottlingIgnoreTimerResolution, StateMask = 0 };
        SetProcessInformation(GetCurrentProcess(), s_processPowerThrottling, ref processPowerThrottlingState, Marshal.SizeOf<ProcessPowerThrottlingState>());
        timeBeginPeriod(1);
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int sched_setaffinity(int pid, IntPtr cpusetsize, ref ulong mask);

    [DllImport("libc", SetLastError = true)]
    private static extern int sched_getaffinity(int pid, IntPtr cpusetsize, ref ulong mask);

    [DllImport("libc", SetLastError = true)]
    private static extern int sched_setscheduler(int pid, int policy, ref SchedParam param);

    [DllImport("libc")]
    private static extern int getpid();

    // --- Signal Handling P/Invokes ---
    private const int SIG_BLOCK = 0;
    private const int SIGHUP = 1;   // Terminal closed
    private const int SIGINT = 2;   // Ctrl+C
    private const int SIGQUIT = 3;  // Ctrl+\ (Quit + Core Dump)
    private const int SIGTERM = 15; // Graceful termination request

    [DllImport("libc", SetLastError = true)]
    private static extern int pthread_sigmask(int how, ref sigset_t set, IntPtr oldset);

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct sigset_t
    {
        // glibc uses a 1024-bit mask (16 * 64-bit words)
        public fixed ulong val[16];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SchedParam
    {
        public int SchedPriority;
    }

    private const int s_threadPriorityNormal = 0;
    private const int s_threadPriorityTimeCritical = 15;
    private const uint s_realtimePriorityClass = 0x00000100;
    private const int s_schedFifo = 1;
    private const int s_fifoMaxPriority = 99;

    private static readonly object s_lock = new object();

    public static int CoreCount { get; } = GetCoreCount();

    /// <summary>
    /// Spawns a new thread that explicitly escapes the current thread's pinning and priority.
    /// By offloading the Start() call to the ThreadPool, the new thread natively inherits the 
    /// ThreadPool's normal priority and default OS affinity (which natively respects isolcpus).
    /// </summary>
    public static Thread StartBackgroundThread(string name, Action action)
    {
        int _isStarted = 0;   // set by the new thread once pinned; read by the starter

        Thread thread = new Thread(() =>
        {
            PinCurrentThreadToCoreRange(HouseKeepingCores);
            SetThreadPriorityNormal();
            Volatile.Write(ref _isStarted, 1);
            action();
        });

        thread.Name = name;
        thread.IsBackground = true;

        Console.WriteLine("Starting background thread: " + name);
        thread.Start();

        // Why a spin, not a wait: a kernel wait on a GUI's STA thread pumps messages under NativeAOT, re-enters the dispatcher and can lose its wake-up (see Spec.md)
        while (Volatile.Read(ref _isStarted) == 0)
            Thread.Yield();

        return thread;
    }

    /// <summary>
    /// Blocks SIGINT and SIGTERM on the calling thread. 
    /// The Linux kernel will refuse to deliver these signals to this thread, 
    /// forcing them to be handled by unblocked housekeeping/main threads.
    /// </summary>
    public static unsafe void BlockInterruptSignalsCurrentThread()
    {
        if (!OperatingSystem.IsLinux())
            return;

        sigset_t set = new sigset_t();

        set.val[0] |= (1UL << (SIGHUP - 1));
        set.val[0] |= (1UL << (SIGINT - 1));
        set.val[0] |= (1UL << (SIGQUIT - 1));
        set.val[0] |= (1UL << (SIGTERM - 1));

        int result = pthread_sigmask(SIG_BLOCK, ref set, IntPtr.Zero);
        if (result != 0)
        {
            Console.WriteLine($"WARNING: Failed to set pthread_sigmask. Error: {result}");
        }
    }

    /// Pins the calling thread to one core, blocks the interrupt signals on it and raises it to real-time priority. Throws if the
    /// affinity is refused; returns false if only the priority was (see SetThreadPriorityCritical). Startup.
    public static bool PinCurrentThreadToCore(int core)
    {
        if (core < 0 || core >= CoreCount)
            throw new ArgumentOutOfRangeException(nameof(core));

        ApplyAffinityMask(1UL << core);
        BlockInterruptSignalsCurrentThread();
        return SetThreadPriorityCritical();
    }

    /// The cores that share a last-level cache with this one: on an AMD part its four-core complex, on an Intel part its socket.
    /// One pipeline's threads belong on one such list, so their hand-offs stay in that cache. Empty when the kernel publishes
    /// no cache topology, so a caller can tell "not on this complex" from "nothing to check against". Startup.
    public static List<int> GetCoresSharingLastLevelCache(int core)
    {
        // Step 1: walk this core's cache levels and keep the list from the deepest one the kernel names
        string _sharedCoreList = "";
        int _deepestLevel = 0;
        for (int index = 0; index < 16; index++)
        {
            string directoryPath = $"/sys/devices/system/cpu/cpu{core}/cache/index{index}/";
            if (!File.Exists(directoryPath + "level") || !File.Exists(directoryPath + "shared_cpu_list"))
                continue;

            int levelNumber = int.Parse(File.ReadAllText(directoryPath + "level").Trim());
            if (levelNumber <= _deepestLevel)
                continue;

            _deepestLevel = levelNumber;
            _sharedCoreList = File.ReadAllText(directoryPath + "shared_cpu_list").Trim();
        }

        // Step 2: expand what the kernel writes: comma-separated cores and dashed ranges, "8-11" or "0,2,4-5"
        List<int> cores = new List<int>();
        foreach (string part in _sharedCoreList.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            int dashIndex = part.IndexOf('-');
            int first = int.Parse(dashIndex < 0 ? part : part.Substring(0, dashIndex));
            int last = dashIndex < 0 ? first : int.Parse(part.Substring(dashIndex + 1));
            for (int sharingCore = first; sharingCore <= last; sharingCore++)
                cores.Add(sharingCore);
        }
        return cores;
    }

    public static void PinCurrentThreadToCoreRange(int[] cores)
    {
        if (cores == null || cores.Length == 0)
            throw new ArgumentException("Cores array cannot be null or empty.", nameof(cores));

        ulong mask = 0;

        for (int i = 0; i < cores.Length; i++)
        {
            int core = cores[i];

            if (core < 0 || core >= CoreCount)
                throw new ArgumentOutOfRangeException(nameof(cores), $"Invalid core index: {core}");

            mask |= (1UL << core);
        }

        ApplyAffinityMask(mask);
    }

    private static int GetCoreCount()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            try
            {
                string content = File.ReadAllText("/sys/devices/system/cpu/present").Trim();
                string[] parts = content.Split('-');
                int cores = int.Parse(parts[1]) + 1;

                return cores;
            }
            catch (Exception)
            {
                return Environment.ProcessorCount;
            }
        }

        return Environment.ProcessorCount;
    }

    private static void ApplyAffinityMask(ulong mask)
    {
        try
        {
            lock (s_lock)
            {
                if (OperatingSystem.IsWindows())
                {
                    IntPtr hThread = GetCurrentThread();
                    UIntPtr windowsMask = (UIntPtr)mask;

                    if (SetThreadAffinityMask(hThread, windowsMask) == UIntPtr.Zero)
                        throw new InvalidOperationException("Failed to set affinity on Windows.");
                }
                else if (OperatingSystem.IsLinux())
                {
                    IntPtr size = (IntPtr)8;

                    if (sched_setaffinity(0, size, ref mask) != 0)
                        throw new InvalidOperationException($"Failed to set affinity on Linux. Error: {Marshal.GetLastPInvokeError()}");
                }
            }
        }
        catch(Exception ex)
        {
            Console.WriteLine($"LowLatency::ApplyAffinityMask({mask}) Failed to set thread affinity{Environment.NewLine}{ex.Message}");
        }

    }

    private static int[] DecodeMask(ulong mask)
    {
        List<int> cores = new List<int>();

        for (int i = 0; i < CoreCount; i++)
        {
            if ((mask & (1UL << i)) != 0)
                cores.Add(i);
        }

        return cores.ToArray();
    }

    /// Raises the calling thread to the top real-time priority: SCHED_FIFO on Linux, time-critical in the realtime class on
    /// Windows. Returns false, and prints why, when the OS refuses (Linux: not root and no CAP_SYS_NICE). Startup.
    public static bool SetThreadPriorityCritical()
    {
        // Step 1: ask the OS
        bool isSet = true;
        if (OperatingSystem.IsWindows())
        {
            isSet = SetPriorityClass(GetCurrentProcess(), s_realtimePriorityClass) && SetThreadPriority(GetCurrentThread(), s_threadPriorityTimeCritical);
        }
        else if (OperatingSystem.IsLinux())
        {
            SchedParam parameter = new SchedParam();
            parameter.SchedPriority = s_fifoMaxPriority;
            isSet = sched_setscheduler(0, s_schedFifo, ref parameter) == 0;
        }

        // Step 2: a refusal is printed for the operator; the caller decides whether to alert
        if (!isSet)
            Console.WriteLine($"LowLatency.SetThreadPriorityCritical: the OS refused real-time priority, error {Marshal.GetLastPInvokeError()}; on Linux run as root or with CAP_SYS_NICE");
        return isSet;
    }

    public static void SetThreadPriorityNormal()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                SetThreadPriority(GetCurrentThread(), s_threadPriorityNormal);
            }
            else if (OperatingSystem.IsLinux())
            {
                SchedParam parameter = new SchedParam();
                parameter.SchedPriority = 0;

                sched_setscheduler(0, 0, ref parameter);
            }
        }
        catch(Exception ex)
        {
            Console.WriteLine($"LowLatency::SetThreadPriorityNormal() Failed to set thread priority to normal{Environment.NewLine}{ex.Message}");
        }
    }
}
//END_FILE HFT/Tools/LowLatency.cs