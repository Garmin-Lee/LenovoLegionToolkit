using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using LenovoLegionToolkit.Lib.Listeners;
using LenovoLegionToolkit.Lib.Resources;
using LenovoLegionToolkit.Lib.Settings;
using LenovoLegionToolkit.Lib.Utils;
using NeoSmart.AsyncLock;

namespace LenovoLegionToolkit.Lib.Controllers.LegionEc;

/// <summary>
/// Drives the power button color and the rear port lights of 83FD / NSCN32WW.
///
/// The firmware has no separate color control. It has a factory bitmap (0x09E0..0x09E2) that takes
/// over all indicators at once, so the Caps, Num, Fn and charging lights have to be mirrored too.
/// </summary>
public sealed class IndicatorLightController
{
    private const byte TakeoverBit = 0x01;
    private const ushort PerformanceMode = 0x040B;
    private const ushort FnLockState = 0x041C;

    // The bitmap byte holding the takeover bit goes last.
    private static readonly ushort[] FrameOrder = [0x09E1, 0x09E2, 0x09E0];
    private static readonly Dictionary<ushort, byte> FrameMasks = new() { [0x09E0] = 0x1B, [0x09E1] = 0x4C, [0x09E2] = 0x31 };

    // Pins to put back afterwards. The firmware recomputes the power color itself, so its pins
    // are deliberately not listed.
    private static readonly (ushort Address, byte Mask)[] RestoredPins =
    [
        (0x163D, 0xFF), (0x1648, 0xFF), (0x1618, 0xFF), (0x1D0B, 0x42), (0x1D0E, 0x04),
        (0x1606, 0x20), (0x1608, 0x01), (0x1602, 0x01), (0x1D01, 0x42), (0x1D00, 0x04)
    ];

    // Held for its lifetime by the standalone LegionControl lighting session.
    private const string LegacySessionMutex = @"Global\LegionPowerLed.Session.v1";

    private readonly IndicatorLightSettings _settings;
    private readonly AsyncLock _lock = new();

    private CancellationTokenSource? _cts;
    private Task? _task;
    private LegionEcChannel? _active;
    private volatile bool _fnLock;
    private long _fnLockChangedAt;

    public IndicatorLightController(IndicatorLightSettings settings, SpecialKeyListener specialKeyListener)
    {
        _settings = settings;

        specialKeyListener.Changed += (_, e) =>
        {
            if (e.SpecialKey is not (SpecialKey.FnLockOn or SpecialKey.FnLockOff))
                return;

            _fnLock = e.SpecialKey == SpecialKey.FnLockOn;
            Interlocked.Exchange(ref _fnLockChangedAt, Environment.TickCount64);
        };
    }

    public Task<bool> IsSupportedAsync() => LegionEcSupport.IsSupportedAsync();

    public (IndicatorLightColor Color, bool PortsEnabled) Get() => (_settings.Store.Color, _settings.Store.PortsEnabled);

    public async Task SetAsync(IndicatorLightColor color, bool portsEnabled)
    {
        using (await _lock.LockAsync().ConfigureAwait(false))
        {
            if (color != IndicatorLightColor.Firmware)
                ThrowIfLegacyAppIsRunning();

            _settings.Store.Color = color;
            _settings.Store.PortsEnabled = portsEnabled;
            _settings.SynchronizeStore();

            await ApplyAsync().ConfigureAwait(false);
        }
    }

    public async Task StartAsync()
    {
        if (!await IsSupportedAsync().ConfigureAwait(false) || !PawnIOHelper.IsPawnIOServiceRunning())
            return;

        using (await _lock.LockAsync().ConfigureAwait(false))
        {
            ThrowIfLegacyAppIsRunning();
            await ApplyAsync().ConfigureAwait(false);
        }
    }

    public async Task StopAsync()
    {
        using (await _lock.LockAsync().ConfigureAwait(false))
            await StopLoopAsync().ConfigureAwait(false);
    }

