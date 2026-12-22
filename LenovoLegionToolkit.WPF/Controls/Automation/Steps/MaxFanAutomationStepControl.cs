using LenovoLegionToolkit.Lib;
using LenovoLegionToolkit.Lib.Automation.Steps;
using LenovoLegionToolkit.WPF.Resources;
using Wpf.Ui.Common;

namespace LenovoLegionToolkit.WPF.Controls.Automation.Steps;

public class MaxFanAutomationStepControl : AbstractComboBoxAutomationStepCardControl<MaxFanState>
{
    public MaxFanAutomationStepControl(IAutomationStep<MaxFanState> step) : base(step)
    {
        Icon = SymbolRegular.TopSpeed24;
        Title = Resource.MaxFanControl_Title;
        Subtitle = Resource.MaxFanControl_Message;
    }
}
