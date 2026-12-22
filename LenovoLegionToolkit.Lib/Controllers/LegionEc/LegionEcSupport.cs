using System;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib.Utils;

namespace LenovoLegionToolkit.Lib.Controllers.LegionEc;

/// <summary>
/// The addresses used in this namespace were verified on exactly one firmware. Any other machine,
/// BIOS or EC version is rejected, because the same address may mean something else there.
/// </summary>
internal static class LegionEcSupport
{
    private const string BiosKey = @"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\BIOS";

    public static async Task<bool> IsSupportedAsync()
    {
        try
        {
            var mi = await Compatibility.GetMachineInformationAsync().ConfigureAwait(false);
            return mi is { MachineType: "83FD", BiosVersion: { Prefix: "NSCN", Version: 32 } }
                   && Microsoft.Win32.Registry.GetValue(BiosKey, "ECFirmwareMajorRelease", -1) is 1
                   && Microsoft.Win32.Registry.GetValue(BiosKey, "ECFirmwareMinorRelease", -1) is 32
                   && PawnIOHelper.IsPawnIOInstalled();
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"EC support check failed.", ex);
            return false;
        }
    }
}