    /// <summary>Windows is shutting down: only return control to the firmware.</summary>
    public void ReleaseNow()
    {
        if (_active is not { } channel)
            return;

        _cts?.Cancel();
        channel.Update(0x09E0, 0, TakeoverBit);
    }

    private async Task ApplyAsync()
    {
        if (_settings.Store.Color == IndicatorLightColor.Firmware)
        {
            await StopLoopAsync().ConfigureAwait(false);

            // Left over from a crash.
            if (_settings.Store.Original is not null)
            {
                await Task.Run(() =>
                {
                    using var channel = new LegionEcChannel();
                    Release(channel);
                }).ConfigureAwait(false);
            }

            return;
        }

        // A running loop picks up new settings by itself.
        if (_task is { IsCompleted: false })
            return;

        var cts = new CancellationTokenSource();
        _cts = cts;
        _task = Task.Factory.StartNew(() => Loop(cts.Token), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private async Task StopLoopAsync()
    {
        if (_task is not { } task)
            return;

        _cts?.Cancel();
        await task.ConfigureAwait(false);
        _task = null;
    }

    private void Loop(CancellationToken token)
    {
        using var locks = new LockKeySampler();
        LegionEcChannel? channel = null;

        try
        {
            Dictionary<ushort, byte>? original = null;
            Dictionary<ushort, byte>? applied = null;
            var failures = 0;
            byte mode = 0;
            long nextFnLock = 0, nextMode = 0, nextHealth = 0;

            while (!token.IsCancellationRequested)
            {
                try
                {
                    channel ??= new LegionEcChannel();
                    original ??= Capture(channel);
                    _active = channel;

                    var now = Environment.TickCount64;

                    if (now >= nextFnLock)
                    {
                        // Events are faster, but can be missed.
                        if (now - Interlocked.Read(ref _fnLockChangedAt) > 500)
                            _fnLock = (channel.Read(FnLockState) & 0x80) != 0;
                        nextFnLock = now + 1000;
                    }

                    if (now >= nextMode)
                    {
                        if (applied is null || _settings.Store.Color == IndicatorLightColor.PowerMode)
                            mode = channel.Read(PerformanceMode);
                        nextMode = now + 1000;
                    }

                    if (now >= nextHealth)
                    {
                        // Sleep and some firmware events end the takeover.
                        if (applied is not null && (channel.Read(0x09E0) & TakeoverBit) == 0)
                            applied = null;
                        nextHealth = now + 4000;
                    }

                    var frame = BuildFrame(original, locks.CapsLock, locks.NumLock, _fnLock, mode);

                    foreach (var address in FrameOrder)
                    {
                        if (applied is not null && applied[address] == frame[address])
                            continue;

                        channel.Update(address, frame[address], FrameMasks[address]);
                    }

                    applied = frame;
                    failures = 0;

                    locks.WaitForChange(25);
                }
                catch (Exception ex)
                {
                    failures++;
                    applied = null;

                    Log.Instance.Trace($"Indicator lights update failed, retrying. [failures={failures}]", ex);

                    token.WaitHandle.WaitOne(Math.Min(500 * failures, 5000));
                }
            }

            if (channel is not null && original is not null)
                Release(channel);
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Indicator lights could not be handed back.", ex);
        }
        finally
        {
            _active = null;
            channel?.Dispose();
        }
    }

    private Dictionary<ushort, byte> Capture(LegionEcChannel channel)
    {
        if ((channel.Read(0x09E0) & TakeoverBit) != 0)
        {
            // Interrupted takeover: the pins no longer show the firmware's own state.
            if (_settings.Store.Original is { } saved)
                return saved;

            channel.Update(0x09E0, 0, TakeoverBit);
            Thread.Sleep(300);
        }

        var original = FrameOrder.Concat(RestoredPins.Select(p => p.Address)).ToDictionary(a => a, channel.Read);
        _settings.Store.Original = original;
        _settings.SynchronizeStore();
        return original;
    }

    private void Release(LegionEcChannel channel)
    {
        if (_settings.Store.Original is not { } original)
            return;

        channel.Update(0x09E0, 0, TakeoverBit);

        foreach (var address in FrameOrder)
            channel.Update(address, address == 0x09E0 ? (byte)(original[address] & ~TakeoverBit) : original[address], FrameMasks[address]);

        foreach (var (address, mask) in RestoredPins)
            channel.Update(address, original[address], mask);

        _settings.Store.Original = null;
        _settings.SynchronizeStore();
    }

    private Dictionary<ushort, byte> BuildFrame(Dictionary<ushort, byte> original, bool capsLock, bool numLock, bool fnLock, byte mode)
    {
        var (red, green, blue) = _settings.Store.Color switch
        {
            IndicatorLightColor.White => (true, true, true),
            IndicatorLightColor.Red => (true, false, false),
            IndicatorLightColor.Green => (false, true, false),
            IndicatorLightColor.Blue => (false, false, true),
            IndicatorLightColor.Purple => (true, false, true),
            IndicatorLightColor.Cyan => (false, true, true),
            IndicatorLightColor.Yellow => (true, true, false),
            IndicatorLightColor.PowerMode => (mode >> 5) switch
            {
                0 => (true, true, true),
                1 => (true, false, false),
                2 => (false, false, true),
                _ => (true, false, true)
            },
            _ => (false, false, false)
        };

        uint bits = TakeoverBit;

        void Set(int bit, bool on)
        {
            if (on)
                bits |= 1u << bit;
        }

        Set(1, blue);
        Set(10, red);
        Set(11, green);
        Set(14, numLock);
        Set(16, capsLock);
        Set(20, fnLock);
        Set(21, _settings.Store.PortsEnabled);

        // Charging light: 3 = full, 4 = charging.
        var power = SystemInformation.PowerStatus;
        if (power.BatteryLifePercent is >= 0 and <= 1)
        {
            if (power.PowerLineStatus == PowerLineStatus.Online)
                Set(power.BatteryLifePercent >= 0.9f ? 3 : 4, true);
        }
        else
        {
            Set(3, (original[0x1606] & 0x20) != 0);
            Set(4, (original[0x1608] & 0x01) != 0);
        }

        return FrameMasks.ToDictionary(m => m.Key, m => (byte)((bits >> (8 * (m.Key - 0x09E0))) & m.Value));
    }

    private static void ThrowIfLegacyAppIsRunning()
    {
        if (!Mutex.TryOpenExisting(LegacySessionMutex, out var legacy))
            return;

        legacy.Dispose();
        throw new InvalidOperationException(Resource.LegionEc_LegacyAppRunning);
    }

    /// <summary>
    /// Lock key toggles are per-thread state that only updates while a thread pumps messages,
    /// so this needs its own message loop.
    /// </summary>
    private sealed class LockKeySampler : IDisposable
    {
        private readonly AutoResetEvent _changed = new(false);
        private readonly Thread _thread;
        private volatile bool _stopping;

        public volatile bool CapsLock;
        public volatile bool NumLock;

        public LockKeySampler()
        {
            using var ready = new ManualResetEventSlim();

            _thread = new Thread(() =>
            {
                using var timer = new global::System.Windows.Forms.Timer { Interval = 25 };
                timer.Tick += (_, _) =>
                {
                    if (_stopping)
                        Application.ExitThread();
                    else
                        Sample();
                };
                Sample();
                timer.Start();
                ready.Set();
                Application.Run();
            })
            {
                IsBackground = true,
                Name = nameof(LockKeySampler)
            };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
            ready.Wait();
        }

        public void WaitForChange(int milliseconds) => _changed.WaitOne(milliseconds);

        private void Sample()
        {
            var caps = Control.IsKeyLocked(Keys.CapsLock);
            var num = Control.IsKeyLocked(Keys.NumLock);

            if (caps == CapsLock && num == NumLock)
                return;

            CapsLock = caps;
            NumLock = num;
            _changed.Set();
        }

        public void Dispose()
        {
            _stopping = true;
            _thread.Join(1000);
            _changed.Dispose();
        }
    }
}
