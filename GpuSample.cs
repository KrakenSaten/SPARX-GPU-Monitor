namespace Sparx.GpuMonitor;

/// <summary>
/// One parsed nvidia-smi telemetry sample. Null members mean the field was
/// unavailable or not supported by the current driver/GPU (nvidia-smi
/// reports "[N/A]" for those) and must be treated gracefully everywhere.
/// </summary>
public sealed record GpuSample
{
    public required DateTimeOffset Timestamp { get; init; }
    public string? GpuName { get; init; }
    public double? ClockGpuMhz { get; init; }
    public double? ClockMemMhz { get; init; }
    public double? UtilizationGpuPct { get; init; }
    public double? UtilizationMemPct { get; init; }
    public double? TemperatureC { get; init; }
    public double? PowerDrawW { get; init; }
    public double? PowerLimitW { get; init; }
    public double? MemoryUsedMib { get; init; }
    public double? MemoryTotalMib { get; init; }
    public string? PerfState { get; init; }
}
