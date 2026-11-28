using System.Globalization;
using System.Security.Principal;
using NetPulse.Ipc;

namespace NetPulse.Worker.Hosting;

/// <summary>Command line passed by the app through UAC: --pipe NAME --client-pid N --client-sid SID.</summary>
public sealed record WorkerOptions(string PipeName, int ClientProcessId, SecurityIdentifier ClientSid)
{
    public static bool TryParse(IReadOnlyList<string> args, out WorkerOptions? options, out string error)
    {
        options = null;
        string? pipe = null, pid = null, sid = null;
        for (int i = 0; i < args.Count; i++)
        {
            string flag = args[i];
            if (i + 1 >= args.Count) { error = $"Missing value for {flag}."; return false; }
            string value = args[++i];
            switch (flag)
            {
                case "--pipe": pipe = value; break;
                case "--client-pid": pid = value; break;
                case "--client-sid": sid = value; break;
                default: error = $"Unknown argument {flag}."; return false;
            }
        }

        if (pipe is null || !WorkerLauncher.IsValidPipeName(pipe)) { error = "Missing or invalid --pipe."; return false; }
        if (!int.TryParse(pid, NumberStyles.None, CultureInfo.InvariantCulture, out int clientPid) || clientPid <= 0)
        {
            error = "Missing or invalid --client-pid.";
            return false;
        }

        SecurityIdentifier clientSid;
        try
        {
            clientSid = new SecurityIdentifier(sid ?? "");
        }
        catch (ArgumentException)
        {
            error = "Missing or invalid --client-sid.";
            return false;
        }

        options = new WorkerOptions(pipe, clientPid, clientSid);
        error = "";
        return true;
    }
}
