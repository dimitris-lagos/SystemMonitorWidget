using System;
using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Threading;

// Regression: reading Process.TotalProcessorTime for protected processes cost about 5 ms each,
// so one sample used close to a full second of CPU time.
internal static class ProcessUsageSamplerTests
{
    private const double MaximumCpuMillisecondsPerSample = 100.0;

    private static object Field(object target, string name) { return target.GetType().GetField(name).GetValue(target); }

    private static void Main(string[] args)
    {
        if (args.Length != 1) throw new ArgumentException("Expected widget EXE path.");
        Assembly assembly = Assembly.LoadFrom(args[0]);
        Type samplerType = assembly.GetType("VegaDesktopWidget.ProcessUsageSampler", true);
        object sampler = Activator.CreateInstance(samplerType, true);
        MethodInfo sampleTop = samplerType.GetMethod("SampleTop");
        sampleTop.Invoke(sampler, new object[] { 3, true });

        Process self = Process.GetCurrentProcess();
        const int samples = 5;
        double used = 0.0;
        IList top = null;
        for (int i = 0; i < samples; i++)
        {
            Thread.Sleep(800); // Longer than the sampler cache lifetime.
            self.Refresh();
            double before = self.TotalProcessorTime.TotalMilliseconds;
            top = (IList)sampleTop.Invoke(sampler, new object[] { 3, i % 2 == 0 });
            self.Refresh();
            used += self.TotalProcessorTime.TotalMilliseconds - before;
        }
        Console.WriteLine("CPU per sample: " + (used / samples).ToString("0.0") + " ms");
        if (used / samples > MaximumCpuMillisecondsPerSample) throw new Exception("Process sampling uses too much CPU.");
        if (top.Count != 3) throw new Exception("Expected three top processes.");
        foreach (object item in top)
        {
            double cpu = (double)Field(item, "CpuPercent");
            if (String.IsNullOrEmpty((string)Field(item, "Name")) || cpu < 0 || cpu > 100 || (long)Field(item, "WorkingSetBytes") <= 0)
                throw new Exception("Invalid process usage entry.");
        }

        Thread.Sleep(800);
        foreach (object item in (IList)sampleTop.Invoke(sampler, new object[] { Int32.MaxValue, false }))
            if (String.Equals((string)Field(item, "Name"), "Memory Compression", StringComparison.OrdinalIgnoreCase)) throw new Exception("Memory Compression must be hidden.");

        MethodInfo read = samplerType.GetMethod("ReadProcesses", BindingFlags.Static | BindingFlags.NonPublic);
        self.Refresh();
        double cpuBefore = self.TotalProcessorTime.TotalMilliseconds;
        IList all = (IList)read.Invoke(null, null);
        self.Refresh();
        double cpuAfter = self.TotalProcessorTime.TotalMilliseconds;
        bool foundSelf = false, foundSystem = false;
        foreach (object item in all)
        {
            int id = (int)Field(item, "Id");
            string name = (string)Field(item, "Name");
            if (id == 4) foundSystem = name == "System" && (double)Field(item, "CpuMilliseconds") > 0;
            if (id != self.Id) continue;
            foundSelf = true;
            double cpu = (double)Field(item, "CpuMilliseconds");
            double memoryRatio = (long)Field(item, "WorkingSetBytes") / (double)self.WorkingSet64;
            if (!String.Equals(name, self.ProcessName, StringComparison.OrdinalIgnoreCase)) throw new Exception("Wrong process name: " + name);
            if (cpu < cpuBefore || cpu > cpuAfter) throw new Exception("CPU time does not match Process.TotalProcessorTime.");
            if (memoryRatio < 0.8 || memoryRatio > 1.25) throw new Exception("Working set does not match Process.WorkingSet64.");
        }
        if (!foundSelf) throw new Exception("Own process is missing.");
        if (!foundSystem) throw new Exception("Protected processes are missing.");
        Console.WriteLine("PASS process sampling: " + all.Count + " processes");
    }
}
