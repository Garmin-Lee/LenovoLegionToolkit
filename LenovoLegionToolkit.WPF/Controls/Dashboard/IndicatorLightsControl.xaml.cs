using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using LenovoLegionToolkit.Lib;
using LenovoLegionToolkit.Lib.Controllers.LegionEc;
using LenovoLegionToolkit.Lib.Utils;
using LenovoLegionToolkit.WPF.Extensions;
using LenovoLegionToolkit.WPF.Resources;
using LenovoLegionToolkit.WPF.Utils;

namespace LenovoLegionToolkit.WPF.Controls.Dashboard;

public partial class IndicatorLightsControl
{
    private readonly IndicatorLightController _controller = IoCContainer.Resolve<IndicatorLightController>();

    private bool _isUpdating;

    public IndicatorLightsControl() => InitializeComponent();

    protected override void OnFinishedLoading() { }

    protected override async Task OnRefreshAsync()
    {
        if (!await _controller.IsSupportedAsync())
            throw new NotSupportedException();

        var (color, portsEnabled) = _controller.Get();

        _isUpdating = true;
        try
        {
            _colorComboBox.SetItems(Enum.GetValues<IndicatorLightColor>(), color, GetDisplayName);
            _portsToggle.IsChecked = portsEnabled;
            _portsToggle.IsEnabled = color != IndicatorLightColor.Firmware;
        }
        finally
        {
            _isUpdating = false;
        }
    }

    private async void ColorComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => await ApplyAsync();

    private async void PortsToggle_Click(object sender, RoutedEventArgs e) => await ApplyAsync();

    private async Task ApplyAsync()
    {
        if (_isUpdating || IsRefreshing || !_colorComboBox.TryGetSelectedItem(out IndicatorLightColor color))
            return;

        try
        {
            await _controller.SetAsync(color, _portsToggle.IsChecked == true);
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Failed to change indicator lights.", ex);
            SnackbarHelper.Show(Resource.IndicatorLights_Title, ex.Message, SnackbarType.Error);
        }

        await RefreshAsync();
    }

    private static string GetDisplayName(IndicatorLightColor color) => color switch
    {
        IndicatorLightColor.Firmware => Resource.IndicatorLights_Color_Firmware,
        IndicatorLightColor.PowerMode => Resource.IndicatorLights_Color_PowerMode,
        IndicatorLightColor.White => Resource.IndicatorLights_Color_White,
        IndicatorLightColor.Red => Resource.IndicatorLights_Color_Red,
        IndicatorLightColor.Green => Resource.IndicatorLights_Color_Green,
        IndicatorLightColor.Blue => Resource.IndicatorLights_Color_Blue,
        IndicatorLightColor.Purple => Resource.IndicatorLights_Color_Purple,
        IndicatorLightColor.Cyan => Resource.IndicatorLights_Color_Cyan,
        IndicatorLightColor.Yellow => Resource.IndicatorLights_Color_Yellow,
        IndicatorLightColor.Off => Resource.IndicatorLights_Color_Off,
        _ => color.ToString()
    };
}
