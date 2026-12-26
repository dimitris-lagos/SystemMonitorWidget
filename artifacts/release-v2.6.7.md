## Much lower CPU usage

- Fixes high CPU usage from the top-process strip. Each refresh opened every process separately, and each protected system process that refused access cost several milliseconds. The widget now reads all processes with one system call.
- On the test PC (Ryzen 5 5600X, about 425 processes), average widget CPU usage dropped from about 3.4% to 0.1% of the whole system.
- The process strip now includes protected and administrator processes, such as Microsoft Defender, which were previously missing.
- Windows' internal Memory Compression process is hidden from the strip.

The full automated test suite passes, including a new regression test that limits the CPU time of each process sample.
