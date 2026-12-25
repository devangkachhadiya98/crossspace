using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace CrossSpace.App.Services;

/// <summary>
/// TDR-Safe Direct3D 11 HLSL Compute Shader Stress Engine.
/// Pipelines micro-batches across a 3-slot ID3D11Query ring buffer so the GPU stays saturated
/// well below Windows's 2-second WDDM TDR limit.
/// </summary>
public static class GpuComputeStress
{
    private const string ComputeShaderHlsl = @"
RWStructuredBuffer<float4> OutBuf : register(u0);

cbuffer StressParams : register(b0)
{
    uint Seed;
    uint InnerLoops;
    uint Mask;
    uint Offset;
};

[numthreads(256, 1, 1)]
void CSMain(uint3 tid : SV_DispatchThreadID)
{
    uint idx = (tid.x + Offset) & Mask;
    float4 a = OutBuf[idx] + float4(
        (float)((tid.x ^ Seed) & 1023u) * 0.0009765625f + 0.12345f,
        1.41421356f,
        2.71828182f,
        3.14159265f);
    float4 b = a.yzwx * 0.91f + 0.33f;
    float4 c = a.zwxy * 0.87f + 0.55f;
    float4 d = a.wxyz * 0.93f + 0.77f;

    [loop]
    for (uint i = 0; i < InnerLoops; i++)
    {
        a = mad(a, float4(0.99991f, 1.00007f, 0.99983f, 1.00011f), b * 0.0002f);
        b = mad(b, float4(1.00005f, 0.99993f, 1.00009f, 0.99989f), c * 0.0002f);
        c = mad(rsqrt(abs(a) + 0.001f), float4(0.70710678f, 0.8660254f, 0.5773502f, 0.9396926f), c * 0.9995f);
        d = mad(sin(b), cos(c), d * 0.9997f);
    }

    float4 res = (a + b + c + d) * 0.25f;
    if (any(isnan(res) || isinf(res) || abs(res) > 1e18f))
        res = float4(0.5f, 0.5f, 0.5f, 0.5f);

    OutBuf[idx] = res;
}";

    [StructLayout(LayoutKind.Sequential)]
    private struct StressParamsData
    {
        public uint Seed;
        public uint InnerLoops;
        public uint Mask;
        public uint Offset;
    }

