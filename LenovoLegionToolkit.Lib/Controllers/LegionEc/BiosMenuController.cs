using System.Threading.Tasks;
using LenovoLegionToolkit.Lib.Utils;

namespace LenovoLegionToolkit.Lib.Controllers.LegionEc;

/// <summary>
/// Shows the hidden BIOS setup menus the next time setup is opened.
///
/// H2OFormBrowserDxe asks the EC for this flag (command 0x45/0xCF) once while it opens, and the EC clears it
/// with that read. Fn+R+N sets the same bit, which is why pressing it inside setup only works the next time.
/// </summary>
public sealed class BiosMenuController
{
    private const ushort SetupFlags = 0x0DD2;
    private const byte ShowHiddenMenus = 0x02;

    public Task<bool> IsSupportedAsync() => LegionEcSupport.IsSupportedAsync();

    public Task ShowOnceAsync() => Task.Run(() =>
    {
        using var channel = new LegionEcChannel();
        channel.Update(SetupFlags, ShowHiddenMenus, ShowHiddenMenus);

        Log.Instance.Trace($"Hidden BIOS menus will be shown once.");
    });
}
