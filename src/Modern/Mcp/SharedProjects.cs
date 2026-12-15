using System.ComponentModel;
using ModelContextProtocol.Server;
using Reko.Modern.Client;
using Reko.Modern.Protocol;

namespace Reko.Modern.Mcp;

public sealed record ProjectChoices(HostInfo Host, Guid? SelectedSessionId, SessionInfo[] Projects);

// This singleton belongs to one stdio adapter. Selection never changes another client's target.
[McpServerToolType]
public sealed class SharedProjects(HostClient client)
{
    private SessionInfo? selected;

    [McpServerTool(Name = "reko_discover_projects", ReadOnly = true),
     Description("Discover the connected Reko host and shared projects. Present existing projects or offer to open a new file in conversation. Never ask on stdin.")]
    public async Task<ProjectChoices> Discover(CancellationToken cancellationToken)
    {
        var host = await client.GetHostInfoAsync(cancellationToken);
        var projects = await client.ListSessionsAsync(cancellationToken);
        var current = Volatile.Read(ref selected);
        return new(host, projects.FirstOrDefault(p => p.Id == current?.Id)?.Id, projects);
    }

    [McpServerTool(Name = "reko_select_session"),
     Description("Join an existing shared project in this MCP client. Returns its current session, programs and revision. Use the returned ID explicitly for subsequent session tools.")]
    public async Task<SessionInfo> Select(Guid sessionId, CancellationToken cancellationToken)
    {
        return Remember(await client.GetSessionAsync(sessionId, cancellationToken));
    }

    internal SessionInfo Remember(SessionInfo session)
    {
        Volatile.Write(ref selected, session);
        return session;
    }

    [McpServerTool(Name = "reko_shutdown_host", Destructive = true),
     Description("Only on explicit user request, stop the shared host for ALL clients and interrupt active jobs. Pass the current host instance ID from discovery. Persisted projects survive shutdown.")]
    public Task<bool> Shutdown(Guid instanceId, CancellationToken cancellationToken) =>
        client.ShutdownAsync(instanceId, cancellationToken);
}
