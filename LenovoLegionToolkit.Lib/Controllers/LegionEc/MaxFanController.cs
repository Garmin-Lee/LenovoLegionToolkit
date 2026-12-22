using System;
using System.Threading;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib.Resources;
using LenovoLegionToolkit.Lib.System;
using LenovoLegionToolkit.Lib.System.Management;
using LenovoLegionToolkit.Lib.Utils;
using NeoSmart.AsyncLock;

namespace LenovoLegionToolkit.Lib.Controllers.LegionEc;

/// <summary>
/// Keeps both fans at 100% PWM on 83FD / NSCN32WW / EC 1.32.
///
/// A manual fan target above 55 is clamped to 55 (5500 RPM). That target loads 100% PWM, but the
/// fans really spin at ~7000 RPM, so the firmware's feedback loop keeps lowering the duty until the
/// target is written again. Setting the "hold PWM" flag after loading the target stops that loop, so
/// the speed no longer depends on how often, or how quickly, WMI requests get through.
/// </summary>
public sealed class MaxFanController
{
    private readonly record struct Status(byte Pwm1, byte Pwm2, bool Held1, bool Held2)
    {
        public bool IsHeld => Held1 && Held2;
        public bool IsAnyHeld => Held1 || Held2;
        public bool IsFullDuty => Pwm1 >= 100 && Pwm2 >= 100;
    }

    private const byte HoldMask = 0x40;
    private const ushort Fan1Pwm = 0x0502;
    private const ushort Fan1Flags = 0x0506;
    private const ushort Fan2Pwm = 0x0529;
    private const ushort Fan2Flags = 0x052D;

    private const int MaxTarget = 75;
    // Calibrated on this machine: ~5500 / 5400 RPM. Used as a step down before automatic control.
    private const int HandoffTarget = 43;
    private const int AutomaticTarget = 0;

    // Held for its lifetime by the standalone LegionControl fan session.
    private const string LegacySessionMutex = @"Global\LegionFanWmiTest.Session.v1";

    private static readonly TimeSpan WmiTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(3);

    private readonly AsyncLock _lock = new();

    private LegionEcChannel? _channel;
    private Task? _loop;
    private volatile bool _requested;
    private volatile bool _curveRequested;
    private volatile bool _engaged;

    /// <summary>The manual lock only, not the fan curve.</summary>
    public bool IsRequested => _requested;

    private bool IsWanted => _requested || _curveRequested;

    public Task<bool> IsSupportedAsync() => LegionEcSupport.IsSupportedAsync();

    /// <summary>Clears a hold left behind by a crash, so the fans follow temperature again.</summary>
    public async Task RecoverAsync()
    {
        if (!await IsSupportedAsync().ConfigureAwait(false) || !PawnIOHelper.IsPawnIOServiceRunning())
            return;

        using (await _lock.LockAsync().ConfigureAwait(false))
        {
            if (IsWanted || _engaged)
                return;

            var status = await Task.Run(() => GetStatus()).ConfigureAwait(false);
            if (!status.IsAnyHeld)
                return;

            Log.Instance.Trace($"Found a leftover fan hold, releasing. [status={status}]");
            _engaged = true;
            EnsureLoop();
        }
    }

    public Task SetAsync(bool enabled) => SetAsync(enabled, false);

    /// <summary>Requested by the fan curve. The fans stay at full speed while either request is active.</summary>
    public Task SetCurveBoostAsync(bool enabled) => SetAsync(enabled, true);

    private async Task SetAsync(bool enabled, bool curve)
    {
        if (enabled && Mutex.TryOpenExisting(LegacySessionMutex, out var legacy))
        {
            legacy.Dispose();
            throw new InvalidOperationException(Resource.LegionEc_LegacyAppRunning);
        }

        if (enabled && !await IsSupportedAsync().ConfigureAwait(false))
            throw new NotSupportedException("Maximum fan speed lock is not supported on this device.");

        using (await _lock.LockAsync().ConfigureAwait(false))
        {
            if (curve)
                _curveRequested = enabled;
            else
                _requested = enabled;

            try
            {
                await ReconcileAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Transient WMI or EC contention: the loop keeps retrying towards the requested state.
                Log.Instance.Trace($"Max fan request not completed yet, retrying in background. [enabled={enabled}, curve={curve}]", ex);
            }

            if (IsWanted || _engaged)
                EnsureLoop();
        }
    }

