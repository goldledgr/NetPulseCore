using NetPulse.Ipc;

namespace NetPulse.Worker.Hosting;

public interface IClientValidator
{
    bool IsAllowed(int processId, out string reason);
}

/// <summary>
/// Accepts only the process that launched the worker (its PID is passed through UAC) and, when an
/// expected path is set, only if that process runs the NetPulse executable (PRD §7).
/// </summary>
public sealed class ProcessClientValidator(int expectedProcessId, string? expectedImagePath) : IClientValidator
{
    public bool IsAllowed(int processId, out string reason)
    {
        if (processId != expectedProcessId)
        {
            reason = $"client PID {processId} isn't the launching process {expectedProcessId}";
            return false;
        }

        if (expectedImagePath is not null)
        {
            string? actual = PipeProcessInfo.TryGetProcessImagePath(processId);
            if (!PipeProcessInfo.PathsEqual(actual, expectedImagePath))
            {
                reason = $"client image '{actual ?? "unknown"}' isn't '{expectedImagePath}'";
                return false;
            }
        }

        reason = "";
        return true;
    }
}
