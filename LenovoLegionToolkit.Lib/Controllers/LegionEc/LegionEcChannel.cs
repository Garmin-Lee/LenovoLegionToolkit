using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using LenovoLegionToolkit.Lib.Utils;

namespace LenovoLegionToolkit.Lib.Controllers.LegionEc;

/// <summary>
/// Access to the NSCN32WW embedded controller (83FD). Writes are restricted to the bits in
/// <see cref="WritableMask"/>; everything else in a byte is preserved.
/// </summary>
internal sealed class LegionEcChannel : IDisposable
{
    private const string ModuleResource = "LenovoLegionToolkit.Lib.Resources.PawnIO.LpcACPIEC.bin";
    private const string ModuleHash = "C38FD116E7AFF4D1FDB0A494E296BE0A6708E5A22FC72F14587442FB7F8F7906";

    private const ushort CommandPort = 0x66;
    private const ushort DataPort = 0x62;
    private const byte OutputFull = 1;
    private const byte InputFull = 2;
    private const byte ReadExtended = 0x92;
    private const byte WriteExtended = 0x93;

    private const int Attempts = 6;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int OpenFn(out IntPtr handle);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int LoadFn(IntPtr handle, byte[] blob, UIntPtr size);
    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Ansi)]
    private delegate int ExecuteFn(IntPtr handle, [MarshalAs(UnmanagedType.LPStr)] string name, ulong[] input, UIntPtr inputCount, [Out] ulong[] output, UIntPtr outputCount, out UIntPtr returned);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CloseFn(IntPtr handle);

    // Shared with LibreHardwareMonitor and other well behaved EC users.
    private readonly Mutex _bus = new(false, @"Global\Access_EC");
    private readonly ExecuteFn _execute;
    private readonly CloseFn _close;
    private IntPtr _library;
    private IntPtr _handle;

    public LegionEcChannel()
    {
        try
        {
            var blob = LoadModule();

            _library = NativeLibrary.Load(Path.Combine(PawnIOHelper.GetInstallPath()!, "PawnIOLib.dll"));
            _execute = GetExport<ExecuteFn>("pawnio_execute");
            _close = GetExport<CloseFn>("pawnio_close");

            Check(GetExport<OpenFn>("pawnio_open")(out _handle));
            Check(GetExport<LoadFn>("pawnio_load")(_handle, blob, (UIntPtr)blob.Length));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public byte Read(ushort address) => Retry(() => Locked(() => ReadStable(address)));

    /// <summary>Changes the masked bits of a byte and verifies them.</summary>
    public void Update(ushort address, byte value, byte mask)
    {
        if (mask == 0 || (mask & ~WritableMask(address)) != 0)
            throw new ArgumentOutOfRangeException(nameof(mask));

        Retry(() => Locked(() =>
        {
            var current = ReadStable(address);
            var target = (byte)((current & ~mask) | (value & mask));

            if (current == target)
                return target;

            WriteCore(address, target);

            var actual = ReadStable(address);
            if ((actual & mask) != (target & mask))
                throw new IOException($"EC readback mismatch. [address={address:X4}, expected={target:X2}, actual={actual:X2}]");

            return actual;
        }));
    }

    private static byte WritableMask(ushort address) => address switch
    {
        // Fan flags: hold PWM
        0x0506 or 0x052D => 0x40,
        // Show hidden BIOS menus once
        0x0DD2 => 0x02,
        // Factory indicator bitmap
        0x09E0 => 0x1B,
        0x09E1 => 0x4C,
        0x09E2 => 0x31,
        // Indicator pins, only used to hand the lights back
        0x163D or 0x1648 or 0x1618 => 0xFF,
        0x1D0B or 0x1D01 => 0x42,
        0x1D0E or 0x1D00 => 0x04,
        0x1606 => 0x20,
        0x1608 or 0x1602 => 0x01,
        _ => 0
    };

    private void WriteCore(ushort address, byte value)
    {
        WaitFor(InputFull | OutputFull, 0);
        Out(CommandPort, WriteExtended);
        Send((byte)(address >> 8));
        Send((byte)address);
        Send(value);
        WaitFor(InputFull, 0);
        // An empty input buffer only means the byte was taken, not that the EC task finished.
        Thread.Sleep(100);
    }

    // The Windows ACPI driver does not take the shared mutex. Its burst acknowledge (0x90) can end up
    // in place of a reply, and must never become the base of a read-modify-write.
    private byte ReadStable(ushort address)
    {
        var previous = ReadCore(address);
        for (var i = 0; i < 4; i++)
        {
            var current = ReadCore(address);
            if (current == previous)
                return current;
            previous = current;
        }

        throw new IOException($"EC reads do not settle. [address={address:X4}]");
    }

    private byte ReadCore(ushort address)
    {
        WaitFor(InputFull | OutputFull, 0);
        Out(CommandPort, ReadExtended);
        Send((byte)(address >> 8));
        Send((byte)address);
        WaitFor(InputFull | OutputFull, OutputFull);
        return In(DataPort);
    }

    private void Send(byte value)
    {
        WaitFor(InputFull, 0);
        Out(DataPort, value);
    }

    private void WaitFor(int mask, int expected)
    {
        var stopwatch = Stopwatch.StartNew();
        while ((In(CommandPort) & mask) != expected)
        {
            if (stopwatch.ElapsedMilliseconds > 250)
                throw new TimeoutException("EC did not respond in time.");

            // The EC usually answers within a millisecond; Sleep(1) alone costs a full timer tick.
            if (stopwatch.ElapsedMilliseconds < 3)
                Thread.SpinWait(200);
            else
                Thread.Sleep(1);
        }
    }

    private T Locked<T>(Func<T> action)
    {
        var held = false;
        try
        {
            try
            {
                held = _bus.WaitOne(1500);
            }
            catch (AbandonedMutexException)
            {
                held = true;
            }

            if (!held)
                throw new TimeoutException("EC bus is busy.");

            return action();
        }
        finally
        {
            if (held)
                _bus.ReleaseMutex();
        }
    }

    private static T Retry<T>(Func<T> action)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return action();
            }
            catch (Exception ex) when (attempt < Attempts && ex is (TimeoutException or IOException))
            {
                Thread.Sleep(40 * attempt);
            }
        }
    }

    private byte In(ushort port)
    {
        var output = new ulong[1];
        Check(_execute(_handle, "ioctl_pio_read", [port], 1, output, 1, out var returned));
        if (returned != 1)
            throw new IOException("Truncated EC port read.");
        return (byte)output[0];
    }

    private void Out(ushort port, byte value) => Check(_execute(_handle, "ioctl_pio_write", [port, value], 2, [], 0, out _));

    private T GetExport<T>(string name) where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(_library, name));

    private static byte[] LoadModule()
    {
        using var stream = typeof(LegionEcChannel).Assembly.GetManifestResourceStream(ModuleResource)
                           ?? throw new IOException("Embedded LpcACPIEC module is missing.");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);

        var blob = buffer.ToArray();
        if (Convert.ToHexString(SHA256.HashData(blob)) != ModuleHash)
            throw new InvalidDataException("Embedded LpcACPIEC module hash mismatch.");

        return blob;
    }

    private static void Check(int result)
    {
        if (result < 0)
            throw new IOException($"PawnIO call failed. [hresult=0x{result:X8}]");
    }

    public void Dispose()
    {
        if (_handle != IntPtr.Zero)
        {
            _close(_handle);
            _handle = IntPtr.Zero;
        }

        if (_library != IntPtr.Zero)
        {
            NativeLibrary.Free(_library);
            _library = IntPtr.Zero;
        }

        _bus.Dispose();
    }
}
