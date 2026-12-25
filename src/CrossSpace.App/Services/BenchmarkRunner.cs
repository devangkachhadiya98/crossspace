using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace CrossSpace.App.Services;

public sealed class BenchmarkRunner : IDisposable
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly HardwareCollector _collector;
    private readonly TelemetryDatabase _db;
    private readonly string _logsDir;
    private readonly object _lock = new();
    private CancellationTokenSource? _cts;

    public Action<TelemetrySample>? OnStressSample
    {
        get; set;
    }
    public Action<bool>? OnAutoCoolerBoostToggle
    {
        get; set;
    }
    public BenchmarkLiveStatus Status { get; private set; } = new();

    [StructLayout(LayoutKind.Sequential)]
    private struct THREAD_POWER_THROTTLING_STATE
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetThreadInformation(IntPtr hThread, int ThreadInformationClass, ref THREAD_POWER_THROTTLING_STATE ThreadInformation, int ThreadInformationSize);

    private static void ForceThreadHighPerformanceQoS()
    {
        try
        {
            var st = new THREAD_POWER_THROTTLING_STATE
            {
                Version = 1,
                ControlMask = 0x1,
                StateMask = 0
            };
            _ = SetThreadInformation(GetCurrentThread(), 3, ref st, Marshal.SizeOf<THREAD_POWER_THROTTLING_STATE>());
        }
        catch { }
    }

    public BenchmarkRunner(HardwareCollector collector, TelemetryDatabase db, string logsDir)
    {
        _collector = collector;
        _db = db;
        _logsDir = logsDir;
        RefreshLastResult();
    }

    public void RefreshLastResult()
    {
        var prev = _db.GetBenchmarks(1).FirstOrDefault();
        Status.LastResult = prev;
    }

    public bool StartStress(StressStartRequest req)
    {
        lock (_lock)
        {
            if (Status.Running)
                return false;
            _cts?.Dispose();
            _cts = new CancellationTokenSource();
            var token = _cts.Token;

            string mode = string.IsNullOrWhiteSpace(req.Mode) ? "combined_soak" : req.Mode.ToLowerInvariant();
            bool endless = req.DurationSec <= 0;
            int loadSec = endless ? 36000 : Math.Clamp(req.DurationSec, 10, 3600);
            int intensity = Math.Clamp(req.IntensityPct, 25, 100);
            int cooldownSec = 15;
            long runStartTs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            Status = new BenchmarkLiveStatus
            {
                Running = true,
                EndlessLoop = endless,
                RunStartTs = runStartTs,
                Mode = mode,
                Phase = $"Initializing {FormatModeTitle(mode)}...",
                ElapsedSec = 0,
                TotalSec = endless ? 0 : loadSec + cooldownSec,
                ProgressPct = 0,
                Verdict = "RUNNING",
                StatusMessage = "Engaging HighQoS AVX2/FMA & D3D11 compute workers...",
                LastResult = Status.LastResult
            };

            _ = Task.Run(() => ExecuteStressAsync(mode, loadSec, cooldownSec, intensity, endless, req.AutoCoolerBoost, runStartTs, token));
            return true;
        }
    }

    public void Cancel()
    {
        lock (_lock)
        {
            _cts?.Cancel();
        }
    }

    private static string FormatModeTitle(string mode) => mode switch
    {
        "gpu_compute" => "Discrete GPU D3D11 Compute Burner",
        "igpu_compute" => "Integrated GPU Compute & Shared Memory",
        "combined_soak" => "Full System (CPU + Discrete GPU)",
        "cpu_single_ram" => "All-Core DRAM & L3 Cache + AVX2",
        "total_torture" => "Total Torture (CPU + dGPU + iGPU + RAM)",
        _ => "CPU All-Core AVX2 / FMA Vector Soak"
    };

    private async Task ExecuteStressAsync(
        string mode,
        int loadSec,
        int cooldownSec,
        int intensityPct,
        bool endless,
        bool autoCoolerBoost,
        long runStartTs,
        CancellationToken token)
    {
        bool restoredBoostNeeded = false;
        CancellationTokenSource? loadStopCts = null;
        var workerTasks = new List<Task>();

        try
        {
            int totalSec = endless ? 0 : loadSec + cooldownSec;
            var initial = _collector.Collect();
            double startCpuC = initial.CpuTempC;
            double startGpuC = initial.GpuTempC;
            string winPlan = initial.WindowsPowerPlan;
            string msiPlan = initial.MsiPowerPlan;

            if (autoCoolerBoost && !initial.CoolerBoostActive)
            {
                try
                {
                    OnAutoCoolerBoostToggle?.Invoke(true);
                    restoredBoostNeeded = true;
                }
                catch { }
            }

            string fanProfileUsed = (autoCoolerBoost || initial.CoolerBoostActive)
                ? "Max Boost"
                : (string.IsNullOrWhiteSpace(initial.FanMode) || initial.FanMode == "auto" ? "Auto" : initial.FanMode);

            loadStopCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            string boundGpuName = mode == "igpu_compute"
                ? (!string.IsNullOrWhiteSpace(_collector.Identity.IntegratedGpuName) ? _collector.Identity.IntegratedGpuName : "Integrated GPU")
                : (!string.IsNullOrWhiteSpace(_collector.Identity.GpuName) ? _collector.Identity.GpuName : "Graphics Adapter");

            bool runCpuAllCore = mode is "cpu_multi" or "combined_soak" or "total_torture";
            bool runDiscreteGpu = mode is "gpu_compute" or "combined_soak" or "total_torture";
            bool runIntegratedGpu = mode is "igpu_compute" || (mode == "total_torture" && _collector.Identity.HasHybridDualGpu);
            bool runRamAndCache = mode is "cpu_single_ram" or "total_torture";

            long totalFlopsRetired = 0;
            var computeSw = Stopwatch.StartNew();

            if (runCpuAllCore)
            {
                int workers = Math.Max(2, Environment.ProcessorCount);
                for (int w = 0; w < workers; w++)
                {
                    int seedW = w;
                    workerTasks.Add(Task.Factory.StartNew(() =>
                    {
                        Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
                        ForceThreadHighPerformanceQoS();
                        RunAvx2FmaCpuBurner(seedW, intensityPct, ref totalFlopsRetired, loadStopCts.Token);
                    }, loadStopCts.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default));
                }
            }

            if (runRamAndCache)
            {
                int ramWorkers = mode == "total_torture" ? 4 : Math.Max(4, Environment.ProcessorCount);
                int totalMb = mode == "total_torture" ? 256 : 512;
                int doublesPerWorker = Math.Max(8 * 1024 * 1024, (totalMb * 1024 * 1024) / ramWorkers) / sizeof(double);
                for (int w = 0; w < ramWorkers; w++)
                {
                    int seedW = w;
                    workerTasks.Add(Task.Factory.StartNew(() =>
                    {
                        Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
                        ForceThreadHighPerformanceQoS();
                        RunDramAndCacheBurner(seedW, doublesPerWorker, intensityPct, ref totalFlopsRetired, loadStopCts.Token);
                    }, loadStopCts.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default));
                }
            }

            Directory.CreateDirectory(_logsDir);

            if (runDiscreteGpu)
            {
                workerTasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        await GpuComputeStress.RunStressAsync(
                            intensityPct,
                            targetIntegratedGpu: false,
                            _logsDir,
                            adapterName => boundGpuName = adapterName,
                            loadStopCts.Token,
                            flops => Interlocked.Add(ref totalFlopsRetired, flops)).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex)
                    {
                        try
                        {
                            File.AppendAllText(Path.Combine(_logsDir, "gpu_stress.log"), $"{DateTime.Now:HH:mm:ss} ERR: {ex}{Environment.NewLine}");
                        }
                        catch { }
                    }
                }, loadStopCts.Token));
            }

            if (runIntegratedGpu)
            {
                workerTasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        await GpuComputeStress.RunStressAsync(
                            intensityPct,
                            targetIntegratedGpu: true,
                            _logsDir,
                            adapterName => { if (!runDiscreteGpu) boundGpuName = adapterName; },
                            loadStopCts.Token,
                            flops => Interlocked.Add(ref totalFlopsRetired, flops)).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex)
                    {
                        try
                        {
                            File.AppendAllText(Path.Combine(_logsDir, "gpu_stress.log"), $"{DateTime.Now:HH:mm:ss} iGPU ERR: {ex}{Environment.NewLine}");
                        }
                        catch { }
                    }
                }, loadStopCts.Token));
            }

            double cpuSafetyCutC = _collector.Identity.CpuTjMaxC >= 85 && _collector.Identity.CpuTjMaxC <= 105
                ? Math.Min(99.0, _collector.Identity.CpuTjMaxC - 1.0)
                : 99.0;
            double gpuSafetyCutC = _collector.Identity.GpuThermalLimitC >= 78 && _collector.Identity.GpuThermalLimitC <= 95
                ? Math.Min(92.0, _collector.Identity.GpuThermalLimitC + 2.0)
                : 89.0;

            double peakCpuC = startCpuC, peakGpuC = startGpuC;
            double peakCpuW = initial.CpuPowerW, peakGpuW = initial.GpuPowerW;
            double peakCombW = initial.CpuPowerW + initial.GpuPowerW;
            int peakFanRpm = Math.Max(initial.CpuFanRpm, initial.GpuFanRpm);
            double sumCpuC = 0, sumClk = 0, sumCpuPwr = 0, sumGpuPwr = 0, sumGpuClk = 0;
            int loadSamples = 0, throttledSamples = 0;
            bool safetyCutoffTriggered = false;
            bool userStoppedEndless = false;
            double measuredGflops = 0;

            for (int sec = 1; sec <= loadSec; sec++)
            {
                try
                {
                    await Task.Delay(1000, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    if (endless && loadSamples >= 8)
                    {
                        userStoppedEndless = true;
                        break;
                    }
                    throw;
                }

                var s = _collector.Collect();
                OnStressSample?.Invoke(s);

                if (s.CpuTempC > peakCpuC)
                    peakCpuC = s.CpuTempC;
                if (s.GpuTempC > peakGpuC)
                    peakGpuC = s.GpuTempC;
                if (s.CpuPowerW > peakCpuW)
                    peakCpuW = s.CpuPowerW;
                if (s.GpuPowerW > peakGpuW)
                    peakGpuW = s.GpuPowerW;
                double combW = s.CpuPowerW + s.GpuPowerW;
                if (combW > peakCombW)
                    peakCombW = combW;
                int curMaxFan = Math.Max(s.CpuFanRpm, s.GpuFanRpm);
                if (curMaxFan > peakFanRpm)
                    peakFanRpm = curMaxFan;

                if (s.CpuThrottling || s.GpuThrottling || s.CpuTempC >= 94.0 || (s.GpuTempC > 1 && s.GpuTempC >= 86.0))
                {
                    throttledSamples++;
                }

                sumCpuC += s.CpuTempC;
                sumClk += s.CpuClockMhz;
                sumCpuPwr += s.CpuPowerW;
                sumGpuPwr += s.GpuPowerW;
                sumGpuClk += s.GpuClockMhz;
                loadSamples++;

                double elapsedComputeSec = Math.Max(0.5, computeSw.Elapsed.TotalSeconds);
                measuredGflops = Math.Round((Interlocked.Read(ref totalFlopsRetired) / elapsedComputeSec) / 1_000_000_000.0, 1);
                double liveThrotPct = Math.Round(throttledSamples * 100.0 / loadSamples, 1);

                if (s.CpuTempC >= cpuSafetyCutC || (s.GpuTempC > 1 && s.GpuTempC >= gpuSafetyCutC))
                {
                    safetyCutoffTriggered = true;
                    break;
                }

                string gpuSeg = (runIntegratedGpu && !runDiscreteGpu)
                    ? string.Create(Inv, $"iGPU {s.IntegratedGpuLoadPct:F0}% ({s.IntegratedGpuMemMb:F0} MB)")
                    : string.Create(Inv, $"dGPU {s.GpuTempC:F1}°C ({s.DiscreteGpuLoadPct:F0}%, {s.GpuPowerW:F1}W @ {s.GpuClockMhz:F0} MHz)");

                string durLabel = endless ? $"{sec}s Loop" : $"{sec}/{loadSec}s";
                Status = new BenchmarkLiveStatus
                {
                    Running = true,
                    EndlessLoop = endless,
                    RunStartTs = runStartTs,
                    Mode = mode,
                    Phase = $"{FormatModeTitle(mode)} ({durLabel} @ {intensityPct}%)",
                    ElapsedSec = sec,
                    TotalSec = endless ? sec : totalSec,
                    ProgressPct = endless ? 100 : Math.Round(sec * 100.0 / totalSec, 0),
                    GpuAdapterActive = boundGpuName,
                    LivePeakCpuC = peakCpuC,
                    LivePeakGpuC = peakGpuC,
                    LivePeakCpuW = Math.Round(peakCpuW, 1),
                    LivePeakGpuW = Math.Round(peakGpuW, 1),
                    LivePeakCombinedW = Math.Round(peakCombW, 1),
                    LivePeakFanRpm = peakFanRpm,
                    LiveThrottlePct = liveThrotPct,
                    LiveGflops = measuredGflops,
                    Verdict = liveThrotPct > 0 ? "THROTTLING" : "PASSING",
                    StatusMessage = string.Create(Inv, $"CPU {s.CpuTempC:F1}°C ({s.CpuLoadPct:F0}%, {s.CpuPowerW:F1}W @ {s.CpuClockMhz / 1000.0:F2} GHz) | {gpuSeg} | {measuredGflops:F0} GFLOPS"),
                    LastResult = Status.LastResult
                };
            }

            loadStopCts.Cancel();
            computeSw.Stop();
            try
            {
                await Task.WhenAll(workerTasks).ConfigureAwait(false);
            }
            catch { }

            double endCpuC = (_collector.LatestSample ?? initial).CpuTempC;
            double endGpuC = (_collector.LatestSample ?? initial).GpuTempC;
            double finalThrotPct = loadSamples > 0 ? Math.Round(throttledSamples * 100.0 / loadSamples, 1) : 0;
            int actualCooldownDone = 0;

            if (!userStoppedEndless)
            {
                for (int sec = 1; sec <= cooldownSec; sec++)
                {
                    await Task.Delay(1000, token).ConfigureAwait(false);
                    var s = _collector.Collect();
                    OnStressSample?.Invoke(s);
                    actualCooldownDone = sec;
                    int curMaxFan = Math.Max(s.CpuFanRpm, s.GpuFanRpm);
                    if (curMaxFan > peakFanRpm)
                        peakFanRpm = curMaxFan;

                    int elapsed = loadSamples + sec;
                    int dispTot = loadSamples + cooldownSec;
                    Status = new BenchmarkLiveStatus
                    {
                        Running = true,
                        EndlessLoop = false,
                        RunStartTs = runStartTs,
                        Mode = mode,
                        Phase = $"Heatsink Cooldown Recovery ({sec}/{cooldownSec}s)",
                        ElapsedSec = elapsed,
                        TotalSec = dispTot,
                        ProgressPct = Math.Round(elapsed * 100.0 / dispTot, 0),
                        GpuAdapterActive = boundGpuName,
                        LivePeakCpuC = peakCpuC,
                        LivePeakGpuC = peakGpuC,
                        LivePeakCpuW = Math.Round(peakCpuW, 1),
                        LivePeakGpuW = Math.Round(peakGpuW, 1),
                        LivePeakCombinedW = Math.Round(peakCombW, 1),
                        LivePeakFanRpm = peakFanRpm,
                        LiveThrottlePct = finalThrotPct,
                        LiveGflops = measuredGflops,
                        Verdict = "COOLDOWN",
                        StatusMessage = string.Create(Inv, $"Cooldown recovery: CPU {endCpuC:F1}°C -> {s.CpuTempC:F1}°C | GPU {endGpuC:F1}°C -> {s.GpuTempC:F1}°C"),
                        LastResult = Status.LastResult
                    };
                }
            }

            var finalSample = _collector.Collect();
            OnStressSample?.Invoke(finalSample);

            double cooldownCpuC = finalSample.CpuTempC;
            double cooldownGpuC = finalSample.GpuTempC;
            double dropC = runDiscreteGpu && !runCpuAllCore
                ? Math.Max(0, Math.Round(peakGpuC - cooldownGpuC, 1))
                : Math.Max(0, Math.Round(peakCpuC - cooldownCpuC, 1));

            double avgCpuC = loadSamples > 0 ? Math.Round(sumCpuC / loadSamples, 1) : peakCpuC;
            double avgClk = loadSamples > 0 ? Math.Round(sumClk / loadSamples, 0) : initial.CpuClockMhz;
            double avgCpuPwr = loadSamples > 0 ? Math.Round(sumCpuPwr / loadSamples, 1) : initial.CpuPowerW;
            double avgGpuPwr = loadSamples > 0 ? Math.Round(sumGpuPwr / loadSamples, 1) : initial.GpuPowerW;
            double avgGpuClk = loadSamples > 0 ? Math.Round(sumGpuClk / loadSamples, 0) : initial.GpuClockMhz;

            double rawScore = 94.0;
            if (runCpuAllCore && peakCpuC > 90.0)
                rawScore -= (peakCpuC - 90.0) * 1.85;
            if (runDiscreteGpu && peakGpuC > 82.0)
                rawScore -= (peakGpuC - 82.0) * 2.5;
            if (finalThrotPct > 0)
                rawScore -= Math.Min(16.0, finalThrotPct * 0.22);
            if (runCpuAllCore && peakCpuC > 94.0 && avgClk < 3250)
                rawScore -= 8.0;
            if (!userStoppedEndless && dropC >= 14.0)
                rawScore += 5.0;
            else if (!userStoppedEndless && peakCpuC >= 85.0 && dropC < 7.0)
                rawScore -= 5.0;
            if (safetyCutoffTriggered)
                rawScore -= 22.0;

            int score = (int)Math.Clamp(Math.Round(rawScore), 35, 100);

            string verdict = safetyCutoffTriggered ? "CUTOFF"
                : (finalThrotPct >= 10.0 || peakCpuC >= 95.5 || (peakGpuC > 1 && peakGpuC >= 86.5)) ? "THROTTLED"
                : (peakCpuC >= 91.5 || (peakGpuC > 1 && peakGpuC >= 83.5)) ? "WARM PASS"
                : "PASS";

            int recordedDuration = loadSamples + actualCooldownDone;
            long finishTs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            string note = safetyCutoffTriggered
                ? "Emergency thermal safety cutoff triggered to protect hardware"
                : string.Create(Inv, $"[{verdict}] Peak {peakCpuC:F1}°C CPU ({peakCpuW:F1}W) / {peakGpuC:F1}°C GPU ({peakGpuW:F1}W, {peakCombW:F0}W pkg) | {measuredGflops:F0} GFLOPS | Throttle {finalThrotPct:F0}% | Drop -{dropC:F1}°C");

            var record = new BenchmarkRunRecord
            {
                StartTs = runStartTs,
                Ts = finishTs,
                Mode = mode,
                DurationSec = recordedDuration,
                WinPlan = winPlan,
                MsiPlan = msiPlan,
                FanProfileUsed = fanProfileUsed,
                PeakFanRpm = peakFanRpm,
                StartCpuTempC = startCpuC,
                PeakCpuTempC = peakCpuC,
                AvgLoadCpuTempC = avgCpuC,
                AvgLoadCpuClockMhz = avgClk,
                AvgLoadCpuPowerW = avgCpuPwr,
                PeakCpuPowerW = Math.Round(peakCpuW, 1),
                Cooldown15sCpuTempC = cooldownCpuC,
                CooldownDropC = dropC,
                StartGpuTempC = startGpuC,
                PeakGpuTempC = peakGpuC,
                AvgGpuPowerW = avgGpuPwr,
                PeakGpuPowerW = Math.Round(peakGpuW, 1),
                PeakCombinedW = Math.Round(peakCombW, 1),
                AvgGpuClockMhz = avgGpuClk,
                Cooldown15sGpuTempC = cooldownGpuC,
                ThrottlePct = finalThrotPct,
                ComputeGflops = measuredGflops,
                Verdict = verdict,
                Score = score,
                Notes = note
            };

            _db.InsertBenchmark(record);

            Status = new BenchmarkLiveStatus
            {
                Running = false,
                EndlessLoop = false,
                RunStartTs = runStartTs,
                Mode = mode,
                Phase = $"Completed - {verdict}",
                ElapsedSec = recordedDuration,
                TotalSec = recordedDuration,
                ProgressPct = 100,
                GpuAdapterActive = boundGpuName,
                LivePeakCpuC = peakCpuC,
                LivePeakGpuC = peakGpuC,
                LivePeakCpuW = Math.Round(peakCpuW, 1),
                LivePeakGpuW = Math.Round(peakGpuW, 1),
                LivePeakCombinedW = Math.Round(peakCombW, 1),
                LivePeakFanRpm = peakFanRpm,
                LiveThrottlePct = finalThrotPct,
                LiveGflops = measuredGflops,
                Verdict = verdict,
                StatusMessage = string.Create(Inv, $"{note} (Score {score}/100)"),
                LastResult = record
            };
        }
        catch (OperationCanceledException)
        {
            loadStopCts?.Cancel();
            await WaitWorkersQuietlyAsync(workerTasks).ConfigureAwait(false);
            Status = new BenchmarkLiveStatus
            {
                Running = false,
                Mode = "Idle",
                Phase = "Cancelled",
                Verdict = "STOPPED",
                StatusMessage = "Stress test stopped cleanly - all CPU & GPU workers released.",
                LastResult = Status.LastResult
            };
        }
        catch (Exception ex)
        {
            loadStopCts?.Cancel();
            await WaitWorkersQuietlyAsync(workerTasks).ConfigureAwait(false);
            Status = new BenchmarkLiveStatus
            {
                Running = false,
                Mode = "Error",
                Phase = "Error",
                Verdict = "ERROR",
                StatusMessage = $"Stress error: {ex.Message}",
                LastResult = Status.LastResult
            };
        }
        finally
        {
            loadStopCts?.Cancel();
            await WaitWorkersQuietlyAsync(workerTasks).ConfigureAwait(false);
            loadStopCts?.Dispose();
            if (restoredBoostNeeded)
            {
                try
                {
                    OnAutoCoolerBoostToggle?.Invoke(false);
                }
                catch { }
            }
        }
    }

    private static async Task WaitWorkersQuietlyAsync(List<Task> workerTasks)
    {
        if (workerTasks.Count == 0)
            return;
        try
        {
            await Task.WhenAny(Task.WhenAll(workerTasks), Task.Delay(3500)).ConfigureAwait(false);
        }
        catch { }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            try
            {
                _cts?.Cancel();
            }
            catch { }
            _cts?.Dispose();
            _cts = null;
        }
    }

    private static unsafe void RunAvx2FmaCpuBurner(int seed, int intensityPct, ref long totalFlops, CancellationToken token)
    {
        var l1Scratch = new double[1024];
        for (int i = 0; i < l1Scratch.Length; i++)
        {
            l1Scratch[i] = 1.0001 + ((i + seed * 17) & 255) * 0.00025;
        }

        var sliceSw = Stopwatch.StartNew();
        double activeMsTarget = 40.0 * (intensityPct / 100.0);

        if (Fma.IsSupported && Avx.IsSupported)
        {
            var mul = Vector256.Create(0.9999998807907104, 1.0000001192092896, 0.9999997615814209, 1.0000002384185791);
            var add = Vector256.Create(0.00000013, -0.00000011, 0.00000017, -0.00000015);
            var v0 = Vector256.Create(1.1 + seed * 0.01, 1.2, 1.3, 1.4);
            var v1 = Vector256.Create(1.5, 1.6 + seed * 0.01, 1.7, 1.8);
            var v2 = Vector256.Create(1.9, 2.0, 2.1 + seed * 0.01, 2.2);
            var v3 = Vector256.Create(2.3, 2.4, 2.5, 2.6 + seed * 0.01);
            var v4 = Vector256.Create(0.71, 0.82, 0.93, 1.04);
            var v5 = Vector256.Create(1.15, 1.26, 1.37, 1.48);
            var v6 = Vector256.Create(1.59, 1.70, 1.81, 1.92);
            var v7 = Vector256.Create(2.03, 2.14, 2.25, 2.36);

            fixed (double* ptr = l1Scratch)
            {
                int offset = 0;
                while (!token.IsCancellationRequested)
                {
                    for (int iter = 0; iter < 65_536; iter++)
                    {
                        var mVec = Avx.LoadVector256(ptr + offset);
                        v0 = Fma.MultiplyAdd(v0, mul, add);
                        v1 = Fma.MultiplyAdd(v1, mul, mVec);
                        v2 = Fma.MultiplyAdd(v2, mul, add);
                        v3 = Fma.MultiplyAdd(v3, mul, mVec);
                        v4 = Fma.MultiplyAdd(v4, mul, add);
                        v5 = Fma.MultiplyAdd(v5, mul, add);
                        v6 = Fma.MultiplyAdd(v6, mul, add);
                        v7 = Fma.MultiplyAdd(v7, mul, add);
                        offset = (offset + 4) & 1020;
                    }

                    Interlocked.Add(ref totalFlops, 4_194_304L);

                    if (!double.IsFinite(v0.GetElement(0)) || Math.Abs(v0.GetElement(0)) > 1e12 ||
                        !double.IsFinite(v1.GetElement(0)) || Math.Abs(v1.GetElement(0)) > 1e12 ||
                        !double.IsFinite(v2.GetElement(0)) || Math.Abs(v2.GetElement(0)) > 1e12 ||
                        !double.IsFinite(v3.GetElement(0)) || Math.Abs(v3.GetElement(0)) > 1e12 ||
                        !double.IsFinite(v4.GetElement(0)) || Math.Abs(v4.GetElement(0)) > 1e12 ||
                        !double.IsFinite(v5.GetElement(0)) || Math.Abs(v5.GetElement(0)) > 1e12 ||
                        !double.IsFinite(v6.GetElement(0)) || Math.Abs(v6.GetElement(0)) > 1e12 ||
                        !double.IsFinite(v7.GetElement(0)) || Math.Abs(v7.GetElement(0)) > 1e12)
                    {
                        v0 = Vector256.Create(1.1 + seed * 0.01, 1.2, 1.3, 1.4);
                        v1 = Vector256.Create(1.5, 1.6 + seed * 0.01, 1.7, 1.8);
                        v2 = Vector256.Create(1.9, 2.0, 2.1 + seed * 0.01, 2.2);
                        v3 = Vector256.Create(2.3, 2.4, 2.5, 2.6 + seed * 0.01);
                        v4 = Vector256.Create(0.71, 0.82, 0.93, 1.04);
                        v5 = Vector256.Create(1.15, 1.26, 1.37, 1.48);
                        v6 = Vector256.Create(1.59, 1.70, 1.81, 1.92);
                        v7 = Vector256.Create(2.03, 2.14, 2.25, 2.36);
                    }
                    Avx.Store(ptr, v0);

                    if (intensityPct < 99)
                    {
                        double el = sliceSw.Elapsed.TotalMilliseconds;
                        if (el >= activeMsTarget)
                        {
                            int sleepMs = (int)Math.Clamp(Math.Round(40.0 - activeMsTarget), 1, 35);
                            Thread.Sleep(sleepMs);
                            sliceSw.Restart();
                        }
                    }
                }
            }
            return;
        }

        double s0 = 1.1 + seed * 0.01, s1 = 1.2, s2 = 1.3, s3 = 1.4, s4 = 1.5, s5 = 1.6, s6 = 1.7, s7 = 1.8;
        while (!token.IsCancellationRequested)
        {
            for (int i = 0; i < 200_000; i++)
            {
                s0 = Math.FusedMultiplyAdd(s0, 0.9999999, 0.0000011);
                s1 = Math.FusedMultiplyAdd(s1, 1.0000001, -0.0000009);
                s2 = Math.FusedMultiplyAdd(s2, 0.9999998, 0.0000013);
                s3 = Math.FusedMultiplyAdd(s3, 1.0000002, -0.0000012);
                s4 = Math.FusedMultiplyAdd(s4, 0.9999997, 0.0000015);
                s5 = Math.FusedMultiplyAdd(s5, 1.0000001, -0.0000008);
                s6 = Math.FusedMultiplyAdd(s6, 0.9999999, 0.0000010);
                s7 = Math.FusedMultiplyAdd(s7, 1.0000001, -0.0000011);
            }
            Interlocked.Add(ref totalFlops, 3_200_000L);
            if (!double.IsFinite(s0) || Math.Abs(s0) > 1e12 || !double.IsFinite(s1) || Math.Abs(s1) > 1e12 ||
                !double.IsFinite(s2) || Math.Abs(s2) > 1e12 || !double.IsFinite(s3) || Math.Abs(s3) > 1e12 ||
                !double.IsFinite(s4) || Math.Abs(s4) > 1e12 || !double.IsFinite(s5) || Math.Abs(s5) > 1e12 ||
                !double.IsFinite(s6) || Math.Abs(s6) > 1e12 || !double.IsFinite(s7) || Math.Abs(s7) > 1e12)
            {
                s0 = 1.1 + seed * 0.01;
                s1 = 1.2;
                s2 = 1.3;
                s3 = 1.4;
                s4 = 1.5;
                s5 = 1.6;
                s6 = 1.7;
                s7 = 1.8;
            }
            l1Scratch[0] = s0 + s1 + s2 + s3 + s4 + s5 + s6 + s7;
            if (intensityPct < 99 && sliceSw.Elapsed.TotalMilliseconds >= activeMsTarget)
            {
                Thread.Sleep((int)Math.Clamp(Math.Round(40.0 - activeMsTarget), 1, 35));
                sliceSw.Restart();
            }
        }
    }

    private static void RunDramAndCacheBurner(int seed, int doublesCount, int intensityPct, ref long totalFlops, CancellationToken token)
    {
        var buf = GC.AllocateUninitializedArray<double>(doublesCount);
        for (int i = 0; i < buf.Length; i += 64)
        {
            buf[i] = 1.0 + (i & 255) * 0.001;
        }

        var sliceSw = Stopwatch.StartNew();
        double activeMsTarget = 40.0 * (intensityPct / 100.0);
        double acc0 = 1.4142135 + seed, acc1 = 2.7182818, acc2 = 3.1415926, acc3 = 1.6180339;

        while (!token.IsCancellationRequested)
        {
            long passFlops = 0;
            for (int i = 0; i < buf.Length - 32 && !token.IsCancellationRequested; i += 32)
            {
                acc0 = Math.FusedMultiplyAdd(acc0, 0.9999991, buf[i] * 0.00001);
                acc1 = Math.FusedMultiplyAdd(acc1, 0.9999993, buf[i + 8] * 0.00001);
                acc2 = Math.FusedMultiplyAdd(acc2, 0.9999995, buf[i + 16] * 0.00001);
                acc3 = Math.FusedMultiplyAdd(acc3, 0.9999997, buf[i + 24] * 0.00001);
                if (!double.IsFinite(acc0) || Math.Abs(acc0) > 1e12 || !double.IsFinite(acc1) || Math.Abs(acc1) > 1e12 ||
                    !double.IsFinite(acc2) || Math.Abs(acc2) > 1e12 || !double.IsFinite(acc3) || Math.Abs(acc3) > 1e12)
                {
                    acc0 = 1.4142135 + seed;
                    acc1 = 2.7182818;
                    acc2 = 3.1415926;
                    acc3 = 1.6180339;
                }
                buf[i] = acc0;
                buf[i + 8] = acc1;
                buf[i + 16] = acc2;
                buf[i + 24] = acc3;
                passFlops += 12;

                if (intensityPct < 99 && (i & 16383) == 0 && sliceSw.Elapsed.TotalMilliseconds >= activeMsTarget)
                {
                    Thread.Sleep((int)Math.Clamp(Math.Round(40.0 - activeMsTarget), 1, 35));
                    sliceSw.Restart();
                }
            }
            Interlocked.Add(ref totalFlops, passFlops);
        }
    }
}