    /// <summary>Used on app exit. Gives up after a while so that exiting never hangs.</summary>
    public async Task ShutdownAsync()
    {
        if (!IsWanted && !_engaged)
            return;

        _requested = false;
        _curveRequested = false;

        for (var attempt = 0; attempt < 3 && _engaged; attempt++)
        {
            try
            {
                using (await _lock.LockAsync().ConfigureAwait(false))
                    await ReconcileAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Instance.Trace($"Failed to release fans on exit. [attempt={attempt}]", ex);
            }
        }
    }

    /// <summary>Windows is shutting down: only the quick EC part, no WMI.</summary>
    public void ReleaseHoldNow()
    {
        if (!_engaged)
            return;

        _requested = false;
        _curveRequested = false;
        SetHold(false);
    }

    private LegionEcChannel Channel => _channel ??= new LegionEcChannel();

    private void EnsureLoop()
    {
        if (_loop is null || _loop.IsCompleted)
            _loop = Task.Run(LoopAsync);
    }

    private async Task LoopAsync()
    {
        while (true)
        {
            var delay = CheckInterval;

            await Task.Delay(delay).ConfigureAwait(false);

            using (await _lock.LockAsync().ConfigureAwait(false))
            {
                try
                {
                    await ReconcileAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log.Instance.Trace($"Max fan check failed, will retry. [requested={_requested}, curve={_curveRequested}, engaged={_engaged}]", ex);
                    delay = RetryInterval;
                }

                if (!IsWanted && !_engaged)
                {
                    _loop = null;
                    return;
                }
            }

            if (delay > CheckInterval)
                await Task.Delay(delay - CheckInterval).ConfigureAwait(false);
        }
    }

    private async Task ReconcileAsync()
    {
        // On battery the fans go back to automatic control; the lock returns with AC power.
        if (IsWanted && IsOnAc())
            await EngageAsync().ConfigureAwait(false);
        else if (_engaged)
            await ReleaseAsync().ConfigureAwait(false);
    }

    private async Task EngageAsync()
    {
        var status = await Task.Run(() => GetStatus()).ConfigureAwait(false);

        if (_engaged && status is { IsHeld: true, IsFullDuty: true })
            return;

        Log.Instance.Trace($"Applying fan lock. [engaged={_engaged}, status={status}]");

        // Set first: if anything below fails, the release path must still run.
        _engaged = true;

        // Reloading the target restores 100% duty, even while the hold flag is set.
        if (!status.IsFullDuty || !status.IsHeld)
        {
            await SetTargetAsync(MaxTarget).ConfigureAwait(false);
            await Task.Delay(300).ConfigureAwait(false);
        }

        await Task.Run(() => SetHold(true)).ConfigureAwait(false);
    }

    private async Task ReleaseAsync()
    {
        Log.Instance.Trace($"Releasing fan lock.");

        await Task.Run(() => SetHold(false)).ConfigureAwait(false);

        try
        {
            if (IsOnAc())
            {
                await SetTargetAsync(HandoffTarget).ConfigureAwait(false);
                await Task.Delay(1000).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            // The step down is cosmetic and must never prevent automatic control.
            Log.Instance.Trace($"Fan step down failed.", ex);
        }

        await SetTargetAsync(AutomaticTarget).ConfigureAwait(false);

        _engaged = false;
    }

    private static async Task SetTargetAsync(int value)
    {
        await WMI.LenovoOtherMethod.SetFeatureValueAsync(CapabilityID.CpuCurrentFanSpeed, value).WaitAsync(WmiTimeout).ConfigureAwait(false);
        await WMI.LenovoOtherMethod.SetFeatureValueAsync(CapabilityID.GpuCurrentFanSpeed, value).WaitAsync(WmiTimeout).ConfigureAwait(false);
    }

    private Status GetStatus() => new(
        Channel.Read(Fan1Pwm),
        Channel.Read(Fan2Pwm),
        (Channel.Read(Fan1Flags) & HoldMask) != 0,
        (Channel.Read(Fan2Flags) & HoldMask) != 0);

    private void SetHold(bool hold)
    {
        // Attempt the second fan even if the first one fails, then report.
        try
        {
            Channel.Update(Fan1Flags, hold ? HoldMask : (byte)0, HoldMask);
        }
        finally
        {
            Channel.Update(Fan2Flags, hold ? HoldMask : (byte)0, HoldMask);
        }
    }

    internal static bool IsOnAc() => global::System.Windows.Forms.SystemInformation.PowerStatus.PowerLineStatus != global::System.Windows.Forms.PowerLineStatus.Offline;
}
