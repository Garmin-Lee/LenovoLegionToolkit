using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib.Settings;
using LenovoLegionToolkit.Lib.System.Management;
using LenovoLegionToolkit.Lib.Utils;

namespace LenovoLegionToolkit.Lib.Controllers.LegionEc;

/// <summary>
/// Adds a step above the firmware's 5500 RPM limit to the Custom Mode fan curve.
///
/// The firmware always gets a curve capped at its own top level. While the CPU or GPU is at or above
/// the temperature of the first point set to <see cref="FanTable.BoostLevel"/>, this controller asks
/// <see cref="MaxFanController"/> for full speed, then hands the fans back to the firmware curve.
/// </summary>
public sealed class FanCurveBoostController(GodModeSettings settings, MaxFanController maxFanController)
{
    private const int GodModeValue = (int)PowerModeState.GodMode + 1;
    private const byte CpuSensorId = 4;
    private const byte GpuSensorId = 5;
    private const int HysteresisCelsius = 8;

    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan WmiTimeout = TimeSpan.FromSeconds(15);
    // Ignore short CPU temperature spikes, and do not let the fans go up and down around the threshold.
    private static readonly TimeSpan EngageDelay = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ReleaseDelay = TimeSpan.FromSeconds(20);

    private readonly CancellationTokenSource _cts = new();

    private Task? _loop;
    private (ushort[] Cpu, ushort[] Gpu)? _temperatures;
    private bool _boosting;
    private long? _hotSince;
    private long? _coolSince;

    public async Task StartAsync()
    {
        if (_loop is not null || !await maxFanController.IsSupportedAsync().ConfigureAwait(false))
            return;

        // Full speed may have been taken over from before a restart.
        _boosting = maxFanController.IsCurveBoostRequested;
        _loop = Task.Run(() => LoopAsync(_cts.Token));
    }

    public void Cancel() => _cts.Cancel();

    public async Task StopAsync()
    {
        Cancel();

        if (_loop is not null)
            await _loop.WaitAsync(WmiTimeout).ConfigureAwait(false);
    }

    private async Task LoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                var boost = await EvaluateAsync().ConfigureAwait(false);

                if (boost != _boosting && !token.IsCancellationRequested)
                {
                    await maxFanController.SetCurveBoostAsync(boost).ConfigureAwait(false);
                    _boosting = boost;
                }
            }
            catch (Exception ex)
            {
                // Transient WMI contention: keep the current state and try again.
                Log.Instance.Trace($"Fan curve boost check failed, will retry. [boosting={_boosting}]", ex);
            }

            try
            {
                await Task.Delay(PollInterval, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task<bool> EvaluateAsync()
    {
        var point = GetFirstBoostPoint();

        if (point < 0 || !MaxFanController.IsOnAc() ||
            await WMI.LenovoGameZoneData.GetSmartFanModeAsync().WaitAsync(WmiTimeout).ConfigureAwait(false) != GodModeValue)
        {
            _hotSince = _coolSince = null;
            return false;
        }

        var (cpuTemperatures, gpuTemperatures) = _temperatures ??= await ReadTemperaturePointsAsync().ConfigureAwait(false);
        var cpuThreshold = cpuTemperatures[point];
        var gpuThreshold = gpuTemperatures[point];

        var cpu = await ReadTemperatureAsync(CapabilityID.CpuCurrentTemperature).ConfigureAwait(false);
        // Reads as 0 while the discrete GPU is powered off, which counts as cool.
        var gpu = await ReadTemperatureAsync(CapabilityID.GpuCurrentTemperature).ConfigureAwait(false);

        if (cpu < 1)
            throw new InvalidOperationException($"Invalid CPU temperature. [cpu={cpu}]");

        var now = Environment.TickCount64;

        if (!_boosting)
        {
            _coolSince = null;

            if (cpu < cpuThreshold && gpu < gpuThreshold)
            {
                _hotSince = null;
                return false;
            }

            _hotSince ??= now;
            if (now - _hotSince < EngageDelay.TotalMilliseconds)
                return false;

            Log.Instance.Trace($"Fan curve boost on. [cpu={cpu}/{cpuThreshold}, gpu={gpu}/{gpuThreshold}]");
            return true;
        }

        _hotSince = null;

        if (cpu > cpuThreshold - HysteresisCelsius || gpu > gpuThreshold - HysteresisCelsius)
        {
            _coolSince = null;
            return true;
        }

        _coolSince ??= now;
        if (now - _coolSince < ReleaseDelay.TotalMilliseconds)
            return true;

        Log.Instance.Trace($"Fan curve boost off. [cpu={cpu}/{cpuThreshold}, gpu={gpu}/{gpuThreshold}]");
        return false;
    }

    private int GetFirstBoostPoint()
    {
        var store = settings.Store;

        // Fan full speed overrides the curve.
        if (!store.Presets.TryGetValue(store.ActivePresetId, out var preset) || preset.FanFullSpeed == true || preset.FanTable is not { } table)
            return -1;

        return Array.FindIndex(table.GetTable(), level => level >= FanTable.BoostLevel);
    }

    private static async Task<(ushort[] Cpu, ushort[] Gpu)> ReadTemperaturePointsAsync()
    {
        var data = (await WMI.LenovoFanTableData.ReadAsync().WaitAsync(WmiTimeout).ConfigureAwait(false))
            .Where(d => d.mode == GodModeValue)
            .ToArray();

        var cpu = data.First(d => d.sensorId == CpuSensorId).sensorTableData;
        var gpu = data.First(d => d.sensorId == GpuSensorId).sensorTableData;

        if (cpu.Length != 10 || gpu.Length != 10)
            throw new InvalidOperationException("Unexpected fan table temperatures.");

        Log.Instance.Trace($"Fan curve temperatures. [cpu={string.Join(",", cpu)}, gpu={string.Join(",", gpu)}]");
        return (cpu, gpu);
    }

    private static Task<int> ReadTemperatureAsync(CapabilityID id) =>
        WMI.LenovoOtherMethod.GetFeatureValueAsync(id).WaitAsync(WmiTimeout);
}
