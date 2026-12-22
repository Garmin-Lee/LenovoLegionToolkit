using Newtonsoft.Json;

namespace LenovoLegionToolkit.Lib.Automation.Steps;

[method: JsonConstructor]
public class MaxFanAutomationStep(MaxFanState state)
    : AbstractFeatureAutomationStep<MaxFanState>(state)
{
    public override IAutomationStep DeepCopy() => new MaxFanAutomationStep(State);
}
