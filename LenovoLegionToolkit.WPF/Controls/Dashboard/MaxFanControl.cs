using System;
using LenovoLegionToolkit.Lib;
using LenovoLegionToolkit.WPF.Resources;
using LenovoLegionToolkit.WPF.Utils;
using Wpf.Ui.Common;

namespace LenovoLegionToolkit.WPF.Controls.Dashboard;

public class MaxFanControl : AbstractToggleFeatureCardControl<MaxFanState>
{
    protected override MaxFanState OnState => MaxFanState.On;

    protected override MaxFanState OffState => MaxFanState.Off;

    public MaxFanControl()
    {
        Icon = SymbolRegular.TopSpeed24;
        Title = Resource.MaxFanControl_Title;
        Subtitle = Resource.MaxFanControl_Message;
    }

    protected override void OnStateChangeException(Exception exception) =>
        SnackbarHelper.Show(Resource.MaxFanControl_Title, exception.Message, SnackbarType.Error);
}
