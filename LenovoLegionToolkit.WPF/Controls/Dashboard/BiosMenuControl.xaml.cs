using System;
using System.Threading.Tasks;
using System.Windows;
using LenovoLegionToolkit.Lib;
using LenovoLegionToolkit.Lib.Controllers.LegionEc;
using LenovoLegionToolkit.Lib.System;
using LenovoLegionToolkit.Lib.Utils;
using LenovoLegionToolkit.WPF.Resources;
using LenovoLegionToolkit.WPF.Utils;

namespace LenovoLegionToolkit.WPF.Controls.Dashboard;

public partial class BiosMenuControl
{
    private readonly BiosMenuController _controller = IoCContainer.Resolve<BiosMenuController>();

    public BiosMenuControl() => InitializeComponent();

    protected override void OnFinishedLoading() { }

    protected override async Task OnRefreshAsync()
    {
        if (!await _controller.IsSupportedAsync())
            throw new NotSupportedException();
    }

    private async void OpenButton_Click(object sender, RoutedEventArgs e)
    {
        _openButton.IsEnabled = false;

        try
        {
            await _controller.ShowOnceAsync();

            if (await MessageBoxHelper.ShowAsync(this, Resource.BiosMenu_Title, Resource.BiosMenu_Restart_Message, Resource.RestartNow, Resource.RestartLater)
                && !await Power.RestartToFirmwareAsync())
                SnackbarHelper.Show(Resource.BiosMenu_Title, Resource.BiosMenu_Restart_Failed, SnackbarType.Warning);
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Failed to open the hidden BIOS menus.", ex);
            SnackbarHelper.Show(Resource.BiosMenu_Title, ex.Message, SnackbarType.Error);
        }
        finally
        {
            _openButton.IsEnabled = true;
        }
    }
}
