using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace VegaDesktopWidget
{
    internal sealed class ProcessUsage
    {
        public string Name;
        public double CpuPercent;
        public long WorkingSetBytes;

        public string CompactText
        {
            get
            {
                double gib = WorkingSetBytes / 1073741824.0;
                string memory = gib >= 1.0
                    ? gib.ToString("0.0", CultureInfo.InvariantCulture) + " GB"
                    : Math.Max(1.0, WorkingSetBytes / 1048576.0).ToString("0", CultureInfo.InvariantCulture) + " MB";
                return Name + " " + CpuPercent.ToString("0", CultureInfo.InvariantCulture) + "% " + memory;
            }
        }
    }

    internal sealed class ProcessUsageSampler
    {
        private sealed class ProcessPoint { public double CpuMilliseconds; public long CreateTime; }
        internal sealed class ProcessSample { public int Id; public string Name; public long CreateTime; public double CpuMilliseconds; public long WorkingSetBytes; }
        private sealed class Aggregate { public string Name; public double CpuPercent; public long WorkingSetBytes; }

        private readonly Dictionary<int, ProcessPoint> previous = new Dictionary<int, ProcessPoint>();
        private List<ProcessUsage> cached = new List<ProcessUsage>();
        private long previousTimestamp;
        private long lastSampleTimestamp;
        private bool cachedSortByCpu;
        private readonly int ownProcessId = Process.GetCurrentProcess().Id;

        public List<ProcessUsage> SampleTop(int count, bool sortByCpu)
        {
            long now = Stopwatch.GetTimestamp();
            if (lastSampleTimestamp != 0 && cachedSortByCpu == sortByCpu && SecondsBetween(lastSampleTimestamp, now) < 0.75) return new List<ProcessUsage>(cached);

            double elapsedMilliseconds = previousTimestamp == 0 ? 0.0 : SecondsBetween(previousTimestamp, now) * 1000.0;
            Dictionary<int, ProcessPoint> next = new Dictionary<int, ProcessPoint>();
            Dictionary<string, Aggregate> groups = new Dictionary<string, Aggregate>(StringComparer.OrdinalIgnoreCase);

            foreach (ProcessSample process in ReadProcesses())
            {
                if (process.Id == 0 || process.Id == ownProcessId) continue;
                // Windows keeps other programs' compressed pages here; it is not a program the user can act on.
                if (process.Name == "Memory Compression") continue;
                string name = FriendlyName(process.Name);
                if (process.WorkingSetBytes <= 0 || name.Length == 0) continue;

                double cpuPercent = 0.0;
                ProcessPoint old;
                // A matching creation time rules out a reused process ID.
                if (elapsedMilliseconds > 0.0 && previous.TryGetValue(process.Id, out old) && old.CreateTime == process.CreateTime && process.CpuMilliseconds >= old.CpuMilliseconds)
                    cpuPercent = (process.CpuMilliseconds - old.CpuMilliseconds) * 100.0 / (elapsedMilliseconds * Math.Max(1, Environment.ProcessorCount));
                cpuPercent = Math.Max(0.0, Math.Min(100.0, cpuPercent));
                next[process.Id] = new ProcessPoint { CpuMilliseconds = process.CpuMilliseconds, CreateTime = process.CreateTime };

                Aggregate aggregate;
                if (!groups.TryGetValue(name, out aggregate))
                {
                    aggregate = new Aggregate { Name = name };
                    groups[name] = aggregate;
                }
                aggregate.WorkingSetBytes += process.WorkingSetBytes;
                aggregate.CpuPercent += cpuPercent;
            }

            previous.Clear();
            foreach (KeyValuePair<int, ProcessPoint> pair in next) previous[pair.Key] = pair.Value;
            previousTimestamp = now;
            lastSampleTimestamp = now;

            List<Aggregate> ordered = new List<Aggregate>(groups.Values);
            ordered.Sort(delegate(Aggregate a, Aggregate b) {
                if (sortByCpu)
                {
                    int byCpu = b.CpuPercent.CompareTo(a.CpuPercent);
                    if (byCpu != 0) return byCpu;
                }
                int byMemory = b.WorkingSetBytes.CompareTo(a.WorkingSetBytes);
                return byMemory != 0 ? byMemory : StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
            });

            List<ProcessUsage> result = new List<ProcessUsage>();
            for (int i = 0; i < ordered.Count && i < Math.Max(0, count); i++)
            {
                Aggregate item = ordered[i];
                result.Add(new ProcessUsage {
                    Name = item.Name,
                    CpuPercent = Math.Min(100.0, item.CpuPercent),
                    WorkingSetBytes = item.WorkingSetBytes
                });
            }
            cached = result;
            cachedSortByCpu = sortByCpu;
            return new List<ProcessUsage>(cached);
        }

        // One system call returns every process, including protected ones. Process.TotalProcessorTime opens
        // each process instead, and every access denial costs milliseconds of CPU time.
        internal static List<ProcessSample> ReadProcesses()
        {
            const int systemProcessInformation = 5, lengthMismatch = unchecked((int)0xC0000004);
            // SYSTEM_PROCESS_INFORMATION offsets for x64, the only platform the widget is built for.
            const int createTime = 32, userTime = 40, kernelTime = 48, nameLength = 56, nameBuffer = 64, processId = 80, workingSet = 144;
            if (IntPtr.Size != 8) throw new PlatformNotSupportedException();
            int size = 1024 * 1024;
            while (true)
            {
                IntPtr buffer = Marshal.AllocHGlobal(size);
                try
                {
                    int required;
                    int result = NtQuerySystemInformation(systemProcessInformation, buffer, size, out required);
                    if (result == lengthMismatch && size < 256 * 1024 * 1024)
                    {
                        // Leave room for processes that start before the retry.
                        size = Math.Max(size * 2, required + 256 * 1024);
                        continue;
                    }
                    if (result != 0) throw new InvalidOperationException("Process query failed: 0x" + result.ToString("X8"));

                    List<ProcessSample> processes = new List<ProcessSample>();
                    IntPtr entry = buffer;
                    while (true)
                    {
                        IntPtr namePointer = Marshal.ReadIntPtr(entry, nameBuffer);
                        string name = namePointer == IntPtr.Zero ? "" : Marshal.PtrToStringUni(namePointer, (ushort)Marshal.ReadInt16(entry, nameLength) / 2);
                        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - 4);
                        processes.Add(new ProcessSample {
                            Id = (int)Marshal.ReadInt64(entry, processId),
                            Name = name,
                            CreateTime = Marshal.ReadInt64(entry, createTime),
                            CpuMilliseconds = (Marshal.ReadInt64(entry, userTime) + Marshal.ReadInt64(entry, kernelTime)) / 10000.0,
                            WorkingSetBytes = Marshal.ReadInt64(entry, workingSet)
                        });
                        int next = Marshal.ReadInt32(entry);
                        if (next == 0) return processes;
                        entry = IntPtr.Add(entry, next);
                    }
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
        }

        [DllImport("ntdll.dll")]
        private static extern int NtQuerySystemInformation(int informationClass, IntPtr information, int length, out int returnLength);

        private static double SecondsBetween(long first, long second) { return (second - first) / (double)Stopwatch.Frequency; }

        private static string FriendlyName(string processName)
        {
            string lower = (processName ?? "").Trim().ToLowerInvariant();
            if (lower == "opera") return "Opera";
            if (lower == "opera_gx") return "Opera GX";
            if (lower == "chrome") return "Chrome";
            if (lower == "msedge") return "Edge";
            if (lower == "firefox") return "Firefox";
            if (lower == "code") return "VS Code";
            if (lower == "codex") return "Codex";
            if (lower == "chatgpt") return "ChatGPT";
            if (lower == "steam" || lower == "steamwebhelper") return "Steam";
            if (lower == "dwm") return "DWM";
            if (lower == "explorer") return "Explorer";
            if (lower == "hwinfo64") return "HWiNFO";
            if (lower == "radeonsoftware") return "Radeon";
            string cleaned = lower.Replace('_', ' ').Replace('-', ' ').Trim();
            return cleaned.Length == 0 ? "" : CultureInfo.InvariantCulture.TextInfo.ToTitleCase(cleaned);
        }
    }
}