    public static Task RunStressAsync(
        int intensityPct,
        bool targetIntegratedGpu,
        string logDir,
        Action<string> onAdapterBound,
        CancellationToken token,
        Action<long>? onFlopsRetired = null)
    {
        intensityPct = Math.Clamp(intensityPct, 20, 100);
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var gpuThread = new Thread(() =>
        {
            int scaleDownShift = 0;
            int consecutiveFailures = 0;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    bool needsRecreate;
                    try
                    {
                        needsRecreate = RunDeviceSession(intensityPct, targetIntegratedGpu, scaleDownShift, logDir, onAdapterBound, onFlopsRetired, token);
                        if (needsRecreate)
                        {
                            consecutiveFailures++;
                            scaleDownShift = Math.Min(3, scaleDownShift + 1);
                        }
                        else
                        {
                            consecutiveFailures = 0;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        try
                        {
                            File.AppendAllText(Path.Combine(logDir, "gpu_stress.log"),
                                string.Create(CultureInfo.InvariantCulture, $"{DateTime.Now:HH:mm:ss} Session error: {ex.Message}{Environment.NewLine}"));
                        }
                        catch { }
                        consecutiveFailures++;
                        scaleDownShift = Math.Min(3, scaleDownShift + 1);
                        needsRecreate = true;
                    }

                    if (!needsRecreate || token.IsCancellationRequested || consecutiveFailures >= 5)
                    {
                        if (consecutiveFailures >= 5)
                        {
                            try
                            {
                                File.AppendAllText(Path.Combine(logDir, "gpu_stress.log"),
                                    string.Create(CultureInfo.InvariantCulture, $"{DateTime.Now:HH:mm:ss} Aborting GPU stress after 5 consecutive failures.{Environment.NewLine}"));
                            }
                            catch { }
                        }
                        break;
                    }
                    Thread.Sleep(250);
                }
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
            Priority = ThreadPriority.Highest,
            Name = "CrossSpace_D3D11GpuFeeder"
        };

        gpuThread.Start();
        return tcs.Task;
    }

    private static bool RunDeviceSession(
        int intensityPct,
        bool targetIntegratedGpu,
        int scaleDownShift,
        string logDir,
        Action<string> onAdapterBound,
        Action<long>? onFlopsRetired,
        CancellationToken token)
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        IDXGIAdapter1? chosenAdapter = null;
        string chosenName = "Default GPU";
        nuint bestVram = 0;

        for (uint i = 0; factory.EnumAdapters1(i, out var adapter).Success; i++)
        {
            var desc = adapter.Description1;
            string adpName = desc.Description.Trim('\0', ' ');
            if ((desc.Flags & AdapterFlags.Software) != 0 || adpName.Contains("Basic Render", StringComparison.OrdinalIgnoreCase))
            {
                adapter.Dispose();
                continue;
            }

            if (targetIntegratedGpu)
            {
                bool isIntelIgpu = desc.VendorId == 0x8086 && !adpName.Contains("Arc A7", StringComparison.OrdinalIgnoreCase);
                bool isNonNvidiaIntegrated = desc.VendorId != 0x10DE && desc.DedicatedVideoMemory <= 1024UL * 1024UL * 1024UL;
                if (isIntelIgpu || (chosenAdapter == null && isNonNvidiaIntegrated))
                {
                    chosenAdapter?.Dispose();
                    chosenAdapter = adapter;
                    chosenName = adpName;
                    if (isIntelIgpu)
                        break;
                }
                else
                {
                    adapter.Dispose();
                }
            }
            else
            {
                bool isNvidia = desc.VendorId == 0x10DE;
                if (isNvidia || desc.DedicatedVideoMemory > bestVram)
                {
                    chosenAdapter?.Dispose();
                    chosenAdapter = adapter;
                    chosenName = adpName;
                    bestVram = desc.DedicatedVideoMemory;
                    if (isNvidia)
                        break;
                }
                else
                {
                    adapter.Dispose();
                }
            }
        }

        using (chosenAdapter)
        {
            onAdapterBound(chosenName);

            FeatureLevel[] levels = { FeatureLevel.Level_11_0 };
            D3D11.D3D11CreateDevice(
                chosenAdapter,
                chosenAdapter != null ? DriverType.Unknown : DriverType.Hardware,
                DeviceCreationFlags.None,
                levels,
                out ID3D11Device device,
                out ID3D11DeviceContext context).CheckError();

            using (device)
            using (context)
            {
                byte[] hlslBytes = Encoding.ASCII.GetBytes(ComputeShaderHlsl);
                _ = Compiler.Compile(
                    hlslBytes,
                    null!,
                    null!,
                    "CSMain",
                    "StressCS.hlsl",
                    "cs_5_0",
                    ShaderFlags.OptimizationLevel3,
                    EffectFlags.None,
                    out Blob codeBlob,
                    out Blob errorBlob);

                if (codeBlob == null)
                {
                    string err = errorBlob != null ? errorBlob.AsString() : "HLSL compile failed";
                    errorBlob?.Dispose();
                    throw new InvalidOperationException(err);
                }
                errorBlob?.Dispose();

                using var shader = CreateShaderAndDisposeBlob(device, codeBlob);

                const uint elemCount = 2_097_152u;
                var bufDesc = new BufferDescription(
                    elemCount * 16u,
                    BindFlags.UnorderedAccess,
                    ResourceUsage.Default,
                    CpuAccessFlags.None,
                    ResourceOptionFlags.BufferStructured,
                    16u);
                using var uavBuffer = device.CreateBuffer(bufDesc);

                var uavDesc = new UnorderedAccessViewDescription
                {
                    Format = Format.Unknown,
                    ViewDimension = UnorderedAccessViewDimension.Buffer,
                    Buffer = new BufferUnorderedAccessView
                    {
                        FirstElement = 0,
                        NumElements = elemCount,
                        Flags = BufferUnorderedAccessViewFlags.None
                    }
                };
                using var uav = device.CreateUnorderedAccessView(uavBuffer, uavDesc);

                var cbDesc = new BufferDescription(16u, BindFlags.ConstantBuffer, ResourceUsage.Default);
                using var constantBuffer = device.CreateBuffer(cbDesc);

                const int ringSize = 3;
                var ring = new ID3D11Query[ringSize];
                var slotStartMs = new long[ringSize];

                try
                {
                    for (int q = 0; q < ringSize; q++)
                    {
                        ring[q] = device.CreateQuery(new QueryDescription(QueryType.Event));
                    }

                    context.CSSetShader(shader);
                    context.CSSetUnorderedAccessViews(0, new[] { uav });
                    context.CSSetConstantBuffers(0, new[] { constantBuffer });

                    uint divisor = 1u << Math.Clamp(scaleDownShift, 0, 3);
                    uint baseInnerLoops = targetIntegratedGpu
                        ? (intensityPct >= 90 ? 180u : intensityPct >= 70 ? 120u : 70u)
                        : (intensityPct >= 90 ? 480u : intensityPct >= 70 ? 320u : 180u);
                    uint baseThreadGroups = targetIntegratedGpu
                        ? (intensityPct >= 90 ? 512u : intensityPct >= 70 ? 384u : 256u)
                        : (intensityPct >= 90 ? 2048u : intensityPct >= 70 ? 1536u : 1024u);
                    uint innerLoops = Math.Max(16u, baseInnerLoops / divisor);
                    uint threadGroups = Math.Max(64u, baseThreadGroups / divisor);
                    const int dispatchesPerBatch = 2;

                    uint batchIndex = 0;
                    var sw = Stopwatch.StartNew();

                    while (!token.IsCancellationRequested)
                    {
                        int slot = (int)(batchIndex % ringSize);

                        if (batchIndex >= ringSize - 1)
                        {
                            int waitSlot = (int)((batchIndex + 1) % ringSize);
                            var waitSw = Stopwatch.StartNew();
                            int pollIter = 0;

                            while (!token.IsCancellationRequested)
                            {
                                if (device.DeviceRemovedReason.Failure)
                                {
                                    File.AppendAllText(Path.Combine(logDir, "gpu_stress.log"),
                                        string.Create(CultureInfo.InvariantCulture, $"{DateTime.Now:HH:mm:ss} DeviceRemoved ({device.DeviceRemovedReason.Code:X8}) - recreating session{Environment.NewLine}"));
                                    return true;
                                }

                                if (context.GetData(ring[waitSlot], out int eventDone) && eventDone != 0)
                                {
                                    long flopsThisBatch = (long)threadGroups * 256L * innerLoops * 40L * dispatchesPerBatch;
                                    onFlopsRetired?.Invoke(flopsThisBatch);

                                    long pipelineSpanMs = Math.Max(1, sw.ElapsedMilliseconds - slotStartMs[waitSlot]);
                                    if (intensityPct >= 95 && (batchIndex & 7u) == 7u)
                                    {
                                        if (pipelineSpanMs < 32 && innerLoops < 2400u)
                                            innerLoops = Math.Min(2400u, (uint)(innerLoops * 5 / 4));
                                        else if (pipelineSpanMs > 110 && innerLoops > 120u)
                                            innerLoops = Math.Max(120u, (uint)(innerLoops * 3 / 4));
                                    }
                                    break;
                                }

                                if (waitSw.ElapsedMilliseconds > 1600)
                                {
                                    File.AppendAllText(Path.Combine(logDir, "gpu_stress.log"),
                                        string.Create(CultureInfo.InvariantCulture, $"{DateTime.Now:HH:mm:ss} Query timeout >1600ms - scaling down & recreating{Environment.NewLine}"));
                                    return true;
                                }

                                pollIter++;
                                if (pollIter <= 8)
                                    Thread.SpinWait(32);
                                else
                                    Thread.Sleep(1);
                            }
                        }

                        long submitMs = sw.ElapsedMilliseconds;
                        slotStartMs[slot] = submitMs;

                        var cbData = new StressParamsData
                        {
                            Seed = batchIndex + 1u,
                            InnerLoops = innerLoops,
                            Mask = elemCount - 1u,
                            Offset = (batchIndex * 262144u) & (elemCount - 1u)
                        };
                        context.UpdateSubresource(cbData, constantBuffer);

                        for (int d = 0; d < dispatchesPerBatch; d++)
                        {
                            context.Dispatch(threadGroups, 1, 1);
                        }
                        context.End(ring[slot]);
                        context.Flush();
                        batchIndex++;

                        if (intensityPct < 98 && !token.IsCancellationRequested)
                        {
                            var dutySw = Stopwatch.StartNew();
                            while (!token.IsCancellationRequested && dutySw.ElapsedMilliseconds < 500)
                            {
                                if (context.GetData(ring[slot], out int doneNow) && doneNow != 0)
                                    break;
                                Thread.Sleep(1);
                            }
                            long activeMs = Math.Max(2, sw.ElapsedMilliseconds - submitMs);
                            int sleepMs = (int)Math.Clamp(activeMs * (100 - intensityPct) / Math.Max(20, intensityPct), 1, 80);
                            Thread.Sleep(sleepMs);
                        }
                    }
                }
                finally
                {
                    for (int q = 0; q < ringSize; q++)
                    {
                        ring[q]?.Dispose();
                    }
                }
            }
        }

        return false;
    }

    private static ID3D11ComputeShader CreateShaderAndDisposeBlob(ID3D11Device device, Blob codeBlob)
    {
        using (codeBlob)
        {
            return device.CreateComputeShader(codeBlob.AsBytes());
        }
    }
}
