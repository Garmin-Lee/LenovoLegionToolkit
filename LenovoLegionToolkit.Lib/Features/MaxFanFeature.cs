using System;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib.Controllers.LegionEc;

namespace LenovoLegionToolkit.Lib.Features;

public class MaxFanFeature(MaxFanController controller) : IFeature<MaxFanState>
{
    public Task<bool> IsSupportedAsync() => controller.IsSupportedAsync();

    public Task<MaxFanState[]> GetAllStatesAsync() => Task.FromResult(Enum.GetValues<MaxFanState>());

    public Task<MaxFanState> GetStateAsync() => Task.FromResult(controller.IsRequested ? MaxFanState.On : MaxFanState.Off);

    public Task SetStateAsync(MaxFanState state) => controller.SetAsync(state == MaxFanState.On);
}
