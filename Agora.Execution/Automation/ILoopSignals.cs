using Agora.Storage;

namespace Agora.Execution;

public interface ILoopSignals
{
    event Action<AutomationFailure>? AutomationFailed;
    event Action<string>? LoopChanged;
}
