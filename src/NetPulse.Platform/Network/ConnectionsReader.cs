using System.Diagnostics;
using Microsoft.Management.Infrastructure;

namespace NetPulse.Platform.Network;

/// <summary>Open connections per process (PRD DBL-2: "connections only, no byte counts").</summary>
public sealed record ProcessConnections(string ProcessName, int ProcessId, int Established, int Listening, IReadOnlyList<string> RemoteSamples);

public static class ConnectionsReader
{
    private const int StateListen = 2, StateEstablished = 5;

    public static IReadOnlyList<ProcessConnections> Read()
    {
        using var session = CimSession.Create(null);
        var rows = session.QueryInstances(@"root\StandardCimv2", "WQL", "SELECT OwningProcess, State, RemoteAddress, RemotePort FROM MSFT_NetTCPConnection")
            .Select(i => (
                Pid: Convert.ToInt32(i.CimInstanceProperties["OwningProcess"].Value, System.Globalization.CultureInfo.InvariantCulture),
                State: Convert.ToInt32(i.CimInstanceProperties["State"].Value, System.Globalization.CultureInfo.InvariantCulture),
                Remote: $"{i.CimInstanceProperties["RemoteAddress"].Value}:{i.CimInstanceProperties["RemotePort"].Value}"))
            .Where(r => !r.Remote.StartsWith("127.", StringComparison.Ordinal) && !r.Remote.StartsWith("::1:", StringComparison.Ordinal)
                && !r.Remote.StartsWith("0.0.0.0:", StringComparison.Ordinal) && !r.Remote.StartsWith("::0:", StringComparison.Ordinal)
                && !r.Remote.StartsWith(":::", StringComparison.Ordinal))
            .ToList();

        return rows.GroupBy(r => r.Pid)
            .Select(g => new ProcessConnections(
                NameOf(g.Key), g.Key,
                g.Count(r => r.State == StateEstablished),
                g.Count(r => r.State == StateListen),
                g.Where(r => r.State == StateEstablished).Select(r => r.Remote).Distinct().Take(5).ToList()))
            .Where(p => p.Established > 0)
            .OrderByDescending(p => p.Established)
            .ToList();
    }

    private static string NameOf(int pid)
    {
        if (pid is 0 or 4) return "System";
        try { using var p = Process.GetProcessById(pid); return p.ProcessName; }
        catch (ArgumentException) { return $"PID {pid} (exited)"; }
    }
}
